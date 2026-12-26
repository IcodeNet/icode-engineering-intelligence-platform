using System.Diagnostics;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The file list, the file filter and the walkthrough over a real git repository: a non-ASCII path, a submodule, a symbolic link to a directory, a binary
/// file and a file over the size limit.
/// </summary>
public class DiffServiceGitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-diffgit-{Guid.NewGuid():N}");

    public DiffServiceGitTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", "user.name=EIP Test", "-c", "user.email=test@example.test", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void NonAsciiPaths_Submodules_AndDirectoryLinks_AreNotTakenForFilesOverTheSizeLimit()
    {
        if (OperatingSystem.IsWindows())
            return; // A symbolic link needs extra rights on Windows; CI runs on Linux.

        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");

        Write("src/app/café.ts", "export const a = 1;\n");
        Write("src/shared/util.ts", "export const b = 2;\n");
        Directory.CreateSymbolicLink(Path.Combine(_root, "src/link"), "shared");
        Write("assets/logo.png", "not really a png");
        Write("data/seed.sql", new string('x', (int)DiffService.DefaultMaxFileBytes + 10) + "\n");
        Git("add", "-A");
        Git("update-index", "--add", "--cacheinfo", $"160000,{baseSha},vendor/lib");
        Git("commit", "-q", "-m", "head");
        var headSha = Git("rev-parse", "HEAD");

        var changed = DiffService.GetChangedFiles(_root, baseSha, headSha);
        Assert.Contains("src/app/café.ts", changed);
        Assert.Contains("vendor/lib", changed);
        Assert.Contains("src/link", changed);

        var limits = new AnalysisLimits();
        var filter = DiffService.Filter(_root, changed, limits);
        Assert.Equal(new[] { "src/app/café.ts", "src/shared/util.ts" }, filter.Kept.OrderBy(p => p, StringComparer.Ordinal));
        var reasons = filter.Skipped.ToDictionary(f => f.Path, f => f.Reason);
        Assert.Equal(ReviewSkipReason.Binary, reasons["assets/logo.png"]);
        Assert.Equal(ReviewSkipReason.OverSizeLimit, reasons["data/seed.sql"]);
        Assert.Equal(ReviewSkipReason.Missing, reasons["vendor/lib"]);
        Assert.Equal(ReviewSkipReason.Missing, reasons["src/link"]);
        // The Diff limit counts the same files that the walkthrough names as over the size limit.
        Assert.Equal(1, Assert.Single(limits.Snapshot(), l => l.Area == "Diff").Count);

        var diff = DiffService.GetUnifiedDiff(_root, baseSha, headSha);
        var section = new List<string>();
        WalkthroughMarkdown.AppendSection(section, ChangeWalkthroughBuilder.Build(filter.Kept, diff, filter.Skipped));
        var text = string.Join("\n", section);

        Assert.Contains("| `src/app` | 1 | +1 / −0 | 1 source; adds `café.ts` |", section);
        Assert.Contains("skips `assets/logo.png` (binary) and `data/seed.sql` (over the size limit)", text);
        Assert.Equal(1, text.Split("over the size limit").Length - 1);
        Assert.DoesNotContain("vendor/lib", text);
        Assert.DoesNotContain("src/link", text);
    }

    // The file list is read NUL-separated, so a name with a backslash, a tab or a trailing space is listed as it is, the same as the diff reader keys it.
    [Fact]
    public void UnusualNames_AreListedAsTheyAre_AndMatchTheDiff()
    {
        if (OperatingSystem.IsWindows())
            return; // A backslash or a tab cannot be in a Windows file name; CI runs on Linux.

        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");

        string[] names = ["src/x.js", "src\\x.js", "src/acme trail ", "src/acme\ttab.ts", "src/caf\u00e9.ts"];
        foreach (var name in names)
            Write(name, "export const a = 1;\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "head");
        var headSha = Git("rev-parse", "HEAD");

        var changed = DiffService.GetChangedFiles(_root, baseSha, headSha);
        Assert.Equal(names.Order(StringComparer.Ordinal), changed.Order(StringComparer.Ordinal));
        var added = UnifiedDiffLines.ParseAddedLines(DiffService.GetUnifiedDiff(_root, baseSha, headSha));
        Assert.Equal(names.Order(StringComparer.Ordinal), added.Order.Order(StringComparer.Ordinal));
    }
}
