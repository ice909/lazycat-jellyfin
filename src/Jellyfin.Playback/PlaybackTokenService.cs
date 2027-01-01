using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Playback;

public sealed record PlayTokenPayload(
    [property: JsonPropertyName("sid")] string SessionId,
    [property: JsonPropertyName("u")] string User,
    [property: JsonPropertyName("exp")] long ExpiresAtUnixSeconds,
    [property: JsonPropertyName("fp")] string FingerprintPrefix);

/// <summary>Issues and verifies HMAC-SHA256 tokens for /play/{token} endpoints and validates internal API calls.</summary>
public sealed class PlaybackTokenService
{
    private readonly PlaybackOptions _options;
    private readonly byte[] _signingKey;
    private readonly byte[]? _internalTokenHash;

    public PlaybackTokenService(PlaybackOptions options)
    {
        _options = options;
        _signingKey = string.IsNullOrWhiteSpace(options.SigningKey)
            ? RandomNumberGenerator.GetBytes(32)
            : SHA256.HashData(Encoding.UTF8.GetBytes(options.SigningKey));
        _internalTokenHash = string.IsNullOrWhiteSpace(options.InternalApiToken)
            ? null
            : SHA256.HashData(Encoding.UTF8.GetBytes(options.InternalApiToken));
    }

    public bool HasInternalApiToken => _internalTokenHash is not null;

    public bool IsValidInternalToken(string? supplied)
    {
        if (_internalTokenHash is null || string.IsNullOrWhiteSpace(supplied))
        {
            return false;
        }

        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        return CryptographicOperations.FixedTimeEquals(_internalTokenHash, suppliedHash);
    }

    public (string Token, DateTimeOffset ExpiresAt) CreateToken(PlaybackSession session, int? ttlSeconds = null)
        => CreateToken(session.Id, session.User, session.Media.Fingerprint, ttlSeconds);

    public (string Token, DateTimeOffset ExpiresAt) CreateToken(string sessionId, string user, string fingerprint, int? ttlSeconds = null, DateTimeOffset? now = null)
    {
        var effectiveTtl = Math.Clamp(ttlSeconds ?? _options.PlayTokenTtlSeconds, 60, 86400);
        var issuedAt = now ?? DateTimeOffset.UtcNow;
        var expiresAt = issuedAt.AddSeconds(effectiveTtl);
        var prefix = fingerprint.Length >= 16 ? fingerprint[..16] : fingerprint;
        var payload = new PlayTokenPayload(sessionId, user, expiresAt.ToUnixTimeSeconds(), prefix);
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var signature = HMACSHA256.HashData(_signingKey, payloadBytes);
        var token = $"{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(signature)}";
        return (token, expiresAt);
    }

    public PlayTokenPayload ValidateToken(string? token, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        var dot = token.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= token.Length - 1 || token.IndexOf('.', dot + 1) >= 0)
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        if (!TryBase64UrlDecode(token[..dot], out var payloadBytes)
            || !TryBase64UrlDecode(token[(dot + 1)..], out var suppliedSignature)
            || suppliedSignature.Length != 32)
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        var expectedSignature = HMACSHA256.HashData(_signingKey, payloadBytes);
        if (!CryptographicOperations.FixedTimeEquals(expectedSignature, suppliedSignature))
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        PlayTokenPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<PlayTokenPayload>(payloadBytes);
        }
        catch (JsonException)
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        if (payload is null
            || string.IsNullOrWhiteSpace(payload.SessionId)
            || !LazyCatIdentity.IsValidUser(payload.User)
            || string.IsNullOrWhiteSpace(payload.FingerprintPrefix))
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        var currentUnix = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (payload.ExpiresAtUnixSeconds <= currentUnix)
        {
            throw new PlaybackException(403, "play_token_expired");
        }

        return payload;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = [];
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2:
                padded += "==";
                break;
            case 3:
                padded += "=";
                break;
            case 1:
                return false;
        }

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
