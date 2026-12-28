using System.Reflection;
using System.Runtime.Versioning;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation tests of the private <c>SarifIngest.ListFiles</c> and of <see cref="SarifIngest.Clean"/>. They pin the exact listing (which
/// files, in which order, when the listing is cut and the note it then adds) and the exact cleaned text (which characters go, where the text is
/// cut, when <c>...</c> is added and what is masked), so a change to a check, a cap or an order fails one of them while the two methods are split
/// into helpers. <c>ListFiles</c> is private and is called through reflection, found by its name only (it must stay the one private static method
/// of that name). Every cap is read from <see cref="IngestLimits"/>.
/// </summary>
public sealed class SarifIngestListFilesCleanSnapshotTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eip-listfiles-" + Guid.NewGuid().ToString("N"));

    private static readonly MethodInfo ListFilesMethod =
        typeof(SarifIngest).GetMethod("ListFiles", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("SarifIngest.ListFiles was not found");

    /// <summary>A credential shape that <see cref="PolicySecretMasker.Hide"/> masks: an AWS access key id.</summary>
    private static readonly string FakeKey = "AKIA" + new string('Q', 16);

    public SarifIngestListFilesCleanSnapshotTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(_dir, "*", SearchOption.AllDirectories))
            {
                if (!OperatingSystem.IsWindows() && Directory.Exists(path) && new DirectoryInfo(path).LinkTarget == null)
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Directory.Delete(_dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort clean-up of the temporary directory.
        }
    }

    private void Touch(string relative)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private void MakeDir(string relative) => Directory.CreateDirectory(Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>Calls <c>ListFiles</c> on <paramref name="dir"/> with one note already in the list, and returns the files, the new notes and the truncated flag.</summary>
    private static (List<string> Files, List<string> Notes, bool Truncated) List(string dir)
    {
        var notes = new List<string> { "earlier" };
        var args = new object?[] { dir, notes, null };
        var files = (List<string>)ListFilesMethod.Invoke(null, args)!;
        Assert.Equal("earlier", notes[0]);
        return (files, notes.Skip(1).ToList(), (bool)args[2]!);
    }

    private (List<string> Files, List<string> Notes, bool Truncated) List() => List(_dir);

    private static string CapNote =>
        $"Ingest: the ingest directory holds more than {IngestLimits.MaxEntriesListed} entries; {IngestLimits.MaxEntriesListed} were listed (folders included), chosen by the order the file system returned them in and then by name, so not necessarily the first {IngestLimits.MaxEntriesListed} by name";

    // ---- ListFiles ----

    [Fact]
    public void AnEmptyDirectory_ListsNothing_AndIsNotTruncated()
    {
        var (files, notes, truncated) = List();
        Assert.Empty(files);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    [Fact]
    public void Files_AreRelativeWithForwardSlashes_SortedOrdinally_AcrossDirectories_AndDirectoriesAreNotListed()
    {
        foreach (var name in new[] { "b.sarif", "B.sarif", "a.sarif", "a/x.sarif", "a.b/y.sarif", "a/A/z.sarif", "_.sarif", "z/deep/q.sarif" })
            Touch(name);
        MakeDir("empty");
        var (files, notes, truncated) = List();
        // Ordinal order: upper case before lower case, '.' (0x2E) before '/' (0x2F), '_' (0x5F) between them.
        Assert.Equal(new[] { "B.sarif", "_.sarif", "a.b/y.sarif", "a.sarif", "a/A/z.sarif", "a/x.sarif", "b.sarif", "z/deep/q.sarif" }, files);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    [Fact]
    public void EveryFile_IsListed_WhateverItsExtension_AndHiddenFilesAndDirectoriesAreListedToo()
    {
        foreach (var name in new[] { "a.sarif", "b.SARIF", "c.json", "d.txt", "noext", ".hidden", ".dir/inside.sarif", "e.sarif.bak" })
            Touch(name);
        var (files, _, truncated) = List();
        Assert.Equal(new[] { ".dir/inside.sarif", ".hidden", "a.sarif", "b.SARIF", "c.json", "d.txt", "e.sarif.bak", "noext" }, files);
        Assert.False(truncated);
    }

    [Fact]
    public void MoreFilesThanMaxFiles_AreAllListed_TheFileCapIsAppliedWhenReading()
    {
        Assert.Equal(50, IngestLimits.MaxFiles);
        for (var i = 0; i < IngestLimits.MaxFiles + 1; i++)
            Touch($"f{i:D2}.sarif");
        var (files, notes, truncated) = List();
        Assert.Equal(IngestLimits.MaxFiles + 1, files.Count);
        Assert.Equal("f00.sarif", files[0]);
        Assert.Equal($"f{IngestLimits.MaxFiles:D2}.sarif", files[^1]);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    [Fact]
    public void AFileLargerThanMaxFileBytes_IsListed_TheSizeIsCheckedWhenReading()
    {
        Assert.Equal(10L * 1024 * 1024, IngestLimits.MaxFileBytes);
        using (var stream = File.Create(Path.Combine(_dir, "big.sarif")))
            stream.SetLength(IngestLimits.MaxFileBytes + 1);
        var (files, _, truncated) = List();
        Assert.Equal(new[] { "big.sarif" }, files);
        Assert.False(truncated);
    }

    [Fact]
    public void ExactlyMaxEntriesListed_AreAllListed_AndTheListingIsNotTruncated()
    {
        Assert.Equal(2000, IngestLimits.MaxEntriesListed);
        for (var i = 0; i < IngestLimits.MaxEntriesListed; i++)
            Touch($"x{i:D4}.txt");
        var (files, notes, truncated) = List();
        Assert.Equal(IngestLimits.MaxEntriesListed, files.Count);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    [Fact]
    public void ExactlyOneEntryOverMaxEntriesListed_InOneDirectory_ListsTheFirstByName_AddsTheNote_AndIsTruncated()
    {
        // With exactly MaxEntriesListed + 1 entries every entry is read, so the first MaxEntriesListed by name are listed. With more, the
        // listing reads whichever MaxEntriesListed + 1 entries the file system returns first and keeps the first MaxEntriesListed of those by
        // name, which need not be the first by name of all the entries.
        for (var i = 0; i < IngestLimits.MaxEntriesListed + 1; i++)
            Touch($"x{i:D4}.txt");
        var (files, notes, truncated) = List();
        Assert.Equal(Enumerable.Range(0, IngestLimits.MaxEntriesListed).Select(i => $"x{i:D4}.txt"), files);
        Assert.Equal(new[] { CapNote }, notes);
        Assert.True(truncated);
    }

    /// <summary>Calls <c>ListFiles</c> on the test directory with a <see cref="SarifIngest.ListingProbe"/> set, and returns the listing and the probe.</summary>
    private ((List<string> Files, List<string> Notes, bool Truncated) Listing, SarifIngest.ListingProbe Probe) ListWithProbe()
    {
        var probe = new SarifIngest.ListingProbe();
        SarifIngest.ListingProbe.Current.Value = probe;
        try
        {
            return (List(), probe);
        }
        finally
        {
            SarifIngest.ListingProbe.Current.Value = null;
        }
    }

    [Fact]
    public void AfterTheEntryCap_NoMoreFoldersAreOpened()
    {
        // 'a' sorts before the files, so it is pushed first. With MaxEntriesListed - 2 files the whole tree fits and both folders are opened.
        Touch("a/inside.txt");
        for (var i = 0; i < IngestLimits.MaxEntriesListed - 2; i++)
            Touch($"x{i:D4}.txt");
        var (listing, probe) = ListWithProbe();
        Assert.False(listing.Truncated);
        Assert.Equal(2, probe.EntriesReadPerFolder.Count);

        // Two more files put the top folder over the cap, so the walk stops there and 'a', still on the stack, is never opened.
        Touch($"x{IngestLimits.MaxEntriesListed - 2:D4}.txt");
        Touch($"x{IngestLimits.MaxEntriesListed - 1:D4}.txt");
        (listing, probe) = ListWithProbe();
        Assert.True(listing.Truncated);
        Assert.Equal(new[] { CapNote }, listing.Notes);
        Assert.Equal(new[] { IngestLimits.MaxEntriesListed + 1 }, probe.EntriesReadPerFolder);
    }

    [Fact]
    public void NoMoreThanMaxEntriesListedPlusOneEntries_AreReadFromAnyOneFolder()
    {
        // One entry over what a folder is read for: reading it, or sorting before taking, would read MaxEntriesListed + 2.
        for (var i = 0; i < IngestLimits.MaxEntriesListed + 2; i++)
            Touch($"big/x{i:D4}.txt");
        var (listing, probe) = ListWithProbe();
        Assert.True(listing.Truncated);
        // 'big' itself is the first entry counted, so MaxEntriesListed - 1 of its files are listed.
        Assert.Equal(IngestLimits.MaxEntriesListed - 1, listing.Files.Count);
        Assert.Equal(new[] { 1, IngestLimits.MaxEntriesListed + 1 }, probe.EntriesReadPerFolder);
    }

    [Fact]
    public void DirectoriesCountAsEntries_AndTheCountRunsOverTheWholeTree()
    {
        // MaxEntriesListed - 1 files and one directory fill the cap at the top; the first entry of the directory is one too many.
        for (var i = 0; i < IngestLimits.MaxEntriesListed - 1; i++)
            Touch($"x{i:D4}.txt");
        Touch("zz/a.txt");
        Touch("zz/b.txt");
        var (files, notes, truncated) = List();
        Assert.Equal(IngestLimits.MaxEntriesListed - 1, files.Count);
        Assert.DoesNotContain(files, f => f.StartsWith("zz/", StringComparison.Ordinal));
        Assert.Equal(new[] { CapNote }, notes);
        Assert.True(truncated);
    }

    [Fact]
    public void TheTree_IsWalkedLastDirectoryFirst_SoTheCapCutsTheEarlierDirectory()
    {
        // The top holds two directories (2 entries). 'b' is read before 'a', so all of 'b' and the first of 'a' by name fill the cap.
        var half = IngestLimits.MaxEntriesListed / 2;
        for (var i = 0; i < half; i++)
        {
            Touch($"a/f{i:D4}.txt");
            Touch($"b/f{i:D4}.txt");
        }
        var (files, notes, truncated) = List();
        var expected = Enumerable.Range(0, half - 2).Select(i => $"a/f{i:D4}.txt")
            .Concat(Enumerable.Range(0, half).Select(i => $"b/f{i:D4}.txt"));
        Assert.Equal(expected, files);
        Assert.Equal(new[] { CapNote }, notes);
        Assert.True(truncated);
    }

    [Fact]
    public void FilesAtMaxDepth_AreListed_AndADirectoryBelowIt_TruncatesTheListingWithoutANote()
    {
        Assert.Equal(5, IngestLimits.MaxDepth);
        Touch("top.sarif");
        Touch("a/b/c/d/e/five.sarif");
        var (files, notes, truncated) = List();
        Assert.Equal(new[] { "a/b/c/d/e/five.sarif", "top.sarif" }, files);
        Assert.Empty(notes);
        Assert.False(truncated);

        Touch("a/b/c/d/e/f/six.sarif");
        (files, notes, truncated) = List();
        Assert.Equal(new[] { "a/b/c/d/e/five.sarif", "top.sarif" }, files);
        Assert.Empty(notes);
        Assert.True(truncated);
    }

    [Fact]
    public void AnEmptyDirectoryBelowMaxDepth_AlsoTruncatesTheListing()
    {
        MakeDir("a/b/c/d/e/f");
        var (files, notes, truncated) = List();
        Assert.Empty(files);
        Assert.Empty(notes);
        Assert.True(truncated);
    }

    [Fact]
    public void Links_AreListedAsFiles_AndALinkToADirectoryIsNotFollowed()
    {
        if (OperatingSystem.IsWindows())
            return; // Making symbolic links on Windows needs a privilege that CI does not have; CI runs on Linux.
        Touch("real.sarif");
        Touch("target/inner.sarif");
        File.CreateSymbolicLink(Path.Combine(_dir, "file-link.sarif"), Path.Combine(_dir, "real.sarif"));
        Directory.CreateSymbolicLink(Path.Combine(_dir, "dir-link"), Path.Combine(_dir, "target"));
        File.CreateSymbolicLink(Path.Combine(_dir, "broken.sarif"), Path.Combine(_dir, "missing.sarif"));
        var (files, notes, truncated) = List();
        Assert.Equal(new[] { "broken.sarif", "dir-link", "file-link.sarif", "real.sarif", "target/inner.sarif" }, files);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    [FifoFact]
    public async Task ANamedPipe_IsListedAsAFile_WithoutWaitingOnIt()
    {
        Fifo.Create(Path.Combine(_dir, "pipe.sarif"));
        Touch("a.sarif");
        var (files, _, truncated) = await Fifo.RunQuickly(() => List(_dir));
        Assert.Equal(new[] { "a.sarif", "pipe.sarif" }, files);
        Assert.False(truncated);
    }

    [Fact]
    public void ABackslashInAFileName_IsListedAsAForwardSlash()
    {
        if (OperatingSystem.IsWindows())
            return; // A backslash is a separator on Windows and cannot be part of a name.
        Touch("a\\b.sarif");
        var (files, _, _) = List();
        Assert.Equal(new[] { "a/b.sarif" }, files);
    }

    [UnreadableDirectoryFact]
    [UnsupportedOSPlatform("windows")]
    public void AnUnreadableSubdirectory_IsSkippedWithoutANote_AndTheRestIsListed()
    {
        Touch("a.sarif");
        Touch("locked/hidden.sarif");
        Touch("open/b.sarif");
        File.SetUnixFileMode(Path.Combine(_dir, "locked"), UnixFileMode.None);
        var (files, notes, truncated) = List();
        Assert.Equal(new[] { "a.sarif", "open/b.sarif" }, files);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    [UnreadableDirectoryFact]
    [UnsupportedOSPlatform("windows")]
    public void AnUnreadableIngestDirectory_ListsNothing_WithoutANote()
    {
        Touch("a.sarif");
        File.SetUnixFileMode(_dir, UnixFileMode.None);
        try
        {
            var (files, notes, truncated) = List();
            Assert.Empty(files);
            Assert.Empty(notes);
            Assert.False(truncated);
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void AMissingDirectory_ListsNothing_WithoutANote()
    {
        var (files, notes, truncated) = List(Path.Combine(_dir, "missing"));
        Assert.Empty(files);
        Assert.Empty(notes);
        Assert.False(truncated);
    }

    // ---- Clean ----

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("  a b  ", "a b")]
    // Tab, line feed and carriage return become spaces, and spaces are not collapsed.
    [InlineData("a\nb\tc\rd", "a b c d")]
    [InlineData("a\n\nb", "a  b")]
    [InlineData("a  b", "a  b")]
    [InlineData("\n a \n", "a")]
    // Bidirectional, zero-width and other format characters, and line and paragraph separators, are removed.
    [InlineData("a\u202Eb\u2066c", "abc")]
    [InlineData("a\u200Bb\u200Dc\uFEFFd", "abcd")]
    [InlineData("a\u2028b\u2029c", "abc")]
    public void Clean_GivesThisText(string? value, string expected)
    {
        Assert.Equal(expected, SarifIngest.Clean(value, IngestLimits.MaxMessageLength));
    }

    [Fact]
    public void Clean_DropsControlsOtherThanLineBreaksAndTab_TurnsThoseIntoSpaces_AndReplacesLoneSurrogates()
    {
        // Kept out of InlineData: xUnit cannot carry a NUL or a lone surrogate through a test case name unchanged.
        var max = IngestLimits.MaxMessageLength;
        Assert.Equal("abc d", SarifIngest.Clean("a\u0000b\u007Fc\u0085d", max));
        Assert.Equal("ab", SarifIngest.Clean("a\u0001b\u009F", max));
        Assert.Equal("a\uFFFDb", SarifIngest.Clean("a\uD800b", max));
        Assert.Equal("a\uFFFDb", SarifIngest.Clean("a\uDC00b", max));
        Assert.Equal("a\uFFFD", SarifIngest.Clean("a\uD800", max));
        Assert.Equal("\uFFFD\uFFFD", SarifIngest.Clean("\uDC00\uD800", max));
        Assert.Equal("a\uD83D\uDE00b", SarifIngest.Clean("a\uD83D\uDE00b", max));
    }

    [Fact]
    public void Clean_AtMaxMessageLength_IsKept_AndOneOver_IsCutWithDots()
    {
        Assert.Equal(500, IngestLimits.MaxMessageLength);
        var max = IngestLimits.MaxMessageLength;
        var atMax = new string('x', max);
        Assert.Equal(atMax, SarifIngest.Clean(atMax, max));
        Assert.Equal(atMax, SarifIngest.Clean("  " + atMax + "\n", max));
        Assert.Equal(atMax + "...", SarifIngest.Clean(atMax + "y", max));
    }

    [Fact]
    public void Clean_TrimsTheEndOfTheCutTextBeforeTheDots()
    {
        Assert.Equal("abc...", SarifIngest.Clean("abc def", 4));
        Assert.Equal("abc...", SarifIngest.Clean("abc def", 3));
        Assert.Equal("abc d...", SarifIngest.Clean("abc def", 5));
        Assert.Equal("...", SarifIngest.Clean("abc", 0));
        Assert.Equal("", SarifIngest.Clean("  ", 0));
    }

    [Fact]
    public void Clean_NeverSplitsASurrogatePairAtTheCut_AndALoneSurrogateCountsAsOneCharacter()
    {
        var face = "\uD83D\uDE00";
        Assert.Equal("ab...", SarifIngest.Clean("ab" + face, 3));
        Assert.Equal("ab" + face, SarifIngest.Clean("ab" + face, 4));
        Assert.Equal("ab" + face + "...", SarifIngest.Clean("ab" + face + "c", 4));
        Assert.Equal("ab\uFFFD...", SarifIngest.Clean("ab\uD800cd", 3));
        Assert.Equal("ab\uFFFD", SarifIngest.Clean("ab\uD800", 3));
    }

    [Fact]
    public void Clean_MasksCredentials_BeforeTheCut()
    {
        Assert.Equal($"key {PolicySecretMasker.Mask} here", SarifIngest.Clean($"key {FakeKey} here", IngestLimits.MaxMessageLength));
        // The key straddles the cut at 8: it is masked first, so none of it is left.
        Assert.Equal($"key {PolicySecretMasker.Mask}...", SarifIngest.Clean($"key {FakeKey} here", 7));
        Assert.Equal("key...", SarifIngest.Clean($"key {FakeKey} here", 4));
    }

    [Fact]
    public void Clean_OfATextLongerThanTheMaskBound_CutsAtWhitespaceFirst_AndAlwaysAddsTheDots()
    {
        Assert.Equal(2000, IngestLimits.MaxMaskInputLength);
        var words = string.Concat(Enumerable.Repeat("word ", IngestLimits.MaxMaskInputLength / 5 + 1));
        Assert.Equal(string.Concat(Enumerable.Repeat("word ", IngestLimits.MaxMessageLength / 5)).TrimEnd() + "...",
            SarifIngest.Clean(words, IngestLimits.MaxMessageLength));
        // Cut back at the bound to the last whitespace, to fewer than max characters: the dots still say the text was cut.
        Assert.Equal("word...", SarifIngest.Clean("word word" + new string('x', IngestLimits.MaxMaskInputLength), IngestLimits.MaxMaskInputLength));
        // Exactly at the bound nothing is cut.
        var atBound = new string('x', IngestLimits.MaxMaskInputLength - 5) + " word";
        Assert.Equal(atBound, SarifIngest.Clean(atBound, IngestLimits.MaxMaskInputLength));
        // With no whitespace to cut at, the whole text becomes the mask.
        Assert.Equal(PolicySecretMasker.Mask + "...", SarifIngest.Clean(new string('x', IngestLimits.MaxMaskInputLength + 1), IngestLimits.MaxMessageLength));
    }

    [Fact]
    public void Clean_WithAMaxAboveTheMaskBound_BoundsTheInputAtTheMax()
    {
        var max = IngestLimits.MaxMaskInputLength + 500;
        var text = string.Concat(Enumerable.Repeat("word ", max / 5)).TrimEnd();
        Assert.Equal(max - 1, text.Length);
        Assert.Equal(text, SarifIngest.Clean(text, max));
    }
}
