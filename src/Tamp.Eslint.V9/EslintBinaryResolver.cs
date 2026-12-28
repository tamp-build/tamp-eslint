namespace Tamp.Eslint.V9;

/// <summary>
/// How the <c>eslint</c> binary was located. Used to tag the resolved invocation so
/// adopters / dashboards can distinguish project-local installs from PATH fallbacks.
/// </summary>
public enum EslintResolutionSource
{
    /// <summary>
    /// Project-local install: <c>node_modules/.bin/eslint</c> (<c>eslint.cmd</c> on Windows)
    /// in the working directory or the nearest directory above it that has one, such as the
    /// root of a hoisted workspace. Preferred because the project's exact pinned ESLint +
    /// plugin versions run.
    /// </summary>
    ProjectLocal,

    /// <summary>
    /// Run through <c>pnpm exec</c>. Not produced by <see cref="EslintBinaryResolver"/> since 0.3.0;
    /// kept for resolutions built by hand.
    /// </summary>
    Pnpm,

    /// <summary>
    /// Run through <c>npm exec</c>. Not produced by <see cref="EslintBinaryResolver"/> since 0.3.0;
    /// kept for resolutions built by hand.
    /// </summary>
    Npm,

    /// <summary>Global <c>eslint</c> on <c>PATH</c>.</summary>
    Global,

    /// <summary>Adopter passed an explicit <see cref="EslintBinaryResolution"/> via <c>Binary</c> / <c>SetBinary</c>.</summary>
    Explicit,
}

/// <summary>
/// A resolved ESLint invocation: the executable to spawn plus any prefix arguments
/// (e.g. <c>exec eslint</c> for <c>pnpm</c>). The wrapper threads these into
/// <see cref="CommandPlan.Arguments"/> before the per-scan flags.
/// </summary>
/// <remarks>
/// Constructed by <see cref="EslintBinaryResolver.TryResolve"/>, or hand-built by
/// adopters who want full control (e.g. a CI agent with a non-standard binary path).
/// </remarks>
public sealed record EslintBinaryResolution
{
    /// <summary>Absolute path to the executable to spawn.</summary>
    public required string Executable { get; init; }

    /// <summary>
    /// Arguments to emit BEFORE the per-scan flags. Empty for direct invocations
    /// (project-local, global).
    /// </summary>
    /// <remarks>
    /// For a hand-built indirect invocation: <c>pnpm</c> takes <c>["exec", "eslint"]</c>, with no
    /// <c>--</c>, which it would pass on and which makes ESLint read every flag as a file name.
    /// <c>npm</c> takes <c>["exec", "--no", "--", "eslint"]</c>; without <c>--no</c> it downloads
    /// the latest ESLint when the project has none. Even with it, npm runs a copy left in its cache.
    /// </remarks>
    public IReadOnlyList<string> PrefixArguments { get; init; } = Array.Empty<string>();

    /// <summary>How this resolution was produced.</summary>
    public required EslintResolutionSource Source { get; init; }
}

/// <summary>
/// Locates the ESLint CLI for a given working directory. Resolution priority:
/// <list type="number">
///   <item>Project-local: <c>node_modules/.bin/eslint</c> in the working directory, then in each directory above it.</item>
///   <item>Global <c>eslint</c> on <c>PATH</c>.</item>
///   <item>null — adopter should skip the scan target (see <see cref="IsAvailable"/>).</item>
/// </list>
/// </summary>
/// <remarks>
/// Resolution is performed at <see cref="Eslint.Scan(System.Action{EslintScanSettings})"/>
/// time when no <see cref="EslintBinaryResolution"/> is set. Adopters who want to
/// pre-flight (and skip the scan target cleanly when ESLint isn't installed) call
/// <see cref="IsAvailable"/> before invoking the wrapper.
/// <para>
/// Only an installed binary resolves. A lockfile does not show that ESLint is installed, or even a
/// dependency, and <c>npm exec</c> downloads what it does not find, so neither is used as a fallback.
/// </para>
/// </remarks>
public static class EslintBinaryResolver
{
    /// <summary>
    /// Resolve the ESLint invocation for <paramref name="workingDirectory"/>, or return
    /// <c>null</c> if no install is found.
    /// </summary>
    public static EslintBinaryResolution? TryResolve(string workingDirectory)
    {
        if (string.IsNullOrEmpty(workingDirectory))
            throw new ArgumentException("workingDirectory is required.", nameof(workingDirectory));

        // 1. Project-local node_modules/.bin/eslint, here or above: a hoisted workspace has it at its root
        for (var dir = new DirectoryInfo(workingDirectory); dir is not null; dir = dir.Parent)
        {
            var localBin = Path.Combine(dir.FullName, "node_modules", ".bin", BinName);
            if (File.Exists(localBin))
            {
                return new EslintBinaryResolution
                {
                    Executable = localBin,
                    Source = EslintResolutionSource.ProjectLocal,
                };
            }
        }

        // 2. Global eslint on PATH
        var global = ResolveOnPath(BinName);
        if (global is not null)
        {
            return new EslintBinaryResolution
            {
                Executable = global,
                Source = EslintResolutionSource.Global,
            };
        }

        return null;
    }

    /// <summary>
    /// True when ESLint is installed: in <c>node_modules/.bin</c> of <paramref name="workingDirectory"/>
    /// or a directory above it, or on <c>PATH</c>.
    /// Use this to pre-flight a security-pipeline target and skip cleanly when ESLint isn't installed.
    /// </summary>
    /// <example>
    /// <code>
    /// protected virtual Target SecurityScanEslint => _ => _
    ///     .Executes(() =>
    ///     {
    ///         if (!EslintBinaryResolver.IsAvailable(WebRoot))
    ///         {
    ///             Log.Info("[security] ESLint skipped — not installed at {Dir}", WebRoot);
    ///             return;
    ///         }
    ///         var plan = Eslint.Scan(s => s.AddTarget("src").SetSarif().SetOutputFile(...));
    ///         ProcessRunner.Execute(plan);
    ///     });
    /// </code>
    /// </example>
    public static bool IsAvailable(string workingDirectory) => TryResolve(workingDirectory) is not null;

    private static string BinName => OperatingSystem.IsWindows() ? "eslint.cmd" : "eslint";

    private static string? ResolveOnPath(string binary)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in path.Split(separator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string candidate;
            try { candidate = Path.Combine(dir, binary); }
            catch (ArgumentException) { continue; }
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
