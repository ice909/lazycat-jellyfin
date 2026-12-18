using Jellyfin.Data.Enums;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;

namespace Jellyfin.Playback;

public sealed record CreatePlaybackRequest(FileSelection File, DeviceProfile DeviceProfile, int? AudioStreamIndex = null, int? SubtitleStreamIndex = -1, int? MaxBitrate = null, bool DisableDirectPlay = false, bool DisableVideoCopy = false, double StartSeconds = 0, string? ReplacesSessionId = null);
