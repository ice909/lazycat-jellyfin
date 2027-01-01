using System.Diagnostics;
using System.Globalization;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Playback;

public sealed class PlaybackSession : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopped = new();
    private readonly string _cachePath;
    private Process? _process;
    private long _lastSeenTicks = DateTime.UtcNow.Ticks;
    private bool _disposed;
    private int _transcodeRunId;
    private int? _activeTranscodeStartSegment;
    private int _lastRequestedSegment;
    private bool _isThrottled;
    private bool _forceSoftwareEncoding;

    public PlaybackSession(
        string id,
        string user,
        CreatePlaybackRequest request,
        OpenedMedia media,
        MediaSourceInfo source,
        StreamInfo plan,
        EncodingJobInfo? state,
        DynamicHlsPlan? hlsPlan,
        string playToken,
        DateTimeOffset playTokenExpiresAt,
        string cachePath,
        string? lazyKey = null)
    {
        Id = id;
        User = user;
        Request = request;
        Media = media;
        Source = source;
        Plan = plan;
        State = state;
        HlsPlan = hlsPlan;
        PlayToken = playToken;
        PlayTokenExpiresAt = playTokenExpiresAt;
        LazyKey = lazyKey;
        _cachePath = cachePath;
        Directory = Path.Combine(cachePath, "sessions", id, "0");
    }

    public string Id { get; }

    public string User { get; }

    public string? LazyKey { get; }

    public CreatePlaybackRequest Request { get; private set; }

    public OpenedMedia Media { get; }

    public MediaSourceInfo Source { get; }

    public StreamInfo Plan { get; }

    public EncodingJobInfo? State { get; }

    public DynamicHlsPlan? HlsPlan { get; }

    public string PlayToken { get; }

    public DateTimeOffset PlayTokenExpiresAt { get; }

    public string Directory { get; private set; }

    public SemaphoreSlim TranscodeLock { get; } = new(1);

    public int StreamGeneration { get; private set; }

    public int LastRequestedSegment => Volatile.Read(ref _lastRequestedSegment);

    public bool IsThrottled
    {
        get
        {
            lock (_gate)
            {
                return _isThrottled;
            }
        }
    }

    public bool ForceSoftwareEncoding
    {
        get => Volatile.Read(ref _forceSoftwareEncoding);
        set => Volatile.Write(ref _forceSoftwareEncoding, value);
    }

    public CancellationToken Stopped
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? new CancellationToken(canceled: true) : _stopped.Token;
            }
        }
    }

    public Task? LogDrain { get; set; }

    public string? VideoEncoder { get; set; }

    public DateTime LastSeen => new(Interlocked.Read(ref _lastSeenTicks), DateTimeKind.Utc);

    public bool IsDisposed => Volatile.Read(ref _disposed);

    public void NoteSegmentRequested(int segmentIndex)
    {
        if (segmentIndex >= 0)
        {
            Volatile.Write(ref _lastRequestedSegment, segmentIndex);
        }
    }

    public (bool Running, bool Exited, int? ExitCode, int RunId, int? StartSegment) GetTranscodeState()
    {
        lock (_gate)
        {
            if (_process is null)
            {
                return (false, false, null, _transcodeRunId, _activeTranscodeStartSegment);
            }

            try
            {
                if (_process.HasExited)
                {
                    _isThrottled = false;
                    return (false, true, _process.ExitCode, _transcodeRunId, _activeTranscodeStartSegment);
                }

                return (true, false, null, _transcodeRunId, _activeTranscodeStartSegment);
            }
            catch (InvalidOperationException)
            {
                _isThrottled = false;
                return (false, true, null, _transcodeRunId, _activeTranscodeStartSegment);
            }
        }
    }

    public int? FindContiguousCompletedFrontier()
    {
        var state = GetTranscodeState();
        if (!state.Running || state.StartSegment is null || HlsPlan is null)
        {
            return null;
        }

        var start = state.StartSegment.Value;
        var directory = Directory;
        var frontier = start;
        for (var i = start; i < HlsPlan.Segments.Count; i++)
        {
            if (!File.Exists(Path.Combine(directory, $"segment{i.ToString(CultureInfo.InvariantCulture)}.ts")))
            {
                break;
            }

            frontier = i;
        }

        return frontier;
    }

    public bool PauseTranscode()
    {
        lock (_gate)
        {
            if (_disposed || _process is null || _isThrottled)
            {
                return false;
            }

            try
            {
                if (_process.HasExited)
                {
                    return false;
                }

                if (LinuxProcessControl.TryStop(_process.Id))
                {
                    _isThrottled = true;
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
            }

            return false;
        }
    }

    public bool ResumeTranscode()
    {
        lock (_gate)
        {
            return ResumeTranscodeLocked();
        }
    }

    public void RestartGenerationAt(double seconds)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopProcessLocked();
            Request = Request with { StartSeconds = seconds };
            Plan.StartPositionTicks = TimeSpan.FromSeconds(seconds).Ticks;
            if (State is not null)
            {
                State.BaseRequest.StartTimeTicks = Plan.StartPositionTicks;
            }

            StreamGeneration++;
            _transcodeRunId++;
            _activeTranscodeStartSegment = null;
            _isThrottled = false;
            Directory = Path.Combine(_cachePath, "sessions", Id, StreamGeneration.ToString(CultureInfo.InvariantCulture));
        }
    }

    public int StartProcess(Process process, int startSegmentIndex)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopProcessLocked();
            DeleteTempFilesLocked();
            _process = process;
            _activeTranscodeStartSegment = startSegmentIndex;
            _isThrottled = false;
            _transcodeRunId++;
            process.Start();
            return _transcodeRunId;
        }
    }

    public void StopActiveTranscode()
    {
        lock (_gate)
        {
            StopProcessLocked();
            DeleteTempFilesLocked();
            _activeTranscodeStartSegment = null;
        }
    }

    private bool ResumeTranscodeLocked()
    {
        if (_process is null || !_isThrottled)
        {
            return false;
        }

        try
        {
            if (!_process.HasExited)
            {
                LinuxProcessControl.TryContinue(_process.Id);
            }
        }
        catch (InvalidOperationException)
        {
        }

        _isThrottled = false;
        return true;
    }

    private void StopProcessLocked()
    {
        if (_process is null)
        {
            return;
        }

        ResumeTranscodeLocked();
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            _process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
        }

        _process.Dispose();
        _process = null;
        _isThrottled = false;
    }

    private void DeleteTempFilesLocked()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return;
            }

            foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.tmp"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
    }

    public void Touch() => Interlocked.Exchange(ref _lastSeenTicks, DateTime.UtcNow.Ticks);

    public FileStream OpenOriginal()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new PlaybackException(410, "session_ended");
            }

            return new FileStream(Media.InputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
    }

    public object Response() => new
    {
        sessionId = Id,
        name = Source.Name,
        durationSeconds = (Source.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond,
        startSeconds = Request.StartSeconds,
        mode = PlaybackPlanner.Describe(Plan, State),
        videoEncoder = VideoEncoder,
        hardwareFallback = ForceSoftwareEncoding,
        throttled = IsThrottled,
        reasons = (State?.TranscodeReasons ?? Plan.TranscodeReasons).ToString(),
        url = State is null ? $"/api/playback/sessions/{Id}/original" : $"/api/playback/sessions/{Id}/hls/{StreamGeneration}/index.m3u8",
        masterUrl = State is null ? null : $"/api/playback/sessions/{Id}/hls/{StreamGeneration}/master.m3u8",
        playToken = PlayToken,
        playTokenExpiresAt = PlayTokenExpiresAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        signedUrl = State is null ? $"/play/{PlayToken}/original" : $"/play/{PlayToken}/index.m3u8",
        signedMasterUrl = State is null ? null : $"/play/{PlayToken}/master.m3u8",
        signedSubtitles = Source.MediaStreams
            .Where(s => s.Type == MediaStreamType.Subtitle && s.IsTextSubtitleStream && !s.IsExternal)
            .Select(s => new
            {
                index = s.Index,
                language = s.Language,
                displayTitle = s.DisplayTitle,
                url = $"/play/{PlayToken}/subtitles/{s.Index}.vtt",
                playlistUrl = $"/play/{PlayToken}/subtitles/{s.Index}.m3u8"
            }),
        tracks = Source.MediaStreams.Select(s => new { s.Index, s.Type, s.Codec, s.Language, s.DisplayTitle, s.Channels, s.IsDefault, s.IsTextSubtitleStream }),
        subtitleIndex = Plan.SubtitleStreamIndex,
        audioIndex = Plan.AudioStreamIndex
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopped.Cancel();
            StopProcessLocked();

            Media.Dispose();
            _stopped.Dispose();
            try
            {
                var root = Path.Combine(_cachePath, "sessions", Id);
                if (System.IO.Directory.Exists(root))
                {
                    System.IO.Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
                // Open responses may delay deletion; startup cleanup is scoped to our session cache.
            }
        }
    }
}
