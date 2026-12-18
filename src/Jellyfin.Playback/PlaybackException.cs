namespace Jellyfin.Playback;

public sealed class PlaybackException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;

    public string Code { get; } = code;
}
