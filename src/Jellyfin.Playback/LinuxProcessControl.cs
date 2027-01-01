using System.Runtime.InteropServices;

namespace Jellyfin.Playback;

/// <summary>POSIX SIGSTOP/SIGCONT helpers for Linux FFmpeg transcoding throttling.</summary>
internal static partial class LinuxProcessControl
{
    private const int SigCont = 18;
    private const int SigStop = 19;

    public static bool TryStop(int pid) => SendSignal(pid, SigStop);

    public static bool TryContinue(int pid) => SendSignal(pid, SigCont);

    private static bool SendSignal(int pid, int signal)
    {
        if (!OperatingSystem.IsLinux() || pid <= 0)
        {
            return false;
        }

        return Kill(pid, signal) == 0;
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int sig);
}
