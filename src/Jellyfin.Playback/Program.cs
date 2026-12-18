using System.Text.Json.Serialization;
using Jellyfin.Playback;
using Microsoft.AspNetCore.StaticFiles;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("Playback").Get<PlaybackOptions>() ?? new PlaybackOptions();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<MediaSourceResolver>();
builder.Services.AddSingleton<EncoderServices>();
builder.Services.AddSingleton<PlaybackPlanner>();
builder.Services.AddSingleton<SubtitleDelivery>();
builder.Services.AddSingleton<PlaybackProgressStore>();
builder.Services.AddSingleton<MediaProbeCache>();
builder.Services.AddSingleton<PlaybackSessions>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PlaybackSessions>());
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
var app = builder.Build();
app.Use(async (context, next) =>
{
    try
    {
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers.CacheControl = "no-store";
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
app.MapGet("/api/playback/me", (HttpContext context) => Results.Ok(new { user = LazyCatIdentity.RequireUser(context) }));
app.MapGet("/api/playback/capabilities", (EncoderServices services) => Results.Ok(new
{
    version = "0.1.0",
    encoderVersion = services.Encoder.EncoderVersion.ToString(),
    hardwareAcceleration = services.Options.EnableHardwareEncoding,
    hardwareMode = services.Options.HardwareAccelerationType.ToString(),
    supportedModes = new[] { "DirectPlay", "Remux", "AudioTranscode", "VideoTranscode" }
}));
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
app.MapMethods("/api/playback/sessions/{id}/original", ["GET", "HEAD"], (HttpContext context, string id, PlaybackSessions sessions) =>
{
    var session = sessions.Get(LazyCatIdentity.RequireUser(context), id);
    var types = new FileExtensionContentTypeProvider();
    types.TryGetContentType(session.Media.OriginalPath, out var mime);
    return Results.Stream(session.OpenOriginal(), mime ?? "application/octet-stream", enableRangeProcessing: true);
});
app.MapMethods("/api/playback/sessions/{id}/hls/{streamGeneration:int}/{file}", ["GET", "HEAD"], async (HttpContext context, string id, int streamGeneration, string file, PlaybackSessions sessions) =>
{
    var session = sessions.Get(LazyCatIdentity.RequireUser(context), id);
    if (session.State is null || streamGeneration != session.StreamGeneration || (file != "index.m3u8" && !System.Text.RegularExpressions.Regex.IsMatch(file, @"^segment[0-9]{1,10}\.ts$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
    {
        throw new PlaybackException(404, "segment_not_found");
    }

    var path = Path.Combine(session.Directory, file);
    using var wait = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.Stopped);
    wait.CancelAfter(TimeSpan.FromSeconds(15));
    // temp_file makes completed segment publication atomic; wait instead of a premature 404.
    while (!File.Exists(path) && streamGeneration == session.StreamGeneration)
    {
        await Task.Delay(100, wait.Token).ConfigureAwait(false);
    }

    if (!File.Exists(path))
    {
        throw new PlaybackException(404, "segment_not_ready");
    }

    return Results.Stream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), file.EndsWith(".m3u8", StringComparison.Ordinal) ? "application/vnd.apple.mpegurl" : "video/mp2t", enableRangeProcessing: true);
});
app.MapGet("/api/playback/sessions/{id}/subtitles/{index:int}.vtt", async (HttpContext context, string id, int index, PlaybackSessions sessions, SubtitleDelivery subtitles)
    => Results.Text(await subtitles.GetWebVtt(sessions.Get(LazyCatIdentity.RequireUser(context), id), index, context.RequestAborted).ConfigureAwait(false), "text/vtt"));
app.Run();

public partial class Program;
