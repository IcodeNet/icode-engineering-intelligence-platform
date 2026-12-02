using System.Runtime.InteropServices;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>What the locator needs to know about the process; tests supply their own.</summary>
internal sealed record NativeLibraryEnvironment(
    string BaseDirectory,
    string? NativeSearchDirectories,
    bool IsSingleFile,
    string RuntimeIdentifier,
    string CoreLibraryName,
    Func<string, bool> FileExists)
{
    /// <summary>The environment of the running process.</summary>
    public static NativeLibraryEnvironment Current() => new(
        AppContext.BaseDirectory,
        AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string,
        IsSingleFileProcess(),
        CurrentRuntimeIdentifier(),
        CurrentCoreLibraryName(),
        File.Exists);

    // An assembly in a single-file bundle has no location on disk. The analyser that warns about Location in single-file apps is
    // the reason for the pragma: the empty result is what is tested here.
#pragma warning disable IL3000
    private static bool IsSingleFileProcess() => string.IsNullOrEmpty(typeof(NativeLibraryLocator).Assembly.Location);
#pragma warning restore IL3000

    private static string CurrentRuntimeIdentifier()
    {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : "linux";
        return $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
    }

    private static string CurrentCoreLibraryName() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "tree-sitter.dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "libtree-sitter.dylib"
        : "libtree-sitter.so";
}

/// <summary>
/// Lets the tree-sitter bindings find their native libraries in a single-file binary. The bindings probe
/// <c>AppContext.BaseDirectory</c> and <c>runtimes/&lt;rid&gt;/native</c> beneath it; a single-file binary reports its own directory as the base
/// directory, while the bundled native libraries are extracted elsewhere (<c>IncludeNativeLibrariesForSelfExtract</c>). In a single-file
/// process whose base directory holds no libraries, the base directory is pointed at the directory of this process's own bundle, as the
/// host lists it in <c>NATIVE_DLL_SEARCH_DIRECTORIES</c>. No other directory is searched: not the temporary directory, not the extraction
/// directory of another bundle, not the working directory or the repository under review. Without a match nothing changes and the
/// host's regex fallback applies.
/// </summary>
internal static class NativeLibraryLocator
{
    private const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
    private static readonly object Gate = new();
    private static bool _done;

    /// <summary>The directory to use as the base directory, or null to leave it alone.</summary>
    public static string? SelectBaseDirectory(NativeLibraryEnvironment env)
    {
        if (!env.IsSingleFile)
            return null;
        if (HasLibraries(env, env.BaseDirectory))
            return null;
        foreach (var entry in (env.NativeSearchDirectories ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim();
            if (!Path.IsPathRooted(directory) || SameDirectory(directory, env.BaseDirectory))
                continue;
            if (HasLibraries(env, directory))
                return directory;
        }

        return null;
    }

    /// <summary>Points the base directory at this process's own native library directory when it applies. Runs once.</summary>
    public static void EnsureBaseDirectory()
    {
        lock (Gate)
        {
            if (_done)
                return;
            _done = true;
            try
            {
                var debug = Environment.GetEnvironmentVariable("TREESITTER_DEBUG_LOADER") == "1";
                var selected = SelectBaseDirectory(NativeLibraryEnvironment.Current());
                if (selected != null)
                {
                    AppContext.SetData(BaseDirectoryKey, selected.EndsWith(Path.DirectorySeparatorChar) ? selected : selected + Path.DirectorySeparatorChar);
                    if (debug)
                        Console.Error.WriteLine($"[EIP] tree-sitter native libraries: base directory set to {selected}");
                }
                else if (debug)
                {
                    Console.Error.WriteLine("[EIP] tree-sitter native libraries: base directory unchanged");
                }
            }
            catch
            {
                // Without the libraries the AST path is unavailable and the host falls back to its regex analysis.
            }
        }
    }

    private static bool HasLibraries(NativeLibraryEnvironment env, string directory) =>
        !string.IsNullOrEmpty(directory)
        && (env.FileExists(Path.Combine(directory, env.CoreLibraryName))
            || env.FileExists(Path.Combine(directory, "runtimes", env.RuntimeIdentifier, "native", env.CoreLibraryName)));

    private static bool SameDirectory(string a, string b) =>
        string.Equals(a.TrimEnd(Path.DirectorySeparatorChar), b.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal);
}
