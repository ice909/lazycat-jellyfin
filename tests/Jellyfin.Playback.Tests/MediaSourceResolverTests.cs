using Jellyfin.Playback;
using Xunit;

namespace Jellyfin.Playback.Tests;

public sealed class MediaSourceResolverTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "playback-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SelectedUnicodeFileIsPinnedAcrossPathReplacement()
    {
        var resolver = CreateResolver();
        var path = Path.Combine(_directory, "home", "alice", "中文 movie.mp4");
        await File.WriteAllTextAsync(path, "original", TestContext.Current.CancellationToken);
        using var media = resolver.Open("alice", new FileSelection("/中文 movie.mp4"));
        File.Move(path, path + ".old");
        await File.WriteAllTextAsync(path, "replaced", TestContext.Current.CancellationToken);
        using var reader = new StreamReader(media.InputPath);
        Assert.Equal("original", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("../bob/private.mp4")]
    [InlineData("../../outside.mp4")]
    public void TraversalCannotLeaveUserRoot(string filename)
    {
        var resolver = CreateResolver();
        var error = Assert.Throws<PlaybackException>(() => resolver.Open("alice", new FileSelection(filename)));
        Assert.Equal(403, error.Status);
    }

    [Fact]
    public void PickerOwnerDoesNotAuthorizeAnotherUser()
    {
        var resolver = CreateResolver();
        var error = Assert.Throws<PlaybackException>(() => resolver.Open("alice", new FileSelection("/private.mp4", Owner: "bob")));
        Assert.Equal(403, error.Status);
    }

    [Fact]
    public void SharedOwnerIsAcceptedOnlyWithinRecipientShareTree()
    {
        var resolver = CreateResolver();
        var folder = Path.Combine(_directory, "home", "alice", ".shared-center", "bob-video");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "movie.mp4"), "shared");
        using var media = resolver.Open("alice", new FileSelection("/.shared-center/bob-video/movie.mp4", Owner: "bob"));
        Assert.Equal(6, media.Length);
    }

    [Fact]
    public void PlatformRemoteAliasResolvesWithoutFollowingArbitrarySymlinks()
    {
        var resolver = CreateResolver();
        var remote = Path.Combine(_directory, "remote", "alice", "NAS");
        Directory.CreateDirectory(remote);
        File.WriteAllText(Path.Combine(remote, "movie.mkv"), "media");
        Directory.CreateSymbolicLink(Path.Combine(_directory, "home", "alice", ".remotefs"), Path.GetDirectoryName(remote)!);
        using var media = resolver.Open("alice", new FileSelection("/.remotefs/NAS/movie.mkv"));
        Assert.Equal(5, media.Length);
        using var absolute = resolver.Open("alice", new FileSelection("unused", RealPath: Path.Combine(_directory, "home", "alice", ".remotefs", "NAS", "movie.mkv")));
        Assert.Equal(media.Fingerprint, absolute.Fingerprint);
    }

    [Fact]
    public void MediaAliasCannotEnterAnotherUsersRemoteMount()
    {
        var resolver = CreateResolver();
        Assert.Equal(403, Assert.Throws<PlaybackException>(() => resolver.Open("alice", new FileSelection("/.media/RemoteFS/bob/movie.mkv"))).Status);
    }

    [Fact]
    public void SymlinkCannotExposeAnotherUser()
    {
        var resolver = CreateResolver();
        var secret = Path.Combine(_directory, "home", "bob", "private.mp4");
        File.WriteAllText(secret, "secret");
        File.CreateSymbolicLink(Path.Combine(_directory, "home", "alice", "link.mp4"), secret);
        Assert.Equal(403, Assert.Throws<PlaybackException>(() => resolver.Open("alice", new FileSelection("link.mp4"))).Status);
    }

    [Fact]
    public void DirectoryIsNotAcceptedAsMedia()
    {
        var resolver = CreateResolver();
        Directory.CreateDirectory(Path.Combine(_directory, "home", "alice", "folder"));
        Assert.Equal(422, Assert.Throws<PlaybackException>(() => resolver.Open("alice", new FileSelection("folder"))).Status);
    }

    [Fact]
    public void RemoteMountStaysWithinCurrentUserRoot()
    {
        var resolver = CreateResolver();
        var path = Path.Combine(_directory, "remote", "alice", "NAS", "movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "media");
        using var media = resolver.Open("alice", new FileSelection("/movie.mkv", RealPath: path));
        Assert.Equal(5, media.Length);
    }

    [Fact]
    public void ReopeningUnchangedFileProducesSameFingerprint()
    {
        var resolver = CreateResolver();
        File.WriteAllText(Path.Combine(_directory, "home", "alice", "stable.mp4"), "media");
        using var first = resolver.Open("alice", new FileSelection("stable.mp4"));
        using var second = resolver.Open("alice", new FileSelection("stable.mp4"));
        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public void ArbitraryNetworkUrlIsNotFetched()
    {
        var resolver = CreateResolver();
        Assert.Equal(422, Assert.Throws<PlaybackException>(() => resolver.Open("alice", new FileSelection("http://127.0.0.1/private"))).Status);
    }

    private MediaSourceResolver CreateResolver()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "home", "alice"));
        Directory.CreateDirectory(Path.Combine(_directory, "home", "bob"));
        return new MediaSourceResolver(new PlaybackOptions { HomeRoot = Path.Combine(_directory, "home"), RemoteRoot = Path.Combine(_directory, "remote") });
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
