using MediaBrowser.Model.Dlna;

namespace Jellyfin.Playback;

public sealed record CreatePlaybackRequest(
    FileSelection File,
    DeviceProfile? DeviceProfile = null,
    int? AudioStreamIndex = null,
    int? SubtitleStreamIndex = -1,
    int? MaxBitrate = null,
    bool DisableDirectPlay = false,
    bool DisableVideoCopy = false,
    double StartSeconds = 0,
    string? ReplacesSessionId = null,
    int? MaxWidth = null,
    int? MaxHeight = null,
    int? TokenTtlSeconds = null);
