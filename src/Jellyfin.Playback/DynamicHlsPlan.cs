using System.Diagnostics;
using System.Globalization;
using System.Text;
using Jellyfin.MediaEncoding.Keyframes;
using Jellyfin.MediaEncoding.Keyframes.Matroska;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Playback;

public sealed record HlsSegment(int Index, long StartTicks, double DurationSeconds);

/// <summary>Computes full-duration VOD HLS segment schedules and renders RFC 8216 playlists.</summary>
public sealed class DynamicHlsPlan
{
    private const double MinTrailingSegmentSeconds = 0.1;

    private DynamicHlsPlan(IReadOnlyList<HlsSegment> segments, int segmentLengthSeconds, double totalDurationSeconds)
    {
        Segments = segments;
        SegmentLengthSeconds = segmentLengthSeconds;
        TotalDurationSeconds = totalDurationSeconds;
        TargetDurationSeconds = Math.Max(1, (int)Math.Ceiling(segments.Count > 0 ? segments.Max(s => s.DurationSeconds) : segmentLengthSeconds));
    }

    public IReadOnlyList<HlsSegment> Segments { get; }

    public int SegmentLengthSeconds { get; }

    public int TargetDurationSeconds { get; }

    public double TotalDurationSeconds { get; }

    public static DynamicHlsPlan Create(MediaSourceInfo source, EncodingJobInfo state, int desiredSegmentLengthSeconds, KeyframeData? keyframes = null)
    {
        var segmentLengthSeconds = Math.Clamp(desiredSegmentLengthSeconds, 1, 10);
        var totalRuntimeTicks = Math.Max(source.RunTimeTicks ?? 0, TimeSpan.FromSeconds(1).Ticks);
        var isRemuxingVideo = state.VideoStream is not null && EncodingHelper.IsCopyCodec(state.OutputVideoCodec);
        var segmentLengthMs = segmentLengthSeconds * 1000;

        // Match upstream DynamicHlsController: slightly extend segment duration for fractional framerates (e.g. 23.976fps) when transcoding video.
        var fps = (state.BaseRequest is not null ? state.TargetFramerate : null) ?? state.VideoStream?.RealFrameRate ?? 0.0f;
        if (state.VideoStream is not null && !isRemuxingVideo && fps > 0 && Math.Abs(fps - Math.Floor(fps + 0.001f)) > 0.001)
        {
            var nearestIntFramerate = Math.Ceiling(fps);
            segmentLengthMs = (int)Math.Ceiling(segmentLengthMs * (nearestIntFramerate / fps));
        }

        IReadOnlyList<double> durations;
        if (isRemuxingVideo && keyframes is { KeyframeTicks.Count: > 0 })
        {
            durations = ComputeKeyframeSegmentDurations(keyframes, totalRuntimeTicks, segmentLengthMs);
        }
        else
        {
            durations = ComputeEqualSegmentDurations(totalRuntimeTicks, segmentLengthMs);
        }

        var segments = new List<HlsSegment>(durations.Count);
        long cursorTicks = 0;
        for (var i = 0; i < durations.Count; i++)
        {
            var duration = durations[i];
            segments.Add(new HlsSegment(i, cursorTicks, duration));
            cursorTicks += Convert.ToInt64(duration * TimeSpan.TicksPerSecond);
        }

        return new DynamicHlsPlan(segments, segmentLengthSeconds, totalRuntimeTicks / (double)TimeSpan.TicksPerSecond);
    }

    public int FindSegmentIndex(double seconds)
    {
        if (Segments.Count <= 1 || !double.IsFinite(seconds) || seconds <= 0)
        {
            return 0;
        }

        var targetTicks = TimeSpan.FromSeconds(seconds).Ticks;
        var low = 0;
        var high = Segments.Count - 1;
        while (low < high)
        {
            var mid = low + ((high - low + 1) / 2);
            if (Segments[mid].StartTicks <= targetTicks)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return low;
    }

    public string RenderMediaPlaylist(string segmentPrefix = "")
    {
        var sb = new StringBuilder(Segments.Count * 40 + 160);
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");
        sb.Append("#EXT-X-TARGETDURATION:").Append(TargetDurationSeconds.ToString(CultureInfo.InvariantCulture)).AppendLine();
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");
        foreach (var segment in Segments)
        {
            sb.Append("#EXTINF:").Append(segment.DurationSeconds.ToString("0.000000", CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append(segmentPrefix).Append("segment").Append(segment.Index.ToString(CultureInfo.InvariantCulture)).AppendLine(".ts");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        return sb.ToString();
    }

    public string RenderMasterPlaylist(MediaSourceInfo source, EncodingJobInfo state, int? selectedSubtitleIndex, string mediaPlaylistUri = "index.m3u8", string subtitlePlaylistPrefix = "subtitles/")
    {
        var sb = new StringBuilder(512);
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");

        var textSubtitles = source.MediaStreams
            .Where(s => s.Type == MediaStreamType.Subtitle && s.IsTextSubtitleStream && !s.IsExternal)
            .ToArray();

        string? subtitleGroup = null;
        if (textSubtitles.Length > 0)
        {
            subtitleGroup = "subs";
            foreach (var sub in textSubtitles)
            {
                var label = !string.IsNullOrWhiteSpace(sub.DisplayTitle) ? sub.DisplayTitle : (!string.IsNullOrWhiteSpace(sub.Title) ? sub.Title : $"Subtitle {sub.Index}");
                var name = EscapeAttribute(label);
                var language = EscapeAttribute(string.IsNullOrWhiteSpace(sub.Language) ? "und" : sub.Language);
                var isDefault = selectedSubtitleIndex.HasValue && selectedSubtitleIndex.Value == sub.Index;
                var isForced = sub.IsForced;
                sb.Append("#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",NAME=\"")
                    .Append(name)
                    .Append("\",LANGUAGE=\"")
                    .Append(language)
                    .Append("\",DEFAULT=")
                    .Append(isDefault ? "YES" : "NO")
                    .Append(",FORCED=")
                    .Append(isForced ? "YES" : "NO")
                    .Append(",AUTOSELECT=YES,URI=\"")
                    .Append(subtitlePlaylistPrefix)
                    .Append(sub.Index.ToString(CultureInfo.InvariantCulture))
                    .AppendLine(".m3u8\"");
            }
        }

        var bandwidth = Math.Max(128_000, (state.OutputVideoBitrate ?? state.VideoStream?.BitRate ?? 4_000_000) + (state.OutputAudioBitrate ?? state.AudioStream?.BitRate ?? 192_000));
        sb.Append("#EXT-X-STREAM-INF:BANDWIDTH=").Append(bandwidth.ToString(CultureInfo.InvariantCulture));
        sb.Append(",AVERAGE-BANDWIDTH=").Append(bandwidth.ToString(CultureInfo.InvariantCulture));

        var codecs = BuildCodecsAttribute(state);
        if (!string.IsNullOrEmpty(codecs))
        {
            sb.Append(",CODECS=\"").Append(codecs).Append('"');
        }

        var width = (state.BaseRequest is not null ? state.OutputWidth : null) ?? state.VideoStream?.Width;
        var height = (state.BaseRequest is not null ? state.OutputHeight : null) ?? state.VideoStream?.Height;
        if (width is > 0 && height is > 0)
        {
            sb.Append(",RESOLUTION=")
                .Append(width.Value.ToString(CultureInfo.InvariantCulture))
                .Append('x')
                .Append(height.Value.ToString(CultureInfo.InvariantCulture));
        }

        var framerate = (state.BaseRequest is not null ? state.TargetFramerate : null) ?? state.VideoStream?.RealFrameRate;
        if (framerate is > 0)
        {
            sb.Append(",FRAME-RATE=").Append(Math.Round(framerate.Value, 3).ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrEmpty(subtitleGroup))
        {
            sb.Append(",SUBTITLES=\"").Append(subtitleGroup).Append('"');
        }

        sb.AppendLine();
        sb.AppendLine(mediaPlaylistUri);
        return sb.ToString();
    }

    public string RenderSubtitlePlaylist(string vttUri)
    {
        var duration = Math.Max(1.0, TotalDurationSeconds);
        var targetDuration = Math.Max(1, (int)Math.Ceiling(duration));
        var sb = new StringBuilder(160);
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");
        sb.Append("#EXT-X-TARGETDURATION:").Append(targetDuration.ToString(CultureInfo.InvariantCulture)).AppendLine();
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");
        sb.Append("#EXTINF:").Append(duration.ToString("0.000000", CultureInfo.InvariantCulture)).AppendLine(",");
        sb.AppendLine(vttUri);
        sb.AppendLine("#EXT-X-ENDLIST");
        return sb.ToString();
    }

    public static async Task<KeyframeData?> TryExtractKeyframesAsync(
        string ffprobePath,
        string inputPath,
        string? container,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var normalizedContainer = container ?? string.Empty;
        var isMatroska = normalizedContainer.Contains("matroska", StringComparison.OrdinalIgnoreCase)
            || normalizedContainer.Contains("mkv", StringComparison.OrdinalIgnoreCase)
            || normalizedContainer.Contains("webm", StringComparison.OrdinalIgnoreCase);

        if (isMatroska)
        {
            try
            {
                var mkv = await Task.Run(() => MatroskaKeyframeExtractor.GetKeyframeData(inputPath), cancellationToken).ConfigureAwait(false);
                if (mkv.KeyframeTicks.Count > 0)
                {
                    return mkv;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall through to ffprobe extraction when MKV cues are absent or unreadable.
            }
        }

        if (string.IsNullOrWhiteSpace(ffprobePath))
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30)));
        var startInfo = new ProcessStartInfo(ffprobePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-v", "error", "-skip_frame", "nokey", "-show_entries", "format=duration", "-show_entries", "stream=duration", "-show_entries", "packet=pts_time,flags", "-select_streams", "v:0", "-of", "csv", inputPath })
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var killRegistration = timeout.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                }
            });

            var errorDrain = DrainAsync(process.StandardError, timeout.Token);
            var keyframes = new List<long>();
            double streamDuration = 0;
            double formatDuration = 0;
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false)) is not null)
            {
                var span = line.AsSpan();
                if (span.IsEmpty)
                {
                    continue;
                }

                var firstComma = span.IndexOf(',');
                if (firstComma <= 0)
                {
                    continue;
                }

                var lineType = span[..firstComma];
                var rest = span[(firstComma + 1)..];
                if (lineType.Equals("packet", StringComparison.OrdinalIgnoreCase))
                {
                    var secondComma = rest.IndexOf(',');
                    if (secondComma <= 0)
                    {
                        continue;
                    }

                    var ptsTime = rest[..secondComma];
                    var flags = rest[(secondComma + 1)..];
                    if (flags.StartsWith("K", StringComparison.Ordinal)
                        && double.TryParse(ptsTime, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                        && seconds >= 0)
                    {
                        var ticks = Convert.ToInt64(seconds * TimeSpan.TicksPerSecond);
                        if (keyframes.Count == 0 || ticks > keyframes[^1])
                        {
                            keyframes.Add(ticks);
                        }
                    }
                }
                else if (lineType.Equals("stream", StringComparison.OrdinalIgnoreCase))
                {
                    if (double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    {
                        streamDuration = parsed;
                    }
                }
                else if (lineType.Equals("format", StringComparison.OrdinalIgnoreCase))
                {
                    if (double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    {
                        formatDuration = parsed;
                    }
                }
            }

            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await errorDrain.ConfigureAwait(false);
            if (process.ExitCode != 0 || keyframes.Count == 0)
            {
                return null;
            }

            var duration = streamDuration > 0 ? streamDuration : formatDuration;
            return new KeyframeData(TimeSpan.FromSeconds(duration).Ticks, keyframes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                }

                process.Dispose();
            }
        }
    }

    internal static IReadOnlyList<double> ComputeKeyframeSegmentDurations(KeyframeData keyframeData, long fallbackTotalTicks, int desiredSegmentLengthMs)
    {
        var totalDuration = keyframeData.TotalDuration > 0 ? keyframeData.TotalDuration : fallbackTotalTicks;
        if (keyframeData.KeyframeTicks.Count > 0 && totalDuration < keyframeData.KeyframeTicks[^1])
        {
            totalDuration = keyframeData.KeyframeTicks[^1];
        }

        long lastKeyframe = 0;
        var result = new List<double>();
        var desiredSegmentLengthTicks = TimeSpan.FromMilliseconds(desiredSegmentLengthMs).Ticks;
        var desiredCutTime = desiredSegmentLengthTicks;

        for (var i = 0; i < keyframeData.KeyframeTicks.Count; i++)
        {
            var keyframe = keyframeData.KeyframeTicks[i];
            if (keyframe >= desiredCutTime)
            {
                var currentLength = keyframe - lastKeyframe;
                if (currentLength > 0)
                {
                    result.Add(TimeSpan.FromTicks(currentLength).TotalSeconds);
                    lastKeyframe = keyframe;
                }

                while (desiredCutTime <= lastKeyframe)
                {
                    desiredCutTime += desiredSegmentLengthTicks;
                }
            }
        }

        var remaining = totalDuration - lastKeyframe;
        if (remaining > 0)
        {
            var remainingSeconds = TimeSpan.FromTicks(remaining).TotalSeconds;
            if (result.Count > 0 && remainingSeconds < MinTrailingSegmentSeconds)
            {
                result[^1] += remainingSeconds;
            }
            else
            {
                result.Add(remainingSeconds);
            }
        }

        return result.Count > 0 ? result : ComputeEqualSegmentDurations(fallbackTotalTicks, desiredSegmentLengthMs);
    }

    internal static IReadOnlyList<double> ComputeEqualSegmentDurations(long totalRuntimeTicks, int desiredSegmentLengthMs)
    {
        var segmentLengthTicks = TimeSpan.FromMilliseconds(desiredSegmentLengthMs).Ticks;
        var wholeSegments = totalRuntimeTicks / segmentLengthTicks;
        var remainingTicks = totalRuntimeTicks % segmentLengthTicks;

        var result = new List<double>((int)Math.Min(wholeSegments + 1, int.MaxValue));
        var segmentSeconds = TimeSpan.FromTicks(segmentLengthTicks).TotalSeconds;
        for (long i = 0; i < wholeSegments; i++)
        {
            result.Add(segmentSeconds);
        }

        if (remainingTicks > 0)
        {
            var remainingSeconds = TimeSpan.FromTicks(remainingTicks).TotalSeconds;
            if (result.Count > 0 && remainingSeconds < MinTrailingSegmentSeconds)
            {
                result[^1] += remainingSeconds;
            }
            else
            {
                result.Add(remainingSeconds);
            }
        }

        if (result.Count == 0)
        {
            result.Add(Math.Max(1.0, totalRuntimeTicks / (double)TimeSpan.TicksPerSecond));
        }

        return result;
    }

    private static string BuildCodecsAttribute(EncodingJobInfo state)
    {
        var codecs = new List<string>(2);
        var videoCodec = state.ActualOutputVideoCodec;
        if (state.VideoStream is not null && !string.IsNullOrEmpty(videoCodec))
        {
            if (videoCodec.Equals("h264", StringComparison.OrdinalIgnoreCase))
            {
                codecs.Add("avc1.640028");
            }
            else if (videoCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase) || videoCodec.Equals("h265", StringComparison.OrdinalIgnoreCase))
            {
                codecs.Add("hvc1.1.6.L120.90");
            }
        }

        var audioCodec = state.ActualOutputAudioCodec;
        if (state.AudioStream is not null && !string.IsNullOrEmpty(audioCodec))
        {
            if (audioCodec.Equals("aac", StringComparison.OrdinalIgnoreCase))
            {
                codecs.Add("mp4a.40.2");
            }
            else if (audioCodec.Equals("mp3", StringComparison.OrdinalIgnoreCase))
            {
                codecs.Add("mp4a.40.34");
            }
            else if (audioCodec.Equals("ac3", StringComparison.OrdinalIgnoreCase))
            {
                codecs.Add("ac-3");
            }
            else if (audioCodec.Equals("eac3", StringComparison.OrdinalIgnoreCase))
            {
                codecs.Add("ec-3");
            }
        }

        return string.Join(',', codecs);
    }

    private static string EscapeAttribute(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "'", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static async Task DrainAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[1024];
        try
        {
            while (await reader.ReadAsync(buffer, token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }
}
