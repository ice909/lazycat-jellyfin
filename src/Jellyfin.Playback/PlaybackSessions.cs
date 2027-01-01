using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions;
using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;

namespace Jellyfin.Playback;

public sealed class PlaybackSessions(
    PlaybackOptions options,
    MediaSourceResolver resolver,
    EncoderServices services,
    PlaybackPlanner planner,
    MediaProbeCache probes,
    PlaybackTokenService tokens,
    ILogger<PlaybackSessions> logger) : BackgroundService
{
    private readonly Dictionary<string, PlaybackSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLazyLocks = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _probes = new(2);
    private readonly Dictionary<string, int> _pendingByUser = new(StringComparer.Ordinal);
    private int _pending;

    public async Task<object> ResolveAsync(string user, CreatePlaybackRequest request, CancellationToken cancellationToken)
    {
        if (request.File is null)
        {
            throw new PlaybackException(400, "invalid_playback_request");
        }

        using var media = resolver.Open(user, request.File);
        var source = await ProbeMediaAsync(media, cancellationToken).ConfigureAwait(false);
        var plan = planner.Plan(source, request);
        var state = plan.PlayMethod == PlayMethod.DirectPlay ? null : planner.BuildEncodingState(source, plan, request);
        var mode = PlaybackPlanner.Describe(plan, state);
        return new
        {
            name = source.Name,
            durationSeconds = (source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond,
            mode,
            canDirectPlay = plan.PlayMethod == PlayMethod.DirectPlay,
            reasons = (state?.TranscodeReasons ?? plan.TranscodeReasons).ToString(),
            tracks = source.MediaStreams.Select(s => new { s.Index, s.Type, s.Codec, s.Language, s.DisplayTitle, s.Channels, s.IsDefault, s.IsTextSubtitleStream }),
            subtitleIndex = plan.SubtitleStreamIndex,
            audioIndex = plan.AudioStreamIndex
        };
    }

    public async Task<object> Create(string user, CreatePlaybackRequest request, CancellationToken cancellationToken)
    {
        var session = await CreateSessionCoreAsync(user, request, lazyKey: null, cancellationToken).ConfigureAwait(false);
        return session.Response();
    }

    public async Task<PlaybackSession> GetOrCreateLazySessionAsync(string lazyToken, bool forceHls, CancellationToken cancellationToken)
    {
        var payload = tokens.ValidateLazyToken(lazyToken);
        var lazyKey = (forceHls ? "hls:" : "auto:") + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lazyToken)));

        var existing = TryFindLazySession(payload.User, lazyKey);
        if (existing is not null)
        {
            return existing;
        }

        var userLock = _userLazyLocks.GetOrAdd(payload.User, _ => new SemaphoreSlim(1));
        await userLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            existing = TryFindLazySession(payload.User, lazyKey);
            if (existing is not null)
            {
                return existing;
            }

            // Release any prior lazy-materialized session for this user so episode switches never exhaust transcode limits.
            string[] priorLazyIds;
            lock (_gate)
            {
                priorLazyIds = _sessions.Values
                    .Where(s => s.User == payload.User && s.LazyKey is not null)
                    .Select(s => s.Id)
                    .ToArray();
            }

            foreach (var oldId in priorLazyIds)
            {
                Stop(payload.User, oldId);
            }

            var remainingTtl = (int)Math.Clamp(payload.ExpiresAtUnixSeconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 60, 86400);
            var request = new CreatePlaybackRequest(
                File: new FileSelection(payload.Filename, payload.RealPath, payload.Owner),
                DeviceProfile: null,
                AudioStreamIndex: payload.AudioStreamIndex,
                SubtitleStreamIndex: payload.SubtitleStreamIndex,
                MaxBitrate: payload.MaxBitrate,
                DisableDirectPlay: forceHls || payload.DisableDirectPlay,
                DisableVideoCopy: payload.DisableVideoCopy,
                StartSeconds: 0,
                ReplacesSessionId: null,
                MaxWidth: payload.MaxWidth,
                MaxHeight: payload.MaxHeight,
                TokenTtlSeconds: remainingTtl);

            return await CreateSessionCoreAsync(payload.User, request, lazyKey, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            userLock.Release();
        }
    }

    private PlaybackSession? TryFindLazySession(string user, string lazyKey)
    {
        string? existingId;
        lock (_gate)
        {
            existingId = _sessions.Values.FirstOrDefault(s => s.User == user && !s.IsDisposed && string.Equals(s.LazyKey, lazyKey, StringComparison.Ordinal))?.Id;
        }

        if (existingId is null)
        {
            return null;
        }

        try
        {
            return Get(user, existingId);
        }
        catch (PlaybackException ex) when (ex.Status is 404 or 409)
        {
            Stop(user, existingId);
            return null;
        }
    }

    private async Task<PlaybackSession> CreateSessionCoreAsync(string user, CreatePlaybackRequest request, string? lazyKey, CancellationToken cancellationToken)
    {
        if (request.File is null)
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
            var source = await ProbeMediaAsync(media, cancellationToken).ConfigureAwait(false);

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

            if (state?.VideoStream is not null
                && !EncodingHelper.IsCopyCodec(state.OutputVideoCodec)
                && !options.EnableTonemapping
                && state.VideoStream.VideoRangeType != VideoRangeType.SDR
                && state.VideoStream.VideoRangeType != VideoRangeType.Unknown)
            {
                throw new PlaybackException(422, "hdr_transcode_not_validated");
            }

            if (plan.SubtitleStreamIndex is >= 0 && plan.SubtitleDeliveryMethod != SubtitleDeliveryMethod.External)
            {
                throw new PlaybackException(422, "subtitle_burn_in_not_available");
            }

            DynamicHlsPlan? hlsPlan = null;
            if (state is not null)
            {
                KeyframeData? keyframes = null;
                if (state.VideoStream is not null && EncodingHelper.IsCopyCodec(state.OutputVideoCodec))
                {
                    keyframes = probes.GetKeyframes(media.Fingerprint);
                    if (keyframes is null)
                    {
                        keyframes = await DynamicHlsPlan.TryExtractKeyframesAsync(
                            services.Encoder.ProbePath,
                            media.InputPath,
                            source.Container,
                            options.KeyframeExtractTimeoutSeconds,
                            cancellationToken).ConfigureAwait(false);
                        if (keyframes is { KeyframeTicks.Count: > 0 })
                        {
                            probes.SetKeyframes(media.Fingerprint, keyframes);
                        }
                    }
                }

                hlsPlan = DynamicHlsPlan.Create(source, state, options.SegmentLengthSeconds, keyframes);
            }

            var sessionId = Guid.NewGuid().ToString("N");
            var (playToken, playTokenExpiresAt) = tokens.CreateToken(sessionId, user, media.Fingerprint, request.TokenTtlSeconds);
            session = new PlaybackSession(sessionId, user, request, media, source, plan, state, hlsPlan, playToken, playTokenExpiresAt, options.CachePath, lazyKey);
            media = null; // session now owns the pinned file.
            lock (_gate)
            {
                if (state is not null && _sessions.Values.Count(s => s.State is not null) >= options.MaxTranscodes)
                {
                    throw new PlaybackException(429, "transcode_limit");
                }

                _sessions.Add(session.Id, session);
            }

            if (state is not null && hlsPlan is not null)
            {
                var startSegment = hlsPlan.FindSegmentIndex(request.StartSeconds);
                await EnsureSegmentAsync(session, startSegment, options.StartupTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return session;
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

    private async Task<MediaSourceInfo> ProbeMediaAsync(OpenedMedia media, CancellationToken cancellationToken)
    {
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

        return source;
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

    public PlaybackSession GetBySignedToken(string token)
    {
        var payload = tokens.ValidateToken(token);
        var session = Get(payload.User, payload.SessionId);
        var expectedPrefix = session.Media.Fingerprint.Length >= 16 ? session.Media.Fingerprint[..16] : session.Media.Fingerprint;
        if (!string.Equals(payload.FingerprintPrefix, expectedPrefix, StringComparison.Ordinal))
        {
            throw new PlaybackException(409, "source_changed");
        }

        return session;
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

        await session.TranscodeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Get(user, id);
            session.RestartGenerationAt(seconds);
            if (session.State is not null && session.HlsPlan is not null)
            {
                var startSegment = session.HlsPlan.FindSegmentIndex(seconds);
                session.NoteSegmentRequested(startSegment);
                StartTranscodeAtSegmentLocked(session, startSegment);
            }
        }
        finally
        {
            session.TranscodeLock.Release();
        }

        if (session.State is not null && session.HlsPlan is not null)
        {
            var startSegment = session.HlsPlan.FindSegmentIndex(seconds);
            await EnsureSegmentAsync(session, startSegment, options.StartupTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        }

        return session.Response();
    }

    public Task<string> EnsureSegmentAsync(PlaybackSession session, int segmentIndex, CancellationToken cancellationToken)
        => EnsureSegmentAsync(session, segmentIndex, options.SegmentWaitTimeoutSeconds, cancellationToken);

    private async Task<string> EnsureSegmentAsync(PlaybackSession session, int segmentIndex, int waitTimeoutSeconds, CancellationToken cancellationToken)
    {
        var plan = session.HlsPlan ?? throw new PlaybackException(404, "segment_not_found");
        if (segmentIndex < 0 || segmentIndex >= plan.Segments.Count)
        {
            throw new PlaybackException(404, "segment_not_found");
        }

        session.Touch();
        session.NoteSegmentRequested(segmentIndex);
        EvaluateThrottling(session);

        var directory = session.Directory;
        var segmentPath = Path.Combine(directory, $"segment{segmentIndex.ToString(CultureInfo.InvariantCulture)}.ts");
        if (File.Exists(segmentPath))
        {
            return segmentPath;
        }

        var effectiveStartSegment = ComputeEffectiveStartSegment(plan, segmentIndex);
        int expectedRunId;
        await session.TranscodeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.IsDisposed)
            {
                throw new PlaybackException(410, "session_ended");
            }

            directory = session.Directory;
            segmentPath = Path.Combine(directory, $"segment{segmentIndex.ToString(CultureInfo.InvariantCulture)}.ts");
            if (File.Exists(segmentPath))
            {
                return segmentPath;
            }

            var transcodeState = session.GetTranscodeState();
            var frontier = session.FindContiguousCompletedFrontier();
            var lookaheadSegments = Math.Max(1, options.DynamicSeekThresholdSeconds / Math.Max(1, plan.SegmentLengthSeconds));
            var needsRestart = !transcodeState.Running
                || transcodeState.StartSegment is null
                || segmentIndex < transcodeState.StartSegment.Value
                || (frontier is not null && segmentIndex > frontier.Value + lookaheadSegments)
                || (frontier is null && segmentIndex > transcodeState.StartSegment.Value + lookaheadSegments);

            if (needsRestart)
            {
                expectedRunId = StartTranscodeAtSegmentLocked(session, effectiveStartSegment);
            }
            else
            {
                session.ResumeTranscode();
                expectedRunId = transcodeState.RunId;
            }
        }
        finally
        {
            session.TranscodeLock.Release();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stopped);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(waitTimeoutSeconds, 5, 120)));
        try
        {
            while (true)
            {
                session.Touch();
                if (File.Exists(segmentPath))
                {
                    EvaluateThrottling(session);
                    return segmentPath;
                }

                var current = session.GetTranscodeState();
                if (current.RunId != expectedRunId)
                {
                    if (File.Exists(segmentPath))
                    {
                        return segmentPath;
                    }

                    throw new PlaybackException(404, "segment_not_ready");
                }

                if (current.Exited)
                {
                    if (File.Exists(segmentPath))
                    {
                        return segmentPath;
                    }

                    if (current.ExitCode is not null and not 0)
                    {
                        // Bounded single runtime fallback from hardware acceleration (e.g. QSV/VAAPI) to software libx264.
                        if (options.EnableHardwareFallback
                            && !session.ForceSoftwareEncoding
                            && services.Options.EnableHardwareEncoding
                            && session.State?.VideoStream is not null
                            && !EncodingHelper.IsCopyCodec(session.State.OutputVideoCodec))
                        {
                            await session.TranscodeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                            try
                            {
                                if (File.Exists(segmentPath))
                                {
                                    return segmentPath;
                                }

                                if (!session.ForceSoftwareEncoding)
                                {
                                    logger.LogWarning(
                                        "Hardware transcode ({HardwareMode}) exited with {ExitCode} for session {SessionId}; falling back to software encoding",
                                        services.Options.HardwareAccelerationType,
                                        current.ExitCode,
                                        session.Id);
                                    session.ForceSoftwareEncoding = true;
                                    expectedRunId = StartTranscodeAtSegmentLocked(session, effectiveStartSegment);
                                }
                                else
                                {
                                    expectedRunId = session.GetTranscodeState().RunId;
                                }
                            }
                            finally
                            {
                                session.TranscodeLock.Release();
                            }

                            continue;
                        }

                        logger.LogWarning("Transcode failed for session {SessionId}, exit {ExitCode}", session.Id, current.ExitCode);
                        throw new PlaybackException(422, "transcode_failed");
                    }

                    throw new PlaybackException(404, "segment_not_ready");
                }

                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (File.Exists(segmentPath))
            {
                return segmentPath;
            }

            if (session.IsDisposed)
            {
                throw new PlaybackException(410, "session_ended");
            }

            throw new PlaybackException(503, "transcode_start_timeout");
        }
    }

    private static int ComputeEffectiveStartSegment(DynamicHlsPlan plan, int segmentIndex)
    {
        // Avoid EncodingHelper's [0, Runtime - 5s] clamp drifting from -start_number near EOF.
        var totalSeconds = plan.TotalDurationSeconds;
        if (totalSeconds > 5.0 && plan.Segments[segmentIndex].StartTicks > TimeSpan.FromSeconds(totalSeconds - 5.0).Ticks)
        {
            return Math.Min(segmentIndex, plan.FindSegmentIndex(Math.Max(0, totalSeconds - 5.0)));
        }

        return segmentIndex;
    }

    private void EvaluateThrottling(PlaybackSession session)
    {
        if (!options.EnableThrottling || session.HlsPlan is null || session.IsDisposed)
        {
            return;
        }

        var state = session.GetTranscodeState();
        if (!state.Running || state.StartSegment is null)
        {
            return;
        }

        var frontier = session.FindContiguousCompletedFrontier();
        if (frontier is null)
        {
            return;
        }

        var segmentSeconds = Math.Max(1, session.HlsPlan.SegmentLengthSeconds);
        var lastRequested = Math.Max(session.LastRequestedSegment, state.StartSegment.Value);
        var leadSeconds = (frontier.Value - lastRequested) * segmentSeconds;
        var throttleLead = Math.Max(segmentSeconds * 3, options.ThrottleLeadSeconds);
        var throttleResume = Math.Clamp(options.ThrottleResumeSeconds, segmentSeconds, throttleLead - segmentSeconds);

        if (!session.IsThrottled
            && frontier.Value > state.StartSegment.Value + 1
            && leadSeconds >= throttleLead)
        {
            if (session.PauseTranscode())
            {
                logger.LogInformation(
                    "Throttled transcode for session {SessionId} at segment {Frontier} ({LeadSeconds}s ahead of segment {Requested})",
                    session.Id,
                    frontier.Value,
                    leadSeconds,
                    lastRequested);
            }
        }
        else if (session.IsThrottled && leadSeconds <= throttleResume)
        {
            if (session.ResumeTranscode())
            {
                logger.LogInformation(
                    "Resumed throttled transcode for session {SessionId} at segment {Frontier} ({LeadSeconds}s ahead of segment {Requested})",
                    session.Id,
                    frontier.Value,
                    leadSeconds,
                    lastRequested);
            }
        }
    }

    private int StartTranscodeAtSegmentLocked(PlaybackSession session, int startSegmentIndex)
    {
        CheckSpace(session);
        Directory.CreateDirectory(session.Directory);
        var state = session.State!;
        var plan = session.HlsPlan!;
        state.BaseRequest.StartTimeTicks = plan.Segments[startSegmentIndex].StartTicks;

        var helper = services.Helper;
        var encoding = services.GetEncodingOptions(session.ForceSoftwareEncoding);
        var codec = helper.GetVideoEncoder(state, encoding);
        session.VideoEncoder = state.VideoStream is null ? null : codec;
        logger.LogInformation(
            "Starting VOD HLS transcode for session {SessionId} at segment {StartSegment} ({StartSeconds:0.###}s) using video encoder {VideoEncoder} and hardware mode {HardwareMode}",
            session.Id,
            startSegmentIndex,
            plan.Segments[startSegmentIndex].StartTicks / (double)TimeSpan.TicksPerSecond,
            codec,
            encoding.HardwareAccelerationType);

        string video;
        string keyframes;
        if (state.VideoStream is null)
        {
            video = "-vn";
            keyframes = string.Empty;
        }
        else if (EncodingHelper.IsCopyCodec(codec))
        {
            video = helper.GetProgressiveVideoArguments(state, encoding, codec, EncoderPreset.veryfast) + " -start_at_zero";
            keyframes = string.Empty;
        }
        else
        {
            video = helper.GetProgressiveVideoArguments(state, encoding, codec, EncoderPreset.veryfast);
            keyframes = helper.GetHlsVideoKeyFrameArguments(state, codec, plan.SegmentLengthSeconds, isEventPlaylist: false, startNumber: startSegmentIndex);
        }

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
            "-copyts -avoid_negative_ts disabled -max_muxing_queue_size 2048",
            $"-f hls -max_delay 5000000 -hls_time {plan.SegmentLengthSeconds.ToString(CultureInfo.InvariantCulture)} -hls_segment_type mpegts -start_number {startSegmentIndex.ToString(CultureInfo.InvariantCulture)} -hls_playlist_type vod -hls_list_size 0 -hls_flags temp_file",
            "-hls_segment_filename",
            Path.Combine(session.Directory, "segment%d.ts").EscapeProcessArgument(),
            "-y",
            Path.Combine(session.Directory, "ffmpeg.m3u8").EscapeProcessArgument());
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(services.Encoder.EncoderPath, args)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        var runId = session.StartProcess(process, startSegmentIndex);
        session.LogDrain = DrainErrors(process);
        return runId;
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
        foreach (var sem in _userLazyLocks.Values)
        {
            sem.Dispose();
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reapIntervalSeconds = Math.Clamp(options.ReapIntervalSeconds, 1, 60);
        var tickIntervalSeconds = Math.Min(2, reapIntervalSeconds);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(tickIntervalSeconds));
        var lastReapUtc = DateTime.UtcNow;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                PlaybackSession[] snapshot;
                lock (_gate)
                {
                    snapshot = _sessions.Values.ToArray();
                }

                var shouldReap = DateTime.UtcNow - lastReapUtc >= TimeSpan.FromSeconds(reapIntervalSeconds);
                if (shouldReap)
                {
                    lastReapUtc = DateTime.UtcNow;
                }

                foreach (var session in snapshot)
                {
                    try
                    {
                        EvaluateThrottling(session);
                        if (!shouldReap)
                        {
                            continue;
                        }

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
