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

    // A name that git wrote quoted with bytes that are not valid UTF-8 is never opened, even when a file of that exact text exists.
    [Fact]
    public void ANameThatIsNotValidUtf8_IsNotOpened_AndIsCountedOnce()
    {
        const string lossy = "\"src/caf\\351.js\"";
        Write(lossy, "c\n");
        Write("src/caf\uFFFD.js", "c\n");
        var skips = new SafeReadSkips();

        var read = SafeFileReader.ReadText(_root, lossy);
        skips.Record(read.Status, lossy);
        skips.Record(SafeFileReader.Check(_root, lossy, out var full), lossy);

        Assert.Equal(SafeReadStatus.NameNotUtf8, read.Status);
        Assert.Equal("", read.Text);
        Assert.Equal("", full);
        Assert.Equal(1, skips.NamesNotUtf8);
        Assert.Equal("x: 1 changed file(s) were not read (name not valid UTF-8: 1)", skips.ToNote("x"));
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.ReadText(_root, "src/caf\uFFFD.js").Status);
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

    [FifoFact]
    public async Task NamedPipe_IsNotARegularFile_AndIsRefusedWithoutWaiting()
    {
        Fifo.Create(Path.Combine(_root, "src", "pipe.ts"));

        var statuses = await Fifo.RunQuickly(() => new[]
        {
            SafeFileReader.Check(_root, "src/pipe.ts", out _),
            SafeFileReader.ReadLines(_root, "src/pipe.ts").Status,
            SafeFileReader.ReadText(_root, "src/pipe.ts").Status,
        });

        Assert.All(statuses, s => Assert.Equal(SafeReadStatus.NotRegularFile, s));
    }

    [FifoFact]
    public async Task NamedPipe_PutInPlaceAfterTheCheck_IsRefusedByTheOpen_WithoutWaiting()
    {
        // The race: the check saw a regular file, then the path became a named pipe before the open. The open must not wait on it.
        Write("src/a.ts", "x\n");
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.Check(_root, "src/a.ts", out var full));
        File.Delete(full);
        Fifo.Create(full);

        var (stream, status) = await Fifo.RunQuickly(() => (SafeFileReader.OpenForRead(full, out var s), s));

        Assert.Null(stream);
        Assert.Equal(SafeReadStatus.NotRegularFile, status);
    }

    [SymlinkFact]
    public void SymbolicLink_PutInPlaceAfterTheCheck_IsRefusedByTheOpen()
    {
        Write("real.ts", "x\n");
        Write("src/a.ts", "x\n");
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.Check(_root, "src/a.ts", out var full));
        File.Delete(full);
        File.CreateSymbolicLink(full, Path.Combine(_root, "real.ts"));

        using var stream = SafeFileReader.OpenForRead(full, out var status);

        if (OperatingSystem.IsWindows())
            return; // Windows keeps the attribute checks of Check only.
        Assert.Null(stream);
        Assert.Equal(SafeReadStatus.SymbolicLink, status);
    }

    [FifoFact]
    public async Task Socket_IsNotARegularFile()
    {
        var path = Path.Combine(_root, "src", "s.sock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));

        var status = await Fifo.RunQuickly(() => SafeFileReader.ReadText(_root, "src/s.sock").Status);

        Assert.Equal(SafeReadStatus.NotRegularFile, status);
    }

    [FifoFact]
    public async Task CharacterDevice_IsNotARegularFile()
    {
        // /dev/null is a character device; with /dev as the root it is inside the "repository" and reached through no symbolic link.
        var status = await Fifo.RunQuickly(() => SafeFileReader.ReadText("/dev", "null").Status);

        Assert.Equal(SafeReadStatus.NotRegularFile, status);
    }

    [Fact]
    public void RegularFile_IsOpenedForRead()
    {
        Write("src/a.ts", "hello");
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.Check(_root, "src/a.ts", out var full));

        using var stream = SafeFileReader.OpenForRead(full, out var status);

        Assert.Equal(SafeReadStatus.Ok, status);
        Assert.NotNull(stream);
        Assert.Equal("hello", new StreamReader(stream).ReadToEnd());
    }

    [Fact]
    public void AnUnusableTypeCall_NeverRefusesAFile_AndTheKnownKindsKeepTheirStatus()
    {
        // statx or lstat failing for an unexpected reason gives Unknown, which leaves the decision to the attribute checks.
        Assert.Equal(UnixFileKind.Unknown, UnixFileTypes.KindAfterFailure(38)); // ENOSYS on Linux: the call is not there
        Assert.Equal(UnixFileKind.Unknown, UnixFileTypes.KindAfterFailure(1)); // EPERM: a sandbox blocks the call
        Assert.Equal(UnixFileKind.Missing, UnixFileTypes.KindAfterFailure(2)); // ENOENT: no such file
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.UnixStatus(UnixFileKind.Unknown));
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.UnixStatus(UnixFileKind.Regular));
        Assert.Equal(SafeReadStatus.NotRegularFile, SafeFileReader.UnixStatus(UnixFileKind.Special));
        Assert.Equal(SafeReadStatus.SymbolicLink, SafeFileReader.UnixStatus(UnixFileKind.SymbolicLink));

        // fstat failing after the open keeps the file: it is open without waiting, so a read cannot wait on it.
        Assert.Equal(SafeReadStatus.Ok, UnixFileTypes.HandleStatus(UnixFileKind.Unknown));
        Assert.Equal(SafeReadStatus.NotRegularFile, UnixFileTypes.HandleStatus(UnixFileKind.Special));

        // open failing for an unexpected reason (null) falls back to the ordinary .NET open.
        Assert.Null(UnixFileTypes.OpenFailure(22, linux: true)); // EINVAL, for example a flag the system does not know
        Assert.Equal(SafeReadStatus.SymbolicLink, UnixFileTypes.OpenFailure(40, linux: true));
        Assert.Equal(SafeReadStatus.SymbolicLink, UnixFileTypes.OpenFailure(62, linux: false));
        Assert.Equal(SafeReadStatus.Missing, UnixFileTypes.OpenFailure(2, linux: true));
        Assert.Equal(SafeReadStatus.NotRegularFile, UnixFileTypes.OpenFailure(6, linux: true)); // ENXIO: a socket
    }

    [FifoFact]
    public async Task WhereTheTypeCallsWork_ARegularFileIsRead_AndANamedPipeIsRefused()
    {
        Assert.True(UnixFileTypes.Supported);
        Write("src/a.ts", "x\n");
        Fifo.Create(Path.Combine(_root, "src", "pipe.ts"));

        var (regular, pipe) = await Fifo.RunQuickly(() => (UnixFileTypes.KindOf(Path.Combine(_root, "src", "a.ts")), UnixFileTypes.KindOf(Path.Combine(_root, "src", "pipe.ts"))));

        Assert.Equal(UnixFileKind.Regular, regular);
        Assert.Equal(UnixFileKind.Special, pipe);
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.ReadText(_root, "src/a.ts").Status);
    }
}
