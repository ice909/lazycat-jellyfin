using Xunit;

namespace Jellyfin.Playback.Tests;

public class PlaybackTokenTests
{
    [Fact]
    public void SignedTokenRoundTripsAndRejectsTamperingOrExpiry()
    {
        var service = new PlaybackTokenService(new PlaybackOptions
        {
            SigningKey = "unit-test-signing-key",
            InternalApiToken = "unit-test-internal-secret"
        });
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var (token, expiresAt) = service.CreateToken("sess123", "alice", "0123456789abcdef9999", ttlSeconds: 300, now: now);

        Assert.Equal(now.AddSeconds(300), expiresAt);
        var parsed = service.ValidateToken(token, now.AddSeconds(60));
        Assert.Equal("sess123", parsed.SessionId);
        Assert.Equal("alice", parsed.User);
        Assert.Equal("0123456789abcdef", parsed.FingerprintPrefix);

        var expired = Assert.Throws<PlaybackException>(() => service.ValidateToken(token, now.AddSeconds(301)));
        Assert.Equal(403, expired.Status);
        Assert.Equal("play_token_expired", expired.Code);

        var tampered = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');
        var invalid = Assert.Throws<PlaybackException>(() => service.ValidateToken(tampered, now.AddSeconds(10)));
        Assert.Equal(403, invalid.Status);
        Assert.Equal("invalid_play_token", invalid.Code);

        var otherService = new PlaybackTokenService(new PlaybackOptions { SigningKey = "different-key" });
        Assert.Equal(403, Assert.Throws<PlaybackException>(() => otherService.ValidateToken(token, now.AddSeconds(10))).Status);
    }

    [Fact]
    public void LazyStreamTokenRoundTripsAndIsIsolatedFromSessionTokens()
    {
        var service = new PlaybackTokenService(new PlaybackOptions { SigningKey = "unit-test-signing-key" });
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var item = new SignStreamItem(
            new FileSelection("/Movies/ep1.mkv", RealPath: "/lzcapp/run/mnt/home/alice/Movies/ep1.mkv"),
            MaxBitrate: 6_000_000,
            MaxHeight: 1080,
            AudioStreamIndex: 1,
            SubtitleStreamIndex: 2,
            DisableDirectPlay: true);

        var (lazyToken, expiresAt) = service.CreateLazyToken("alice", item, ttlSeconds: 600, now: now);
        Assert.Equal(now.AddSeconds(600), expiresAt);

        var parsed = service.ValidateLazyToken(lazyToken, now.AddSeconds(120));
        Assert.Equal("alice", parsed.User);
        Assert.Equal("/Movies/ep1.mkv", parsed.Filename);
        Assert.Equal(6_000_000, parsed.MaxBitrate);
        Assert.Equal(1080, parsed.MaxHeight);
        Assert.Equal(1, parsed.AudioStreamIndex);
        Assert.Equal(2, parsed.SubtitleStreamIndex);
        Assert.True(parsed.DisableDirectPlay);

        // Lazy tokens must never pass session token validation and vice versa.
        Assert.Equal(403, Assert.Throws<PlaybackException>(() => service.ValidateToken(lazyToken, now.AddSeconds(10))).Status);
        var (sessionToken, _) = service.CreateToken("sess1", "alice", "0123456789abcdef", ttlSeconds: 600, now: now);
        Assert.Equal(403, Assert.Throws<PlaybackException>(() => service.ValidateLazyToken(sessionToken, now.AddSeconds(10))).Status);

        // Expired lazy token rejected with 403.
        Assert.Equal("play_token_expired", Assert.Throws<PlaybackException>(() => service.ValidateLazyToken(lazyToken, now.AddSeconds(601))).Code);

        // Unmounted network URL rejected at sign time.
        Assert.Equal(422, Assert.Throws<PlaybackException>(() => service.CreateLazyToken("alice", new SignStreamItem(new FileSelection("http://127.0.0.1/test.mp4")))).Status);
    }

    [Fact]
    public void InternalTokenRequiresExactConfiguredSecret()
    {
        var disabled = new PlaybackTokenService(new PlaybackOptions());
        Assert.False(disabled.HasInternalApiToken);
        Assert.False(disabled.IsValidInternalToken("anything"));

        var enabled = new PlaybackTokenService(new PlaybackOptions { InternalApiToken = "s3cr3t-token-value" });
        Assert.True(enabled.HasInternalApiToken);
        Assert.True(enabled.IsValidInternalToken("s3cr3t-token-value"));
        Assert.False(enabled.IsValidInternalToken("wrong-token"));
        Assert.False(enabled.IsValidInternalToken(string.Empty));
        Assert.False(enabled.IsValidInternalToken(null));
    }
}
