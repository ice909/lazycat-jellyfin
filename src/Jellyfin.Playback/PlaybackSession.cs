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

public sealed class PlaybackSession(string id, string user, CreatePlaybackRequest request, OpenedMedia media, MediaSourceInfo source, StreamInfo plan, EncodingJobInfo? state, string cachePath) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopped = new();
    private Process? _process;
    private long _lastSeenTicks = DateTime.UtcNow.Ticks;
    private bool _disposed;

    public string Id { get; } = id;

    public string User { get; } = user;

    public CreatePlaybackRequest Request { get; private set; } = request;

    public OpenedMedia Media { get; } = media;

    public MediaSourceInfo Source { get; } = source;

    public StreamInfo Plan { get; } = plan;

    public EncodingJobInfo? State { get; } = state;

    public string Directory { get; private set; } = Path.Combine(cachePath, "sessions", id, "0");

    public SemaphoreSlim SeekLock { get; } = new(1);

    public int StreamGeneration { get; private set; }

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

    public void RestartAt(double seconds)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopProcess();
            Request = Request with { StartSeconds = seconds };
            Plan.StartPositionTicks = TimeSpan.FromSeconds(seconds).Ticks;
            if (State is not null)
            {
                State.BaseRequest.StartTimeTicks = Plan.StartPositionTicks;
            }

            StreamGeneration++;
            Directory = Path.Combine(cachePath, "sessions", Id, StreamGeneration.ToString(CultureInfo.InvariantCulture));
        }
    }

    private void StopProcess()
    {
        if (_process is null)
        {
            return;
        }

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
    }

    public void Touch() => Interlocked.Exchange(ref _lastSeenTicks, DateTime.UtcNow.Ticks);

    public void StartProcess(Process process)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _process = process;
            process.Start();
        }
    }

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
        reasons = (State?.TranscodeReasons ?? Plan.TranscodeReasons).ToString(),
        url = State is null ? $"/api/playback/sessions/{Id}/original" : $"/api/playback/sessions/{Id}/hls/{StreamGeneration}/index.m3u8",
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
            StopProcess();

            Media.Dispose();
            _stopped.Dispose();
            try
            {
                var root = Path.Combine(cachePath, "sessions", Id);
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
