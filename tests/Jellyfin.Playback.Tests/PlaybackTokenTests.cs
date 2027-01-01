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
