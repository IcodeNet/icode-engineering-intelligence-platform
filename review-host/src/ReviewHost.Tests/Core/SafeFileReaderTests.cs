using ReviewHost.Contracts;
using ReviewHost.Tests.Skills;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class SafeFileReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-safe-read-{Guid.NewGuid():N}");

    public SafeFileReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Write(string relative, string content)
    {
        var full = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void RegularFile_IsReadWithLineNumbers_SplitOnNewlineOnly()
    {
        Write("src/a.ts", "one\r\ntwo\nthree");

        var result = SafeFileReader.ReadLines(_root, "src/a.ts");

        Assert.Equal(SafeReadStatus.Ok, result.Status);
        Assert.Equal(["one", "two", "three"], result.Lines.Select(l => l.Text));
        Assert.Equal([1, 2, 3], result.Lines.Select(l => l.Number));
    }

    [Fact]
    public void MissingFile_IsReportedAsMissing()
    {
        Assert.Equal(SafeReadStatus.Missing, SafeFileReader.ReadLines(_root, "nope.ts").Status);
        Assert.Equal(SafeReadStatus.Missing, SafeFileReader.ReadText(_root, "nope/deeper.ts").Status);
    }

    [SymlinkFact]
    public void SymlinkedFile_IsSkipped()
    {
        Write("real.ts", "x\n");
        File.CreateSymbolicLink(Path.Combine(_root, "link.ts"), Path.Combine(_root, "real.ts"));

        Assert.Equal(SafeReadStatus.SymbolicLink, SafeFileReader.ReadLines(_root, "link.ts").Status);
        Assert.Equal(SafeReadStatus.SymbolicLink, SafeFileReader.ReadText(_root, "link.ts").Status);
    }

    [SymlinkFact]
    public void FileUnderASymlinkedDirectory_IsSkipped()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"eip-safe-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret.ts"), "x\n");
            Directory.CreateSymbolicLink(Path.Combine(_root, "docs"), outside);

            Assert.Equal(SafeReadStatus.SymbolicLink, SafeFileReader.ReadLines(_root, "docs/secret.ts").Status);
        }
        finally
        {
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [SymlinkFact]
    public void SymlinkToADevice_IsSkippedWithoutReading()
    {
        if (!File.Exists("/dev/zero"))
            return;
        File.CreateSymbolicLink(Path.Combine(_root, "zero.ts"), "/dev/zero");

        var result = SafeFileReader.ReadLines(_root, "zero.ts");

        Assert.Equal(SafeReadStatus.SymbolicLink, result.Status);
        Assert.Empty(result.Lines);
    }

    [Fact]
    public void PathOutsideTheRepository_IsSkipped()
    {
        Assert.Equal(SafeReadStatus.OutsideRepository, SafeFileReader.ReadLines(_root, "../../../../../../../../dev/zero").Status);
        Assert.Equal(SafeReadStatus.OutsideRepository, SafeFileReader.ReadText(_root, "../outside.ts").Status);
    }

    [Fact]
    public void Directory_IsNotARegularFile()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src"));

        Assert.Equal(SafeReadStatus.NotRegularFile, SafeFileReader.ReadLines(_root, "src").Status);
    }

    [Fact]
    public void OversizeFile_IsSkipped()
    {
        Write("big.ts", new string('x', (int)SafeFileReader.MaxFileBytes + 10));

        var result = SafeFileReader.ReadLines(_root, "big.ts");

        Assert.Equal(SafeReadStatus.TooLarge, result.Status);
        Assert.Empty(result.Lines);
        Assert.Equal(SafeReadStatus.TooLarge, SafeFileReader.ReadText(_root, "big.ts").Status);
    }

    [Fact]
    public void VeryLongLine_IsCut_AndLaterLinesKeepTheirNumbers()
    {
        Write("long.ts", new string('a', 500_000) + "\nnext\n");

        var result = SafeFileReader.ReadLines(_root, "long.ts");

        Assert.Equal(SafeReadStatus.Ok, result.Status);
        Assert.Equal(SafeFileReader.MaxLineLength + 1, result.Lines[0].Text.Length);
        Assert.Equal(new SafeLine(2, "next"), result.Lines[1]);
    }

    [Fact]
    public void MaxLines_StopsOneLinePastTheCap()
    {
        Write("many.ts", string.Concat(Enumerable.Repeat("x\n", 50)));

        var result = SafeFileReader.ReadLines(_root, "many.ts", 10);

        Assert.Equal(11, result.Lines.Count);
    }

    [Fact]
    public void Skips_GiveOneCombinedNote_WithACountPerReason_AndIgnoreMissingFilesAndDirectories()
    {
        var skips = new SafeReadSkips();
        skips.Record(SafeReadStatus.Ok);
        skips.Record(SafeReadStatus.Missing);
        skips.Record(SafeReadStatus.NotRegularFile);
        skips.Record(SafeReadStatus.OutsideRepository);
        Assert.Null(skips.ToNote("x"));

        skips.Record(SafeReadStatus.SymbolicLink);
        skips.Record(SafeReadStatus.SymbolicLink);
        skips.Record(SafeReadStatus.TooLarge);

        Assert.Equal(2, skips.SymbolicLinks);
        Assert.Equal(1, skips.TooLarge);
        Assert.Equal("x: 3 changed file(s) were not read (symbolic link or under one: 2; larger than 2 MB: 1)", skips.ToNote("x"));
    }

    [Fact]
    public void Skips_CountEachPathOnce_HoweverManyChecksSkipIt()
    {
        var skips = new SafeReadSkips();

        // Three checks skip the same two files; a Windows-style path is the same file.
        foreach (var _ in new[] { "secretScan", "customRules", "suppressions" })
        {
            skips.Record(SafeReadStatus.SymbolicLink, "src/link.ts");
            skips.Record(SafeReadStatus.TooLarge, "src\\big.ts");
        }
        skips.Record(SafeReadStatus.TooLarge, "src/big.ts");
        skips.Record(SafeReadStatus.TooLarge, "src/other-big.ts");

        Assert.Equal("Safe file reads: 3 changed file(s) were not read (symbolic link or under one: 1; larger than 2 MB: 2)", skips.ToNote("Safe file reads"));
    }

    [Fact]
    public void Check_UsesTheGivenSizeLimit()
    {
        Write("a.yml", new string('x', 100));

        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.Check(_root, "a.yml", out _, 100));
        Assert.Equal(SafeReadStatus.TooLarge, SafeFileReader.Check(_root, "a.yml", out _, 99));
    }
}
