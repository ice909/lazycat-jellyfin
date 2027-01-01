using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jellyfin.Playback;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("Playback").Get<PlaybackOptions>() ?? new PlaybackOptions();
if (string.IsNullOrWhiteSpace(options.InternalApiToken) && options.AutoGenerateInternalApiToken)
{
    Directory.CreateDirectory(options.DataPath);
    var tokenFile = Path.Combine(options.DataPath, "internal-api.token");
    if (File.Exists(tokenFile))
    {
        options.InternalApiToken = File.ReadAllText(tokenFile).Trim();
    }
    else
    {
        options.InternalApiToken = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(tokenFile, options.InternalApiToken + "\n");
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(tokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<MediaSourceResolver>();
builder.Services.AddSingleton<EncoderServices>();
builder.Services.AddSingleton<PlaybackPlanner>();
builder.Services.AddSingleton<SubtitleDelivery>();
builder.Services.AddSingleton<PlaybackProgressStore>();
builder.Services.AddSingleton<MediaProbeCache>();
builder.Services.AddSingleton<PlaybackTokenService>();
builder.Services.AddSingleton<PlaybackSessions>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PlaybackSessions>());
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
var app = builder.Build();
var tokenService = app.Services.GetRequiredService<PlaybackTokenService>();
var segmentFileRegex = new Regex(@"^segment([0-9]{1,10})\.ts$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

app.Use(async (context, next) =>
{
    try
    {
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "no-store";
            var suppliedInternalToken = ExtractInternalToken(context.Request);
            if (suppliedInternalToken is not null)
            {
                if (!tokenService.IsValidInternalToken(suppliedInternalToken))
                {
                    throw new PlaybackException(401, "invalid_token");
                }

                var internalUser = context.Request.Headers["X-Playback-User"].ToString();
                if (string.IsNullOrEmpty(internalUser))
                {
                    internalUser = context.Request.Headers["X-HC-User-ID"].ToString();
                }

                var isCapabilitiesCheck = HttpMethods.IsGet(context.Request.Method)
                    && context.Request.Path.Equals("/api/playback/capabilities", StringComparison.OrdinalIgnoreCase);
                if (!LazyCatIdentity.IsValidUser(internalUser))
                {
                    if (!isCapabilitiesCheck)
                    {
                        throw new PlaybackException(401, "login_required");
                    }
                }
                else
                {
                    context.Items["PlaybackUser"] = internalUser;
                }

                context.Items["PlaybackAuthMode"] = "internal";
            }
            else
            {
                var user = context.Request.Headers["X-HC-User-ID"].ToString();
                if (app.Environment.IsDevelopment() && !string.IsNullOrEmpty(options.DevelopmentUser))
                {
                    user = options.DevelopmentUser;
                }

                if (!LazyCatIdentity.IsValidUser(user))
                {
                    throw new PlaybackException(401, "login_required");
                }

                context.Items["PlaybackUser"] = user;
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    var origin = context.Request.Headers.Origin.ToString();
                    if (context.Request.Headers["Sec-Fetch-Site"] == "cross-site"
                        || (!string.IsNullOrEmpty(origin) && (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !string.Equals(uri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase))))
                    {
                        throw new PlaybackException(403, "cross_origin_request");
                    }
                }
            }
        }
        else if (context.Request.Path.StartsWithSegments("/play", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                throw new PlaybackException(405, "method_not_allowed");
            }
        }

        await next(context).ConfigureAwait(false);
    }
    catch (PlaybackException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.Status;
        await context.Response.WriteAsJsonAsync(new { code = ex.Code }).ConfigureAwait(false);
    }
    catch (Exception ex) when (!context.Response.HasStarted && ex is IOException or UnauthorizedAccessException)
    {
        context.Response.StatusCode = 422;
        await context.Response.WriteAsJsonAsync(new { code = "source_unavailable" }).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        context.Response.StatusCode = 504;
        await context.Response.WriteAsJsonAsync(new { code = "operation_timeout" }).ConfigureAwait(false);
    }
    catch (MediaBrowser.Common.FfmpegException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 422;
        await context.Response.WriteAsJsonAsync(new { code = "media_probe_failed" }).ConfigureAwait(false);
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/health", () => Results.Ok(new { status = "alive" }));
app.MapGet("/api/playback/me", (HttpContext context) => Results.Ok(new
{
    user = LazyCatIdentity.RequireUser(context),
    role = context.Request.Headers["X-HC-User-Role"].ToString(),
    authMode = context.Items["PlaybackAuthMode"] as string ?? "gateway"
}));
app.MapGet("/api/playback/admin/internal-token", (HttpContext context) =>
{
    if (!string.Equals(context.Items["PlaybackAuthMode"] as string ?? "gateway", "gateway", StringComparison.Ordinal))
    {
        throw new PlaybackException(403, "gateway_admin_required");
    }

    var role = context.Request.Headers["X-HC-User-Role"].ToString();
    var isAdmin = string.Equals(role, "ADMIN", StringComparison.OrdinalIgnoreCase) || app.Environment.IsDevelopment();
    if (!isAdmin)
    {
        throw new PlaybackException(403, "admin_required");
    }

    if (string.IsNullOrWhiteSpace(options.InternalApiToken))
    {
        throw new PlaybackException(404, "internal_token_not_configured");
    }

    return Results.Ok(new { internalApiToken = options.InternalApiToken });
});
app.MapGet("/api/playback/capabilities", (EncoderServices services) => Results.Ok(new
{
    version = "0.2.1",
    encoderVersion = services.Encoder.EncoderVersion.ToString(),
    hardwareAcceleration = services.Options.EnableHardwareEncoding,
    hardwareMode = services.Options.HardwareAccelerationType.ToString(),
    hardwareFallback = options.EnableHardwareFallback,
    tonemapping = options.EnableTonemapping,
    tonemappingFilters = services.SupportedTonemappingFilters,
    throttling = options.EnableThrottling,
    supportedModes = new[] { "DirectPlay", "Remux", "AudioTranscode", "VideoTranscode" },
    dynamicVodHls = true,
    signedPlayback = true,
    lazyStreamSign = true,
    internalTokenAuth = tokenService.HasInternalApiToken
}));
app.MapPost("/api/playback/resolve", async (HttpContext context, CreatePlaybackRequest request, PlaybackSessions sessions) =>
{
    RequireInternalAuthIfConfigured(context);
    return Results.Ok(await sessions.ResolveAsync(LazyCatIdentity.RequireUser(context), request, context.RequestAborted).ConfigureAwait(false));
});
app.MapPost("/api/playback/sign", (HttpContext context, SignPlaybackRequest request, PlaybackTokenService tokens) =>
{
    RequireInternalAuthIfConfigured(context);
    var user = LazyCatIdentity.RequireUser(context);
    if (request.Items is null || request.Items.Count == 0 || request.Items.Count > Math.Clamp(options.MaxSignBatchSize, 1, 500))
    {
        throw new PlaybackException(400, "invalid_sign_request");
    }

    var now = DateTimeOffset.UtcNow;
    DateTimeOffset expiresAt = default;
    var signed = new List<object>(request.Items.Count);
    foreach (var item in request.Items)
    {
        var (token, exp) = tokens.CreateLazyToken(user, item, request.TokenTtlSeconds, now);
        expiresAt = exp;
        signed.Add(new
        {
            token,
            autoUrl = $"/play/stream/{token}/media",
            hlsUrl = $"/play/stream/{token}/index.m3u8",
            masterUrl = $"/play/stream/{token}/master.m3u8"
        });
    }

    return Results.Ok(new
    {
        expiresAt = expiresAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        items = signed
    });
});
app.MapPost("/api/playback/sessions", async (HttpContext context, CreatePlaybackRequest request, PlaybackSessions sessions)
    => Results.Ok(await sessions.Create(LazyCatIdentity.RequireUser(context), request, context.RequestAborted).ConfigureAwait(false)));
app.MapPost("/api/playback/sessions/{id}/heartbeat", (HttpContext context, string id, PlaybackSessions sessions) =>
{
    sessions.Get(LazyCatIdentity.RequireUser(context), id);
    return Results.NoContent();
});
app.MapPost("/api/playback/sessions/{id}/seek", async (HttpContext context, string id, SeekRequest request, PlaybackSessions sessions)
    => Results.Ok(await sessions.Seek(LazyCatIdentity.RequireUser(context), id, request.PositionSeconds, context.RequestAborted).ConfigureAwait(false)));
app.MapPost("/api/playback/progress/resolve", (HttpContext context, FileSelection file, MediaSourceResolver resolver, PlaybackProgressStore progress) =>
{
    var user = LazyCatIdentity.RequireUser(context);
    using var media = resolver.Open(user, file);
    var saved = progress.Read(user, media);
    return Results.Ok(new { positionSeconds = saved is { Completed: false } ? saved.PositionSeconds : 0, completed = saved?.Completed ?? false });
});
app.MapPost("/api/playback/sessions/{id}/progress", (HttpContext context, string id, ProgressUpdate update, PlaybackSessions sessions, PlaybackProgressStore progress) =>
{
    var user = LazyCatIdentity.RequireUser(context);
    var session = sessions.Get(user, id);
    progress.Save(user, session.Media, update.PositionSeconds, (session.Source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond);
    return Results.NoContent();
});
app.MapDelete("/api/playback/sessions/{id}", (HttpContext context, string id, PlaybackSessions sessions) =>
{
    sessions.Stop(LazyCatIdentity.RequireUser(context), id);
    return Results.NoContent();
});
app.MapMethods("/api/playback/sessions/{id}/original", ["GET", "HEAD"], (HttpContext context, string id, PlaybackSessions sessions)
    => StreamOriginal(sessions.Get(LazyCatIdentity.RequireUser(context), id)));

app.MapMethods("/api/playback/sessions/{id}/hls/{streamGeneration:int}/{file}", ["GET", "HEAD"], async (HttpContext context, string id, int streamGeneration, string file, PlaybackSessions sessions) =>
{
    var session = sessions.Get(LazyCatIdentity.RequireUser(context), id);
    if (session.State is null || session.HlsPlan is null || streamGeneration != session.StreamGeneration)
    {
        throw new PlaybackException(404, "segment_not_found");
    }

    return await ServeHlsFile(session, file, sessions, segmentPrefix: string.Empty, mediaPlaylistUri: "index.m3u8", subtitlePlaylistPrefix: "../../subtitles/", context.RequestAborted).ConfigureAwait(false);
});
app.MapMethods("/api/playback/sessions/{id}/subtitles/{index:int}.m3u8", ["GET", "HEAD"], (HttpContext context, string id, int index, PlaybackSessions sessions) =>
{
    var session = sessions.Get(LazyCatIdentity.RequireUser(context), id);
    return ServeSubtitlePlaylist(session, index, $"{index.ToString(CultureInfo.InvariantCulture)}.vtt");
});
app.MapGet("/api/playback/sessions/{id}/subtitles/{index:int}.vtt", async (HttpContext context, string id, int index, PlaybackSessions sessions, SubtitleDelivery subtitles)
    => Results.Text(await subtitles.GetWebVtt(sessions.Get(LazyCatIdentity.RequireUser(context), id), index, context.RequestAborted).ConfigureAwait(false), "text/vtt"));

// Stateless lazy-signed stream endpoints (/play/stream/{lazyToken}/...) for multi-episode playlists and direct URL replacement.
app.MapMethods("/play/stream/{lazyToken}/media", ["GET", "HEAD"], async (HttpContext context, string lazyToken, PlaybackSessions sessions) =>
{
    var session = await sessions.GetOrCreateLazySessionAsync(lazyToken, forceHls: false, context.RequestAborted).ConfigureAwait(false);
    if (session.State is null)
    {
        return StreamOriginal(session);
    }

    return Results.Redirect($"/play/{session.PlayToken}/index.m3u8", permanent: false);
});
app.MapMethods("/play/stream/{lazyToken}/index.m3u8", ["GET", "HEAD"], async (HttpContext context, string lazyToken, PlaybackSessions sessions) =>
{
    var session = await sessions.GetOrCreateLazySessionAsync(lazyToken, forceHls: true, context.RequestAborted).ConfigureAwait(false);
    if (session.State is null || session.HlsPlan is null)
    {
        throw new PlaybackException(404, "segment_not_found");
    }

    return Results.Text(session.HlsPlan.RenderMediaPlaylist($"../../{session.PlayToken}/"), "application/vnd.apple.mpegurl");
});
app.MapMethods("/play/stream/{lazyToken}/master.m3u8", ["GET", "HEAD"], async (HttpContext context, string lazyToken, PlaybackSessions sessions) =>
{
    var session = await sessions.GetOrCreateLazySessionAsync(lazyToken, forceHls: true, context.RequestAborted).ConfigureAwait(false);
    if (session.State is null || session.HlsPlan is null)
    {
        throw new PlaybackException(404, "segment_not_found");
    }

    var prefix = $"../../{session.PlayToken}/";
    return Results.Text(
        session.HlsPlan.RenderMasterPlaylist(session.Source, session.State, session.Plan.SubtitleStreamIndex, $"{prefix}index.m3u8", $"{prefix}subtitles/"),
        "application/vnd.apple.mpegurl");
});

// Signed public playback endpoints (/play/{token}/...) for native players without platform cookies.
app.MapMethods("/play/{token}/original", ["GET", "HEAD"], (string token, PlaybackSessions sessions)
    => StreamOriginal(sessions.GetBySignedToken(token)));
app.MapMethods("/play/{token}/{file}", ["GET", "HEAD"], async (HttpContext context, string token, string file, PlaybackSessions sessions) =>
{
    var session = sessions.GetBySignedToken(token);
    if (session.State is null || session.HlsPlan is null)
    {
        throw new PlaybackException(404, "segment_not_found");
    }

    return await ServeHlsFile(session, file, sessions, segmentPrefix: string.Empty, mediaPlaylistUri: "index.m3u8", subtitlePlaylistPrefix: "subtitles/", context.RequestAborted).ConfigureAwait(false);
});
app.MapMethods("/play/{token}/subtitles/{index:int}.m3u8", ["GET", "HEAD"], (string token, int index, PlaybackSessions sessions) =>
{
    var session = sessions.GetBySignedToken(token);
    return ServeSubtitlePlaylist(session, index, $"{index.ToString(CultureInfo.InvariantCulture)}.vtt");
});
app.MapMethods("/play/{token}/subtitles/{index:int}.vtt", ["GET", "HEAD"], async (HttpContext context, string token, int index, PlaybackSessions sessions, SubtitleDelivery subtitles) =>
{
    var session = sessions.GetBySignedToken(token);
    return Results.Text(await subtitles.GetWebVtt(session, index, context.RequestAborted).ConfigureAwait(false), "text/vtt");
});

app.Run();

void RequireInternalAuthIfConfigured(HttpContext context)
{
    if (tokenService.HasInternalApiToken && !string.Equals(context.Items["PlaybackAuthMode"] as string, "internal", StringComparison.Ordinal))
    {
        throw new PlaybackException(401, "internal_token_required");
    }
}

IResult StreamOriginal(PlaybackSession session)
{
    var types = new FileExtensionContentTypeProvider();
    types.TryGetContentType(session.Media.OriginalPath, out var mime);
    return Results.Stream(session.OpenOriginal(), mime ?? "application/octet-stream", enableRangeProcessing: true);
}

async Task<IResult> ServeHlsFile(
    PlaybackSession session,
    string file,
    PlaybackSessions sessions,
    string segmentPrefix,
    string mediaPlaylistUri,
    string subtitlePlaylistPrefix,
    CancellationToken cancellationToken)
{
    var plan = session.HlsPlan!;
    if (string.Equals(file, "index.m3u8", StringComparison.Ordinal))
    {
        return Results.Text(plan.RenderMediaPlaylist(segmentPrefix), "application/vnd.apple.mpegurl");
    }

    if (string.Equals(file, "master.m3u8", StringComparison.Ordinal))
    {
        return Results.Text(plan.RenderMasterPlaylist(session.Source, session.State!, session.Plan.SubtitleStreamIndex, mediaPlaylistUri, subtitlePlaylistPrefix), "application/vnd.apple.mpegurl");
    }

    var match = segmentFileRegex.Match(file);
    if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var segmentIndex))
    {
        throw new PlaybackException(404, "segment_not_found");
    }

    var path = await sessions.EnsureSegmentAsync(session, segmentIndex, cancellationToken).ConfigureAwait(false);
    return Results.Stream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), "video/mp2t", enableRangeProcessing: true);
}

IResult ServeSubtitlePlaylist(PlaybackSession session, int index, string vttUri)
{
    var track = session.Source.MediaStreams.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Subtitle && s.Index == index);
    if (track is null || !track.IsTextSubtitleStream || track.IsExternal)
    {
        throw new PlaybackException(422, "subtitle_format_not_supported");
    }

    var plan = session.HlsPlan;
    var playlist = plan is not null
        ? plan.RenderSubtitlePlaylist(vttUri)
        : $"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:{Math.Max(1, (int)Math.Ceiling((session.Source.RunTimeTicks ?? TimeSpan.TicksPerSecond) / (double)TimeSpan.TicksPerSecond))}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:{Math.Max(1.0, (session.Source.RunTimeTicks ?? TimeSpan.TicksPerSecond) / (double)TimeSpan.TicksPerSecond):0.000000},\n{vttUri}\n#EXT-X-ENDLIST\n";
    return Results.Text(playlist, "application/vnd.apple.mpegurl");
}

static string? ExtractInternalToken(HttpRequest request)
{
    var header = request.Headers["X-Playback-Token"].ToString();
    if (!string.IsNullOrEmpty(header))
    {
        return header;
    }

    var auth = request.Headers.Authorization.ToString();
    if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return auth["Bearer ".Length..].Trim();
    }

    return null;
}

public partial class Program;
