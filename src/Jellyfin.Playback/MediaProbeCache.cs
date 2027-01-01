using System.Text.Json;
using Jellyfin.Extensions.Json;
using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Playback;

/// <summary>Bounded, expiring probe snapshots; each caller receives independent mutable models.</summary>
public sealed class MediaProbeCache(PlaybackOptions options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTime Expires, byte[] Json)> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime Expires, KeyframeData Data)> _keyframes = new(StringComparer.Ordinal);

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

    public KeyframeData? GetKeyframes(string fingerprint)
    {
        lock (_gate)
        {
            if (!_keyframes.TryGetValue(fingerprint, out var entry))
            {
                return null;
            }

            if (entry.Expires <= DateTime.UtcNow)
            {
                _keyframes.Remove(fingerprint);
                return null;
            }

            return entry.Data;
        }
    }

    public void SetKeyframes(string fingerprint, KeyframeData data)
    {
        if (options.ProbeCacheEntries <= 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var expired in _keyframes.Where(p => p.Value.Expires <= DateTime.UtcNow).Select(p => p.Key).ToArray())
            {
                _keyframes.Remove(expired);
            }

            while (_keyframes.Count >= options.ProbeCacheEntries)
            {
                _keyframes.Remove(_keyframes.MinBy(p => p.Value.Expires).Key);
            }

            _keyframes[fingerprint] = (DateTime.UtcNow.AddMinutes(options.ProbeCacheMinutes), data);
        }
    }
}
