namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Lets the tree-sitter bindings find their native libraries in a single-file binary. The bindings probe
/// <c>AppContext.BaseDirectory</c> and <c>runtimes/&lt;rid&gt;/native</c> beneath it; a single-file binary reports its own directory as the base
/// directory, while the bundled native libraries are extracted elsewhere (<c>IncludeNativeLibrariesForSelfExtract</c>). When the libraries
/// are not in the base directory, the base directory is pointed at the directory that holds them.
/// </summary>
internal static class NativeLibraryLocator
{
    private const string CoreLibrary = "libtree-sitter.so";
    private const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
    private static readonly object Gate = new();
    private static bool _done;

    /// <summary>Points the base directory at the directory with the native libraries when the current one has none. Runs once.</summary>
    public static void EnsureBaseDirectory()
    {
        lock (Gate)
        {
            if (_done)
                return;
            _done = true;
            try
            {
                if (HasLibraries(AppContext.BaseDirectory))
                    return;
                var found = Candidates().FirstOrDefault(HasLibraries);
                if (found != null)
                    AppContext.SetData(BaseDirectoryKey, found.EndsWith(Path.DirectorySeparatorChar) ? found : found + Path.DirectorySeparatorChar);
            }
            catch
            {
                // Without the libraries the AST path is unavailable and the host falls back to its regex analysis.
            }
        }
    }

    private static bool HasLibraries(string? directory) =>
        !string.IsNullOrEmpty(directory)
        && (File.Exists(Path.Combine(directory, CoreLibrary)) || File.Exists(Path.Combine(directory, "runtimes", "linux-x64", "native", CoreLibrary)));

    private static IEnumerable<string> Candidates()
    {
        // The host lists the directories it searches for native libraries; for a single-file binary that includes the extraction directory.
        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string searched)
        {
            foreach (var directory in searched.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                yield return directory;
        }

        // The default extraction location: <base>/<application name>/<hash>.
        var baseDirectory = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            baseDirectory = string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : Path.Combine(home, ".net");
        }

        var application = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        var root = string.IsNullOrEmpty(application) ? null : Path.Combine(baseDirectory, application);
        if (root != null && Directory.Exists(root))
        {
            foreach (var directory in Directory.EnumerateDirectories(root).OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)))
                yield return directory;
        }
    }
}
