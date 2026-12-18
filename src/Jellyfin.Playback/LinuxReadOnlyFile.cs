using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Playback;

internal static partial class LinuxReadOnlyFile
{
    // Linux openat2: resolve beneath an authorized root, allowing platform bind mounts but no symlinks.
    private const long OpenAt2 = 437;

    public static (ulong Inode, long ModifiedTicks) Identity(SafeFileHandle handle)
    {
        if (Statx(handle.DangerousGetHandle().ToInt32(), string.Empty, 0x1000, 0x7ff, out var stat) != 0)
        {
            throw new PlaybackException(422, "source_stat_failed");
        }

        // statx ABI has fixed offsets on x64 and arm64. Require a regular file.
        if ((stat.Mode & 0xf000) != 0x8000)
        {
            throw new PlaybackException(422, "select_a_regular_file");
        }

        return (stat.Inode, (stat.ModifiedSeconds * TimeSpan.TicksPerSecond) + (stat.ModifiedNanoseconds / 100));
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Statx(int fd, string path, int flags, uint mask, out StatxInfo stat);

    public static SafeFileHandle Open(string root, string relative)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            throw new PlaybackException(503, "linux_openat2_required");
        }

        var directoryFd = OpenDirectory(root, 0x10000 | 0x80000);
        if (directoryFd < 0)
        {
            throw new PlaybackException(422, "source_root_unavailable");
        }

        using var directory = new SafeFileHandle((IntPtr)directoryFd, ownsHandle: true);
        var how = new OpenHow { Flags = 0x80000 | 0x800, Resolve = 0x08 | 0x04 | 0x02 };
        var fd = Syscall(OpenAt2, directory.DangerousGetHandle().ToInt32(), relative, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new PlaybackException(error == 2 ? 404 : error is 13 or 18 or 40 ? 403 : 422, error switch
            {
                2 => "source_not_found",
                13 => "source_permission_denied",
                40 => "source_symlink_not_allowed",
                18 => "source_outside_root",
                _ => "source_open_failed"
            });
        }

        var handle = new SafeFileHandle(checked((IntPtr)fd), ownsHandle: true);
        // /proc descriptor attributes expose file type without architecture-specific stat layouts.
        if ((File.GetAttributes($"/proc/self/fd/{fd}") & FileAttributes.Directory) != 0)
        {
            handle.Dispose();
            throw new PlaybackException(422, "select_a_file");
        }

        return handle;
    }

    [LibraryImport("libc", EntryPoint = "syscall", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial long Syscall(long number, int dirfd, string path, ref OpenHow how, nuint size);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int OpenDirectory(string path, int flags);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxInfo
    {
        [FieldOffset(28)]
        public ushort Mode;
        [FieldOffset(32)]
        public ulong Inode;
        [FieldOffset(112)]
        public long ModifiedSeconds;
        [FieldOffset(120)]
        public uint ModifiedNanoseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }
}
