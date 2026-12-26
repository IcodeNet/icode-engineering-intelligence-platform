using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>What a path names, read without following a symbolic link.</summary>
internal enum UnixFileKind
{
    /// <summary>The path does not exist, or the file system could not say what it is.</summary>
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
/// lacks these calls; <see cref="SafeFileReader"/> then keeps its attribute checks only.
/// </summary>
internal static class UnixFileTypes
{
    private const int TypeMask = 0xF000;
    private const int TypeRegular = 0x8000;
    private const int TypeDirectory = 0x4000;
    private const int TypeLink = 0xA000;

    private const int ErrorNoEntry = 2;
    private const int ErrorNotDirectory = 20;

    private static readonly Lazy<bool> Available = new(Probe);

    /// <summary>True when the checks can run here: Linux or macOS, with the C library calls they need.</summary>
    public static bool Supported => (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Available.Value;

    /// <summary>What <paramref name="path"/> names, without following a symbolic link at its last part.</summary>
    public static UnixFileKind KindOf(string path)
    {
        var mode = OperatingSystem.IsLinux() ? Linux.LinkMode(path) : MacOs.LinkMode(path);
        return Kind(mode);
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading without waiting and without following a symbolic link at its last part, and returns the
    /// handle only when the open file is a regular file. Otherwise returns null with the reason: <see cref="SafeReadStatus.SymbolicLink"/>,
    /// <see cref="SafeReadStatus.NotRegularFile"/> (a directory, a named pipe, a socket or a device) or <see cref="SafeReadStatus.Missing"/>.
    /// </summary>
    public static SafeFileHandle? OpenRegular(string path, out SafeReadStatus status)
    {
        var linux = OperatingSystem.IsLinux();
        var fd = linux ? Linux.OpenNonBlocking(path) : MacOs.OpenNonBlocking(path);
        if (fd < 0)
        {
            status = OpenFailure(Marshal.GetLastPInvokeError(), linux);
            return null;
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        var kind = Kind(linux ? Linux.HandleMode(handle) : MacOs.HandleMode(handle));
        status = kind switch
        {
            UnixFileKind.Regular => SafeReadStatus.Ok,
            UnixFileKind.Missing => SafeReadStatus.Missing,
            _ => SafeReadStatus.NotRegularFile,
        };
        if (status == SafeReadStatus.Ok)
            return handle;
        handle.Dispose();
        return null;
    }

    private static SafeReadStatus OpenFailure(int error, bool linux)
    {
        // ELOOP is 40 on Linux and 62 on macOS: O_NOFOLLOW met a symbolic link at the last part of the path.
        if (error == (linux ? 40 : 62))
            return SafeReadStatus.SymbolicLink;
        return SafeReadStatus.Missing;
    }

    private static UnixFileKind Kind(int mode)
    {
        if (mode < 0)
            return UnixFileKind.Missing;
        return (mode & TypeMask) switch
        {
            TypeRegular => UnixFileKind.Regular,
            TypeDirectory => UnixFileKind.Directory,
            TypeLink => UnixFileKind.SymbolicLink,
            _ => UnixFileKind.Special,
        };
    }

    // True when the C library has the calls; an older C library without statx (glibc before 2.28) gives false.
    private static bool Probe()
    {
        try
        {
            return KindOf("/") == UnixFileKind.Directory;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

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

        [DllImport("libc", SetLastError = true)]
        private static extern int open(byte[] path, int flags);
    }
}
