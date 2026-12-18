namespace Jellyfin.Playback;

public sealed record PlaybackProgress(string Fingerprint, double PositionSeconds, double DurationSeconds, bool Completed, DateTimeOffset UpdatedAt);
