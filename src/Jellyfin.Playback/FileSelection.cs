namespace Jellyfin.Playback;

public sealed record FileSelection(string Filename, string? RealPath = null, string? Owner = null, string? WebdavUrl = null);
