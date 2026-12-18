using System.Text.Json;
using Jellyfin.Extensions.Json;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Playback;

/// <summary>Bounded, expiring probe snapshots; each caller receives independent mutable models.</summary>
public sealed class MediaProbeCache(PlaybackOptions options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTime Expires, byte[] Json)> _entries = new(StringComparer.Ordinal);

    public MediaSourceInfo? Get(string fingerprint)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(fingerprint, out var entry))
            {
                return null;
            }

            if (entry.Expires <= DateTime.UtcNow)
            {
                _entries.Remove(fingerprint);
                return null;
            }

            return JsonSerializer.Deserialize<MediaSourceInfo>(entry.Json, JsonDefaults.Options);
        }
    }

    public void Set(string fingerprint, MediaSourceInfo source)
    {
        if (options.ProbeCacheEntries <= 0)
        {
            return;
        }

        // Cache only media properties; a stale /proc handle or session identity must never escape.
        var snapshot = JsonSerializer.SerializeToUtf8Bytes<MediaSourceInfo>(source, JsonDefaults.Options);
        if (snapshot.Length > 1024 * 1024)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var expired in _entries.Where(p => p.Value.Expires <= DateTime.UtcNow).Select(p => p.Key).ToArray())
            {
                _entries.Remove(expired);
            }

            while (_entries.Count >= options.ProbeCacheEntries)
            {
                _entries.Remove(_entries.MinBy(p => p.Value.Expires).Key);
            }

            _entries[fingerprint] = (DateTime.UtcNow.AddMinutes(options.ProbeCacheMinutes), snapshot);
        }
    }
}
