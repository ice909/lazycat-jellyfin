using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Playback;

public sealed record PlayTokenPayload(
    [property: JsonPropertyName("sid")] string SessionId,
    [property: JsonPropertyName("u")] string User,
    [property: JsonPropertyName("exp")] long ExpiresAtUnixSeconds,
    [property: JsonPropertyName("fp")] string FingerprintPrefix,
    [property: JsonPropertyName("k")] string Kind = "session");

public sealed record SignStreamItem(
    FileSelection File,
    int? MaxBitrate = null,
    int? MaxWidth = null,
    int? MaxHeight = null,
    int? AudioStreamIndex = null,
    int? SubtitleStreamIndex = -1,
    bool DisableDirectPlay = false,
    bool DisableVideoCopy = false);

public sealed record SignPlaybackRequest(
    IReadOnlyList<SignStreamItem> Items,
    int? TokenTtlSeconds = null);

public sealed record LazyStreamTokenPayload(
    [property: JsonPropertyName("u")] string User,
    [property: JsonPropertyName("fn")] string Filename,
    [property: JsonPropertyName("rp")] string? RealPath,
    [property: JsonPropertyName("ow")] string? Owner,
    [property: JsonPropertyName("mb")] int? MaxBitrate,
    [property: JsonPropertyName("mw")] int? MaxWidth,
    [property: JsonPropertyName("mh")] int? MaxHeight,
    [property: JsonPropertyName("a")] int? AudioStreamIndex,
    [property: JsonPropertyName("s")] int? SubtitleStreamIndex,
    [property: JsonPropertyName("ddp")] bool DisableDirectPlay,
    [property: JsonPropertyName("dvc")] bool DisableVideoCopy,
    [property: JsonPropertyName("exp")] long ExpiresAtUnixSeconds,
    [property: JsonPropertyName("k")] string Kind = "lazy");

/// <summary>Issues and verifies HMAC-SHA256 tokens for /play/{token} and /play/stream/{lazyToken} endpoints, plus internal API auth.</summary>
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
        var payload = new PlayTokenPayload(sessionId, user, expiresAt.ToUnixTimeSeconds(), prefix, "session");
        return (SignPayload(payload), expiresAt);
    }

    public (string Token, DateTimeOffset ExpiresAt) CreateLazyToken(string user, SignStreamItem item, int? ttlSeconds = null, DateTimeOffset? now = null)
    {
        if (!LazyCatIdentity.IsValidUser(user))
        {
            throw new PlaybackException(401, "invalid_identity");
        }

        if (item.File is null)
        {
            throw new PlaybackException(400, "invalid_file_selection");
        }

        var supplied = string.IsNullOrWhiteSpace(item.File.RealPath) ? item.File.Filename : item.File.RealPath;
        if (string.IsNullOrWhiteSpace(supplied) || supplied.IndexOfAny(['\0', '\r', '\n']) >= 0 || supplied.Contains('\\', StringComparison.Ordinal))
        {
            throw new PlaybackException(400, "invalid_file_selection");
        }

        if (supplied.Contains("://", StringComparison.Ordinal))
        {
            throw new PlaybackException(422, "unmounted_source_not_supported");
        }

        if (item.MaxBitrate is <= 0 || item.MaxWidth is <= 0 || item.MaxHeight is <= 0)
        {
            throw new PlaybackException(400, "invalid_playback_options");
        }

        var effectiveTtl = Math.Clamp(ttlSeconds ?? _options.PlayTokenTtlSeconds, 60, 86400);
        var issuedAt = now ?? DateTimeOffset.UtcNow;
        var expiresAt = issuedAt.AddSeconds(effectiveTtl);
        var payload = new LazyStreamTokenPayload(
            user,
            item.File.Filename ?? string.Empty,
            item.File.RealPath,
            item.File.Owner,
            item.MaxBitrate,
            item.MaxWidth,
            item.MaxHeight,
            item.AudioStreamIndex,
            item.SubtitleStreamIndex,
            item.DisableDirectPlay,
            item.DisableVideoCopy,
            expiresAt.ToUnixTimeSeconds(),
            "lazy");
        return (SignPayload(payload), expiresAt);
    }

    public PlayTokenPayload ValidateToken(string? token, DateTimeOffset? now = null)
    {
        var payloadBytes = VerifyAndDecode(token);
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
            || !string.Equals(payload.Kind, "session", StringComparison.Ordinal)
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

    public LazyStreamTokenPayload ValidateLazyToken(string? token, DateTimeOffset? now = null)
    {
        var payloadBytes = VerifyAndDecode(token);
        LazyStreamTokenPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<LazyStreamTokenPayload>(payloadBytes);
        }
        catch (JsonException)
        {
            throw new PlaybackException(403, "invalid_play_token");
        }

        if (payload is null
            || !string.Equals(payload.Kind, "lazy", StringComparison.Ordinal)
            || !LazyCatIdentity.IsValidUser(payload.User)
            || (string.IsNullOrWhiteSpace(payload.Filename) && string.IsNullOrWhiteSpace(payload.RealPath)))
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

    private string SignPayload<T>(T payload)
    {
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var signature = HMACSHA256.HashData(_signingKey, payloadBytes);
        return $"{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(signature)}";
    }

    private byte[] VerifyAndDecode(string? token)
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

        return payloadBytes;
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
            return string.Equals(Base64UrlEncode(bytes), input, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
