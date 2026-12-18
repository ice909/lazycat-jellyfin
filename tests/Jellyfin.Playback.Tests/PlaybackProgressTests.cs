using Xunit;

namespace Jellyfin.Playback.Tests;

public sealed class PlaybackProgressTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "playback-progress-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ProgressSurvivesStoreRestartAndIsIsolatedByUser()
    {
        var options = Options();
        using var media = Media("v1");
        new PlaybackProgressStore(options).Save("alice", media, 30, 100);
        var restarted = new PlaybackProgressStore(options);
        Assert.Equal(30, restarted.Read("alice", media)!.PositionSeconds);
        Assert.Null(restarted.Read("bob", media));
    }

    [Fact]
    public void ReplacedMediaDoesNotInheritOldProgress()
    {
        var store = new PlaybackProgressStore(Options());
        using var original = Media("v1");
        using var replaced = Media("v2");
        store.Save("alice", original, 30, 100);
        Assert.Null(store.Read("alice", replaced));
    }

    [Fact]
    public void CompletionIsStoredAndNonFinitePositionsAreRejected()
    {
        var store = new PlaybackProgressStore(Options());
        using var media = Media("v1");
        store.Save("alice", media, 99, 100);
        Assert.True(store.Read("alice", media)!.Completed);
        Assert.Throws<PlaybackException>(() => store.Save("alice", media, double.NaN, 100));
        Assert.Throws<PlaybackException>(() => store.Save("alice", media, -1, 100));
        Assert.Throws<PlaybackException>(() => store.Save("alice", media, 200, 100));
    }

    private PlaybackOptions Options()
    {
        Directory.CreateDirectory(_directory);
        return new PlaybackOptions { DataPath = _directory };
    }

    private OpenedMedia Media(string fingerprint)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "sample.mp4");
        File.WriteAllText(path, "media");
        return new OpenedMedia(File.OpenRead(path), path, fingerprint, 5, 0);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
