using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Playback;

/// <summary>Stores bounded progress per user and media path using atomic replacement.</summary>
public sealed class PlaybackProgressStore(PlaybackOptions options)
{
    private readonly Lock _gate = new();

    public PlaybackProgress? Read(string user, OpenedMedia media)
    {
        lock (_gate)
        {
            try
            {
                var progress = JsonSerializer.Deserialize<PlaybackProgress>(File.ReadAllText(Location(user, media)));
                return progress?.Fingerprint == media.Fingerprint ? progress : null;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                return null;
            }
        }
    }

    public void Save(string user, OpenedMedia media, double seconds, double duration)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || !double.IsFinite(duration) || duration <= 0 || seconds > duration + 2)
        {
            throw new PlaybackException(400, "invalid_progress");
        }

        lock (_gate)
        {
            var path = Location(user, media);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var progress = new PlaybackProgress(media.Fingerprint, Math.Min(seconds, duration), duration, seconds >= duration - Math.Min(10, duration * 0.05), DateTimeOffset.UtcNow);
            var temporary = path + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(progress));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    private string Location(string user, OpenedMedia media)
    {
        if (!LazyCatIdentity.IsValidUser(user))
        {
            throw new PlaybackException(401, "invalid_identity");
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(media.OriginalPath)));
        return Path.Combine(options.DataPath, "progress", user, key + ".json");
    }
}
