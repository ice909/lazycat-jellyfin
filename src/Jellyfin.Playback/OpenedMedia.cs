using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Playback;

public sealed class OpenedMedia(FileStream stream, string originalPath, string fingerprint, long length, long modifiedTicks) : IDisposable
{
    public FileStream Stream { get; } = stream;

    public string OriginalPath { get; } = originalPath;

    // Keep this handle alive until probing/transcoding ends. No second path-based open by FFmpeg.
    public string InputPath => $"/proc/{Environment.ProcessId}/fd/{Stream.SafeFileHandle.DangerousGetHandle()}";

    public string Fingerprint { get; } = fingerprint;

    public long Length { get; } = length;

    public long ModifiedTicks { get; } = modifiedTicks;

    public void Dispose() => Stream.Dispose();
}
