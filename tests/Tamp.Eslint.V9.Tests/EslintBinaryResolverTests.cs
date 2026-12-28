using System.Linq;
using Tamp.Eslint.V9;
using Xunit;

namespace Tamp.Eslint.V9.Tests;

/// <summary>
/// Filesystem-based tests for <see cref="EslintBinaryResolver"/>. Each test stands
/// up a temp directory with the markers / files that simulate a real project
/// layout, then asserts the resolution outcome. PATH-based resolution is exercised
/// by stubbing PATH to a temp directory.
/// </summary>
// Serialize with EslintTests — both mutate process-wide PATH.
[Collection("PathSensitive")]
public sealed class EslintBinaryResolverTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string? _originalPath;

    public EslintBinaryResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "tamp-eslint-resolver-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
        _originalPath = Environment.GetEnvironmentVariable("PATH");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _originalPath);
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best effort */ }
    }

    private string MakeProject(string subdir)
    {
        var dir = Path.Combine(_tempRoot, subdir);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string BinaryName => OperatingSystem.IsWindows() ? "eslint.cmd" : "eslint";
    private static string PnpmName => OperatingSystem.IsWindows() ? "pnpm.cmd" : "pnpm";
    private static string NpmName => OperatingSystem.IsWindows() ? "npm.cmd" : "npm";

    private string PutExecutable(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, OperatingSystem.IsWindows() ? "@echo off\r\necho fake\r\n" : "#!/bin/sh\necho fake\n");
        if (!OperatingSystem.IsWindows())
        {
            // Mark executable so File.Exists semantics on POSIX work.
            try { System.Diagnostics.Process.Start("chmod", $"+x \"{path}\"")?.WaitForExit(); } catch { /* best effort */ }
        }
        return path;
    }

    // ---- Project-local resolution ----

    [Fact]
    public void Resolves_ProjectLocal_When_node_modules_bin_eslint_Exists()
    {
        var project = MakeProject("with-local-eslint");
        Directory.CreateDirectory(Path.Combine(project, "node_modules", ".bin"));
        var localBin = Path.Combine(project, "node_modules", ".bin", BinaryName);
        File.WriteAllText(localBin, "fake");

        var resolved = EslintBinaryResolver.TryResolve(project);

        Assert.NotNull(resolved);
        Assert.Equal(EslintResolutionSource.ProjectLocal, resolved!.Source);
        Assert.Equal(localBin, resolved.Executable);
        Assert.Empty(resolved.PrefixArguments);
    }

    [Fact]
    public void ProjectLocal_Resolves_In_A_Pnpm_Project_Too()
    {
        var project = MakeProject("local-and-pnpm");
        Directory.CreateDirectory(Path.Combine(project, "node_modules", ".bin"));
        var localBin = Path.Combine(project, "node_modules", ".bin", BinaryName);
        File.WriteAllText(localBin, "fake");
        File.WriteAllText(Path.Combine(project, "pnpm-lock.yaml"), "lockfileVersion: '6.0'");

        // pnpm on PATH too
        var pathStub = MakeProject("path-stub-pnpm");
        PutExecutable(pathStub, PnpmName);
        Environment.SetEnvironmentVariable("PATH", pathStub);

        var resolved = EslintBinaryResolver.TryResolve(project);

        Assert.NotNull(resolved);
        Assert.Equal(EslintResolutionSource.ProjectLocal, resolved!.Source);
        Assert.Equal(localBin, resolved.Executable);
    }

    // ---- Hoisted workspace: the binary is in a directory above the scanned package ----

    private static string PutLocalEslint(string project)
    {
        var bin = Path.Combine(project, "node_modules", ".bin");
        Directory.CreateDirectory(bin);
        var path = Path.Combine(bin, BinaryName);
        File.WriteAllText(path, "fake");
        return path;
    }

    [Fact]
    public void Resolves_ProjectLocal_From_The_Workspace_Root_Before_Global()
    {
        var root = MakeProject("workspace");
        var rootBin = PutLocalEslint(root);
        var package = MakeProject(Path.Combine("workspace", "packages", "web"));

        var pathStub = MakeProject("path-stub-global-and-hoisted");
        PutExecutable(pathStub, BinaryName);
        Environment.SetEnvironmentVariable("PATH", pathStub);

        var resolved = EslintBinaryResolver.TryResolve(package);

        Assert.Equal(EslintResolutionSource.ProjectLocal, resolved!.Source);
        Assert.Equal(rootBin, resolved.Executable);
        Assert.Empty(resolved.PrefixArguments);
        Assert.True(EslintBinaryResolver.IsAvailable(package));
    }

    [Fact]
    public void The_Packages_Own_ESLint_Beats_The_Workspace_Roots()
    {
        PutLocalEslint(MakeProject("workspace-both"));
        var package = MakeProject(Path.Combine("workspace-both", "packages", "web"));
        var packageBin = PutLocalEslint(package);

        Assert.Equal(packageBin, EslintBinaryResolver.TryResolve(package)!.Executable);
    }

    // ---- Lockfile without ESLint (#18): a package manager is not an installed ESLint ----

    [Theory]
    [InlineData("package-lock.json", "npm")]
    [InlineData("pnpm-lock.yaml", "pnpm")]
    [InlineData("pnpm-workspace.yaml", "pnpm")]
    public void Lockfile_And_Package_Manager_Without_ESLint_Resolve_Nothing(string lockfile, string packageManager)
    {
        var project = MakeProject("lockfile-only");
        File.WriteAllText(Path.Combine(project, "package.json"), "{\"devDependencies\":{\"eslint\":\"^9.0.0\"}}");
        File.WriteAllText(Path.Combine(project, lockfile), "{}");

        var pathStub = MakeProject("path-stub-manager");
        PutExecutable(pathStub, packageManager == "npm" ? NpmName : PnpmName);
        Environment.SetEnvironmentVariable("PATH", pathStub);

        Assert.Null(EslintBinaryResolver.TryResolve(project));
        Assert.False(EslintBinaryResolver.IsAvailable(project));
        Assert.Throws<InvalidOperationException>(() => Eslint.Scan(s => s.SetWorkingDirectory(project).AddTarget("src")));
    }

    [Theory]
    [InlineData("package-lock.json", "npm")]
    [InlineData("pnpm-lock.yaml", "pnpm")]
    public void Lockfile_With_Global_ESLint_Resolves_Global(string lockfile, string packageManager)
    {
        var project = MakeProject("lockfile-and-global");
        File.WriteAllText(Path.Combine(project, lockfile), "{}");

        var pathStub = MakeProject("path-stub-manager-and-eslint");
        PutExecutable(pathStub, packageManager == "npm" ? NpmName : PnpmName);
        var globalBin = PutExecutable(pathStub, BinaryName);
        Environment.SetEnvironmentVariable("PATH", pathStub);

        var resolved = EslintBinaryResolver.TryResolve(project);

        Assert.Equal(EslintResolutionSource.Global, resolved!.Source);
        Assert.Equal(globalBin, resolved.Executable);
        Assert.Empty(resolved.PrefixArguments);
    }

    // Beside eslint.cmd, npm writes a shell script named eslint, which Windows cannot start.
    [Fact]
    public void Windows_Needs_The_Cmd_Shim()
    {
        if (!OperatingSystem.IsWindows()) return;
        var project = MakeProject("shell-shim-only");
        Directory.CreateDirectory(Path.Combine(project, "node_modules", ".bin"));
        File.WriteAllText(Path.Combine(project, "node_modules", ".bin", "eslint"), "#!/bin/sh");
        Environment.SetEnvironmentVariable("PATH", MakeProject("path-stub-no-eslint"));

        Assert.Null(EslintBinaryResolver.TryResolve(project));
        File.WriteAllText(Path.Combine(project, "node_modules", ".bin", "eslint.cmd"), "@echo off");
        Assert.EndsWith("eslint.cmd", EslintBinaryResolver.TryResolve(project)!.Executable);
    }

    // ---- Global PATH resolution ----

    [Fact]
    public void Resolves_Global_eslint_From_PATH_When_No_Project_Markers()
    {
        var project = MakeProject("no-markers");
        var pathStub = MakeProject("path-stub-global");
        var globalBin = PutExecutable(pathStub, BinaryName);
        Environment.SetEnvironmentVariable("PATH", pathStub);

        var resolved = EslintBinaryResolver.TryResolve(project);

        Assert.NotNull(resolved);
        Assert.Equal(EslintResolutionSource.Global, resolved!.Source);
        Assert.Equal(globalBin, resolved.Executable);
        Assert.Empty(resolved.PrefixArguments);
    }

    // ---- No-resolution paths ----

    [Fact]
    public void TryResolve_Returns_Null_When_Nothing_Found()
    {
        var project = MakeProject("empty");
        // PATH stub with nothing useful
        Environment.SetEnvironmentVariable("PATH", MakeProject("path-stub-nothing"));

        var resolved = EslintBinaryResolver.TryResolve(project);
        Assert.Null(resolved);
    }

    [Fact]
    public void IsAvailable_True_When_TryResolve_Non_Null()
    {
        var project = MakeProject("for-available-true");
        var pathStub = MakeProject("path-stub-avail-true");
        PutExecutable(pathStub, BinaryName);
        Environment.SetEnvironmentVariable("PATH", pathStub);

        Assert.True(EslintBinaryResolver.IsAvailable(project));
    }

    [Fact]
    public void IsAvailable_False_When_Nothing_Resolves()
    {
        var project = MakeProject("for-available-false");
        Environment.SetEnvironmentVariable("PATH", MakeProject("path-stub-avail-false"));

        Assert.False(EslintBinaryResolver.IsAvailable(project));
    }

    // ---- Argument validation ----

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void TryResolve_With_Empty_WorkingDirectory_Throws(string? cwd)
    {
        Assert.Throws<ArgumentException>(() => EslintBinaryResolver.TryResolve(cwd!));
    }
}
