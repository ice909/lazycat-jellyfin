using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Playback.Tests;

public class MediaProbeCacheTests
{
    [Fact]
    public void SessionMutationsDoNotChangeCachedTracks()
    {
        var cache = new MediaProbeCache(new PlaybackOptions());
        cache.Set("file-v1", new MediaSourceInfo { MediaStreams = [new MediaStream { Index = 1, Codec = "aac" }] });
        var first = cache.Get("file-v1")!;
        first.MediaStreams[0].Codec = "changed";
        first.Id = "session";
        Assert.Equal("aac", cache.Get("file-v1")!.MediaStreams[0].Codec);
        Assert.NotEqual("session", cache.Get("file-v1")!.Id);
        Assert.Null(cache.Get("file-v2"));
    }

    [Fact]
    public void EntriesAreBoundedAndCanBeDisabled()
    {
        var cache = new MediaProbeCache(new PlaybackOptions { ProbeCacheEntries = 1 });
        cache.Set("old", new MediaSourceInfo());
        cache.Set("new", new MediaSourceInfo());
        Assert.Null(cache.Get("old"));
        Assert.NotNull(cache.Get("new"));
        var disabled = new MediaProbeCache(new PlaybackOptions { ProbeCacheEntries = 0 });
        disabled.Set("x", new MediaSourceInfo());
        Assert.Null(disabled.Get("x"));
    }
}
