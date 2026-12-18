using System.Diagnostics;
using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;

namespace Jellyfin.Playback;

public sealed class PlaybackSessions(PlaybackOptions options, MediaSourceResolver resolver, EncoderServices services, PlaybackPlanner planner, MediaProbeCache probes, ILogger<PlaybackSessions> logger) : BackgroundService
{
    private readonly Dictionary<string, PlaybackSession> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _probes = new(2);
    private readonly Dictionary<string, int> _pendingByUser = new(StringComparer.Ordinal);
    private int _pending;

    public async Task<object> Create(string user, CreatePlaybackRequest request, CancellationToken cancellationToken)
    {
        if (request.File is null || request.DeviceProfile is null)
        {
            throw new PlaybackException(400, "invalid_playback_request");
        }

        if (!string.IsNullOrEmpty(request.ReplacesSessionId))
        {
            // Only this user's session may be released; never raise global limits for seeking.
            Stop(user, request.ReplacesSessionId);
        }

        lock (_gate)
        {
            var pendingUser = _pendingByUser.GetValueOrDefault(user);
            if (_sessions.Count + _pending >= options.MaxSessions || _sessions.Values.Count(s => s.User == user) + pendingUser >= options.MaxSessionsPerUser)
            {
                throw new PlaybackException(429, "session_limit");
            }

            _pending++;
            _pendingByUser[user] = pendingUser + 1;
        }

        PlaybackSession? session = null;
        OpenedMedia? media = null;
        try
        {
            media = resolver.Open(user, request.File);
            await _probes.WaitAsync(cancellationToken).ConfigureAwait(false);
            MediaSourceInfo source;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(options.ProbeTimeoutSeconds));
                var cached = probes.Get(media.Fingerprint);
                source = cached ?? await services.Encoder.GetMediaInfo(
                    new MediaInfoRequest
                    {
                        MediaSource = new MediaSourceInfo { Path = media.InputPath, Protocol = MediaProtocol.File, VideoType = VideoType.VideoFile },
                        MediaType = DlnaProfileType.Video,
                        ExtractChapters = false
                    },
                    timeout.Token).ConfigureAwait(false);
                if (cached is null)
                {
                    source.Path = string.Empty;
                    source.Id = string.Empty;
                    probes.Set(media.Fingerprint, source);
                }
            }
            finally
            {
                _probes.Release();
            }

            source.Id = Guid.NewGuid().ToString("N");
            source.Path = media.InputPath;
            source.Name = Path.GetFileName(media.OriginalPath);
            source.Size = media.Length;
            source.DefaultAudioStreamIndex = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.IsDefault)?.Index
                ?? source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Audio)?.Index;
            source.DefaultSubtitleStreamIndex = null;
            source.DefaultAudioIndexSource = AudioIndexSource.None;
            // MediaSourceManager normally adds these delivery capabilities after probing.
            foreach (var stream in source.MediaStreams)
            {
                stream.SupportsExternalStream = stream.IsExternal || stream.IsTextSubtitleStream || stream.IsPgsSubtitleStream || stream.IsVobSubSubtitleStream;
            }

            if (source.MediaStreams.All(s => s.Type is not MediaStreamType.Audio and not MediaStreamType.Video))
            {
                throw new PlaybackException(422, "no_audio_or_video");
            }

            if (source.RunTimeTicks is > 0 && request.StartSeconds * TimeSpan.TicksPerSecond >= source.RunTimeTicks)
            {
                throw new PlaybackException(400, "seek_outside_media");
            }

            var plan = planner.Plan(source, request);
            var state = plan.PlayMethod == PlayMethod.DirectPlay ? null : planner.BuildEncodingState(source, plan, request);
            if (state is not null && plan.SubProtocol != MediaStreamProtocol.hls)
            {
                throw new PlaybackException(422, "output_protocol_not_supported");
            }

            if (state?.VideoStream is not null && !EncodingHelper.IsCopyCodec(state.OutputVideoCodec) && state.VideoStream.VideoRangeType != VideoRangeType.SDR && state.VideoStream.VideoRangeType != VideoRangeType.Unknown)
            {
                throw new PlaybackException(422, "hdr_transcode_not_validated");
            }

            if (plan.SubtitleStreamIndex is >= 0 && plan.SubtitleDeliveryMethod != SubtitleDeliveryMethod.External)
            {
                throw new PlaybackException(422, "subtitle_burn_in_not_available");
            }

            session = new PlaybackSession(Guid.NewGuid().ToString("N"), user, request, media, source, plan, state, options.CachePath);
            media = null; // session now owns the pinned file.
            lock (_gate)
            {
                if (state is not null && _sessions.Values.Count(s => s.State is not null) >= options.MaxTranscodes)
                {
                    throw new PlaybackException(429, "transcode_limit");
                }

                _sessions.Add(session.Id, session);
            }

            if (state is not null)
            {
                CheckSpace(session);
                Directory.CreateDirectory(session.Directory);
                await StartTranscode(session, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return session.Response();
        }
        catch
        {
            if (session is not null)
            {
                lock (_gate)
                {
                    _sessions.Remove(session.Id);
                }

                session.Dispose();
            }

            media?.Dispose();
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _pending--;
                _pendingByUser[user]--;
                if (_pendingByUser[user] == 0)
                {
                    _pendingByUser.Remove(user);
                }
            }
        }
    }

    public PlaybackSession Get(string user, string id)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var session) || session.User != user || session.IsDisposed)
            {
                throw new PlaybackException(404, "session_not_found");
            }

            // Reopening the authorized view detects unmounts, share revocation and path replacement.
            using var current = resolver.Open(user, session.Request.File);
            if (current.Fingerprint != session.Media.Fingerprint)
            {
                throw new PlaybackException(409, "source_changed");
            }

            session.Touch();
            return session;
        }
    }

    public void Stop(string user, string id)
    {
        PlaybackSession? session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out session))
            {
                return;
            }

            if (session.User != user)
            {
                throw new PlaybackException(404, "session_not_found");
            }

            _sessions.Remove(id);
        }

        session.Dispose();
    }

    public async Task<object> Seek(string user, string id, double seconds, CancellationToken cancellationToken)
    {
        var session = Get(user, id);
        var duration = (session.Source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= duration)
        {
            throw new PlaybackException(400, "seek_outside_media");
        }

        await session.SeekLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Get(user, id);
            session.RestartAt(seconds);
            if (session.State is not null)
            {
                CheckSpace(session);
                Directory.CreateDirectory(session.Directory);
                await StartTranscode(session, cancellationToken).ConfigureAwait(false);
            }

            return session.Response();
        }
        finally
        {
            session.SeekLock.Release();
        }
    }

    private async Task StartTranscode(PlaybackSession session, CancellationToken cancellationToken)
    {
        var state = session.State!;
        var helper = services.Helper;
        var encoding = services.Options;
        var codec = helper.GetVideoEncoder(state, encoding);
        session.VideoEncoder = state.VideoStream is null ? null : codec;
        logger.LogInformation("Starting session {SessionId} using video encoder {VideoEncoder} and hardware mode {HardwareMode}", session.Id, codec, encoding.HardwareAccelerationType);
        var video = state.VideoStream is null ? "-vn" : helper.GetProgressiveVideoArguments(state, encoding, codec, EncoderPreset.veryfast);
        var keyframes = state.VideoStream is null ? string.Empty : helper.GetHlsVideoKeyFrameArguments(state, codec, 2, true, 0);
        var audio = helper.GetProgressiveVideoAudioArguments(state, encoding);
        var args = string.Join(
            ' ',
            "-nostdin -hide_banner -loglevel warning",
            helper.GetInputModifier(state, encoding, "ts"),
            helper.GetInputArgument(state, encoding, "ts"),
            helper.GetMapArgs(state),
            "-map_metadata -1 -map_chapters -1 -threads 2",
            video,
            keyframes,
            audio,
            helper.GetAudioBitStreamArguments(state, "ts", state.InputContainer),
            "-max_muxing_queue_size 2048 -f hls -hls_time 2 -hls_segment_type mpegts -hls_playlist_type event -hls_list_size 0 -hls_flags temp_file",
            "-hls_segment_filename",
            Path.Combine(session.Directory, "segment%d.ts").EscapeProcessArgument(),
            "-y",
            Path.Combine(session.Directory, "index.m3u8").EscapeProcessArgument());
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(services.Encoder.EncoderPath, args)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        session.StartProcess(process);
        session.LogDrain = DrainErrors(process);
        var playlist = Path.Combine(session.Directory, "index.m3u8");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stopped);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.StartupTimeoutSeconds));
        try
        {
            while (!File.Exists(playlist))
            {
                if (process.HasExited)
                {
                    logger.LogWarning("Transcode failed for session {SessionId}, exit {ExitCode}", session.Id, process.ExitCode);
                    throw new PlaybackException(422, "transcode_failed");
                }

                await Task.Delay(100, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlaybackException(503, "transcode_start_timeout");
        }
    }

    private static async Task DrainErrors(Process process)
    {
        // Drain continuously; FFmpeg stderr may include user paths and is not exposed to callers.
        var buffer = new char[2048];
        try
        {
            while (await process.StandardError.ReadAsync(buffer).ConfigureAwait(false) != 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private void CheckSpace(PlaybackSession session)
    {
        if (new DriveInfo(Path.GetFullPath(options.CachePath)).AvailableFreeSpace < options.MinFreeBytes)
        {
            throw new PlaybackException(507, "insufficient_space");
        }

        PlaybackSession[] active;
        lock (_gate)
        {
            active = _sessions.Values.ToArray();
        }

        var cacheBytes = active.Select(s => Path.GetDirectoryName(s.Directory)!).Where(Directory.Exists).Sum(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length));
        if (cacheBytes > options.MaxCacheBytes)
        {
            throw new PlaybackException(507, "session_cache_limit");
        }
    }

    public override void Dispose()
    {
        _probes.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                PlaybackSession[] snapshot;
                lock (_gate)
                {
                    snapshot = _sessions.Values.ToArray();
                }

                foreach (var session in snapshot)
                {
                    try
                    {
                        CheckSpace(session);
                        if (DateTime.UtcNow - session.LastSeen > TimeSpan.FromSeconds(options.IdleSeconds))
                        {
                            Stop(session.User, session.Id);
                        }
                    }
                    catch (Exception ex) when (ex is PlaybackException or IOException)
                    {
                        Stop(session.User, session.Id);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            PlaybackSession[] sessions;
            lock (_gate)
            {
                sessions = _sessions.Values.ToArray();
                _sessions.Clear();
            }

            foreach (var session in sessions)
            {
                session.Dispose();
            }
        }
    }
}
