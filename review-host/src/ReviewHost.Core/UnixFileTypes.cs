using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>What a path names, read without following a symbolic link.</summary>
internal enum UnixFileKind
{
    /// <summary>The call could not be made or failed for another reason, so the type is not known; the attribute checks decide.</summary>
    Unknown,
    /// <summary>The path does not exist (or a part of it is not a folder).</summary>
    Missing,
    /// <summary>A regular file.</summary>
    Regular,
    /// <summary>A directory.</summary>
    Directory,
    /// <summary>A symbolic link.</summary>
    SymbolicLink,
    /// <summary>A named pipe (FIFO), a socket, or a character or block device.</summary>
    Special,
}

/// <summary>
/// The file type checks of <see cref="SafeFileReader"/> on Linux and macOS. There .NET gives a named pipe (FIFO), a socket and a
/// character or block device the same attributes as a regular file, and opening a named pipe for reading waits until another process
/// opens it for writing. These checks read the file type from the operating system instead: <see cref="KindOf"/> with <c>lstat</c>
/// (<c>statx</c> on Linux), which does not follow a symbolic link, and <see cref="OpenRegular"/>, which opens without waiting
/// (<c>O_NONBLOCK</c>), without following a symbolic link at the last part of the path (<c>O_NOFOLLOW</c>), and then confirms with
/// <c>fstat</c> that the open file is a regular file. <see cref="Supported"/> is false on Windows, on other systems, and where the C library
/// lacks these calls or they fail on the root folder; <see cref="SafeFileReader"/> then keeps its attribute checks only.
/// A call that cannot be made or fails for an unexpected reason never refuses a file on its own: <see cref="KindOf"/> gives
/// <see cref="UnixFileKind.Unknown"/>, so the attribute checks decide; a failed <c>fstat</c> keeps the file, which is open without waiting,
/// so a read cannot wait on it; and an <c>open</c> that fails for an unexpected reason asks for the ordinary .NET open.
/// </summary>
internal static class UnixFileTypes
{
    private const int TypeMask = 0xF000;
    private const int TypeRegular = 0x8000;
    private const int TypeDirectory = 0x4000;
    private const int TypeLink = 0xA000;

    private const int ErrorNoEntry = 2;
    private const int ErrorNotDirectory = 20;
    private const int ErrorPermission = 1;
    private const int ErrorNoDevice = 6;
    private const int ErrorAccess = 13;

    private static readonly Lazy<bool> Available = new(Probe);

    /// <summary>True when the checks can run here: Linux or macOS, with the C library calls they need.</summary>
    public static bool Supported => (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Available.Value;

    /// <summary>What <paramref name="path"/> names, without following a symbolic link at its last part.</summary>
    public static UnixFileKind KindOf(string path)
    {
        try
        {
            var mode = OperatingSystem.IsLinux() ? Linux.LinkMode(path) : MacOs.LinkMode(path);
            return mode >= 0 ? Kind(mode) : KindAfterFailure(Marshal.GetLastPInvokeError());
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return UnixFileKind.Unknown;
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading without waiting and without following a symbolic link at its last part, and returns the
    /// handle when the open file is a regular file, or when <c>fstat</c> fails and the type is not known. Otherwise returns null with the
    /// reason: <see cref="SafeReadStatus.SymbolicLink"/>, <see cref="SafeReadStatus.NotRegularFile"/> (a directory, a named pipe, a socket
    /// or a device) or <see cref="SafeReadStatus.Missing"/>. <paramref name="useOrdinaryOpen"/> is true, with a null handle, when the
    /// <c>open</c> call cannot be made or fails for an unexpected reason; the caller then opens the file as .NET does.
    /// </summary>
    public static SafeFileHandle? OpenRegular(string path, out SafeReadStatus status, out bool useOrdinaryOpen)
    {
        var linux = OperatingSystem.IsLinux();
        status = SafeReadStatus.Ok;
        useOrdinaryOpen = false;
        int fd;
        try
        {
            fd = linux ? Linux.OpenNonBlocking(path) : MacOs.OpenNonBlocking(path);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            useOrdinaryOpen = true;
            return null;
        }
        if (fd < 0)
        {
            var failure = OpenFailure(Marshal.GetLastPInvokeError(), linux);
            useOrdinaryOpen = failure == null;
            status = failure ?? SafeReadStatus.Ok;
            return null;
        }
        return Confirm(new SafeFileHandle(fd, ownsHandle: true), linux, out status);
    }

    // Keeps the handle of a regular file, or of a file whose type fstat could not give; closes it otherwise.
    private static SafeFileHandle? Confirm(SafeFileHandle handle, bool linux, out SafeReadStatus status)
    {
        status = HandleStatus(HandleKind(handle, linux));
        if (status == SafeReadStatus.Ok)
            return handle;
        handle.Dispose();
        return null;
    }

    private static UnixFileKind HandleKind(SafeFileHandle handle, bool linux)
    {
        try
        {
            var mode = linux ? Linux.HandleMode(handle) : MacOs.HandleMode(handle);
            return mode >= 0 ? Kind(mode) : UnixFileKind.Unknown;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return UnixFileKind.Unknown;
        }
    }

    /// <summary>The status of an open file of the given kind. An unknown kind keeps the file: it is open without waiting, so a read cannot wait on it.</summary>
    internal static SafeReadStatus HandleStatus(UnixFileKind kind) => kind switch
    {
        UnixFileKind.Regular or UnixFileKind.Unknown => SafeReadStatus.Ok,
        _ => SafeReadStatus.NotRegularFile,
    };

    /// <summary>The kind for a failed <c>lstat</c>: missing for a path that does not exist, otherwise not known.</summary>
    internal static UnixFileKind KindAfterFailure(int error) =>
        error is ErrorNoEntry or ErrorNotDirectory ? UnixFileKind.Missing : UnixFileKind.Unknown;

    /// <summary>
    /// The status for a failed <c>open</c>, or null when the failure is unexpected and the caller should open the file as .NET does.
    /// ELOOP (40 on Linux, 62 on macOS) is a symbolic link at the last part of the path; ENXIO (6) is a socket on Linux. On macOS a socket
    /// gives EOPNOTSUPP instead, which is left unexpected on purpose: see the note at the macOS <c>open</c> declaration.
    /// </summary>
    internal static SafeReadStatus? OpenFailure(int error, bool linux)
    {
        if (error == (linux ? 40 : 62))
            return SafeReadStatus.SymbolicLink;
        return error switch
        {
            ErrorNoEntry or ErrorNotDirectory or ErrorAccess or ErrorPermission => SafeReadStatus.Missing,
            ErrorNoDevice => SafeReadStatus.NotRegularFile,
            _ => null,
        };
    }

    private static UnixFileKind Kind(int mode) => (mode & TypeMask) switch
    {
        TypeRegular => UnixFileKind.Regular,
        TypeDirectory => UnixFileKind.Directory,
        TypeLink => UnixFileKind.SymbolicLink,
        _ => UnixFileKind.Special,
    };

    // True when the calls work here: lstat of the root folder says it is a folder. A C library without statx (glibc before 2.28), or a
    // sandbox that blocks the call, gives false, so the attribute checks alone decide.
    private static bool Probe() => KindOf("/") == UnixFileKind.Directory;

    // A path as the C library takes it: UTF-8 with a closing zero byte.
    private static byte[] CPath(string path) => Encoding.UTF8.GetBytes(path + "\0");

    /// <summary>Linux: <c>statx</c>, whose layout is the same on every processor, and the <c>open</c> flags of the generic and Arm layouts.</summary>
    private static class Linux
    {
        private const int AtCurrentDirectory = -100;
        private const int AtSymlinkNoFollow = 0x100;
        private const int AtEmptyPath = 0x1000;
        private const uint StatxType = 0x1;
        private const int StatxModeOffset = 28;
        private const int StatxSize = 256;

        private const int OpenNonBlock = 0x800;
        private const int OpenCloseOnExec = 0x80000;

        // O_NOFOLLOW is 0100000 (octal) on Arm and PowerPC, 0400000 on the generic layout (x64 and others).
        private static int OpenNoFollow => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le
            ? 0x8000
            : 0x20000;

        public static int LinkMode(string path)
        {
            var buffer = new byte[StatxSize];
            return statx(AtCurrentDirectory, CPath(path), AtSymlinkNoFollow, StatxType, buffer) == 0 ? BitConverter.ToUInt16(buffer, StatxModeOffset) : -1;
        }

        public static int HandleMode(SafeFileHandle handle)
        {
            var buffer = new byte[StatxSize];
            return statx(handle, CPath(""), AtEmptyPath, StatxType, buffer) == 0 ? BitConverter.ToUInt16(buffer, StatxModeOffset) : -1;
        }

        public static int OpenNonBlocking(string path) => open(CPath(path), OpenNonBlock | OpenNoFollow | OpenCloseOnExec);

        [DllImport("libc", SetLastError = true)]
        private static extern int statx(int dirfd, byte[] path, int flags, uint mask, byte[] buffer);

        [DllImport("libc", SetLastError = true)]
        private static extern int statx(SafeFileHandle dirfd, byte[] path, int flags, uint mask, byte[] buffer);

        // Never pass O_CREAT (or O_TMPFILE) to this open. In C, open takes a variable number of arguments: a third, the mode of a new
        // file, is read only when O_CREAT or O_TMPFILE is set. It is declared here with a fixed two arguments, which is safe only while
        // neither flag is passed; with one of them the C library would read a mode that was never given.
        [DllImport("libc", SetLastError = true)]
        private static extern int open(byte[] path, int flags);
    }

    /// <summary>macOS: <c>lstat</c> and <c>fstat</c> with the 64-bit inode layout (the <c>$INODE64</c> names on x64), and the macOS <c>open</c> flags.</summary>
    private static class MacOs
    {
        private const int StatModeOffset = 4;
        private const int StatSize = 256;

        private const int OpenNonBlock = 0x4;
        private const int OpenNoFollow = 0x100;
        private const int OpenCloseOnExec = 0x1000000;

        private static bool X64 => RuntimeInformation.ProcessArchitecture == Architecture.X64;

        public static int LinkMode(string path)
        {
            var buffer = new byte[StatSize];
            var result = X64 ? lstat_x64(CPath(path), buffer) : lstat(CPath(path), buffer);
            return result == 0 ? BitConverter.ToUInt16(buffer, StatModeOffset) : -1;
        }

        public static int HandleMode(SafeFileHandle handle)
        {
            var buffer = new byte[StatSize];
            var result = X64 ? fstat_x64(handle, buffer) : fstat(handle, buffer);
            return result == 0 ? BitConverter.ToUInt16(buffer, StatModeOffset) : -1;
        }

        public static int OpenNonBlocking(string path) => open(CPath(path), OpenNonBlock | OpenNoFollow | OpenCloseOnExec);

        [DllImport("libc", SetLastError = true)]
        private static extern int lstat(byte[] path, byte[] buffer);

        [DllImport("libc", SetLastError = true, EntryPoint = "lstat$INODE64")]
        private static extern int lstat_x64(byte[] path, byte[] buffer);

        [DllImport("libc", SetLastError = true)]
        private static extern int fstat(SafeFileHandle fd, byte[] buffer);

        [DllImport("libc", SetLastError = true, EntryPoint = "fstat$INODE64")]
        private static extern int fstat_x64(SafeFileHandle fd, byte[] buffer);

        // Never pass O_CREAT to this open. In C, open takes a variable number of arguments: a third, the mode of a new file, is read
        // only when O_CREAT is set. It is declared here with a fixed two arguments, which is safe only while O_CREAT is not passed;
        // with it the C library would read a mode that was never given (on Apple silicon, variable arguments are not even passed where fixed ones are).
        // On macOS a socket does not fail this open with ENXIO, as on Linux, but with EOPNOTSUPP (102), which OpenFailure does not know,
        // so the caller falls back to the ordinary .NET open, which fails too, and the socket is reported as missing. That happens only
        // when a socket is put in place after the check: the type check in SafeFileReader.Check (lstat) already refuses a socket as not a regular file.
        [DllImport("libc", SetLastError = true)]
        private static extern int open(byte[] path, int flags);
    }
}
