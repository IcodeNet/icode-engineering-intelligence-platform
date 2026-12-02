using System.Reflection;

namespace ReviewHost.Core;

/// <summary>
/// The version of this build, read from the informational version of the Core assembly. A release build stamps
/// <c>&lt;version&gt;+&lt;commit&gt;</c> (see <c>.github/scripts/build-release.sh</c>); a build from source without a version
/// reports <see cref="DevVersion"/>. <see cref="Current"/> is the version without build metadata, <see cref="Build"/> is the
/// metadata after <c>+</c> (usually a short commit), and <see cref="Informational"/> is the whole string.
/// </summary>
public static class EipVersion
{
    /// <summary>The version of a build that was given none.</summary>
    public const string DevVersion = "0.0.0-dev";

    /// <summary>The informational version of the Core assembly, for example <c>1.2.0-rc.1+0123456789ab</c>.</summary>
    public static string Informational { get; } = Read(typeof(EipVersion).Assembly);

    /// <summary>The version without build metadata, for example <c>1.2.0-rc.1</c>. SARIF <c>tool.driver.version</c> uses it. The console banner, <c>--version</c> and the run stamp print <see cref="Informational"/>.</summary>
    public static string Current { get; } = Split(Informational).Version;

    /// <summary>The build metadata after <c>+</c>, or null when the build has none.</summary>
    public static string? Build { get; } = Split(Informational).Build;

    /// <summary>The informational version of <paramref name="assembly"/>, or <see cref="DevVersion"/> when it has none.</summary>
    public static string Read(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational) ? DevVersion : informational.Trim();
    }

    /// <summary>
    /// Splits an informational version at the first <c>+</c> into the version and the build metadata. A blank input, or one with
    /// no version before the <c>+</c>, gives <see cref="DevVersion"/>; empty metadata gives null.
    /// </summary>
    public static (string Version, string? Build) Split(string? informationalVersion)
    {
        var text = informationalVersion?.Trim() ?? "";
        var plus = text.IndexOf('+');
        var version = plus < 0 ? text : text[..plus].Trim();
        var build = plus < 0 ? null : text[(plus + 1)..].Trim();
        return (version.Length == 0 ? DevVersion : version, string.IsNullOrEmpty(build) ? null : build);
    }
}
