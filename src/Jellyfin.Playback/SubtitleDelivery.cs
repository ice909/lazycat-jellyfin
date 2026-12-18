using System.Diagnostics;
using System.Text;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Playback;

/// <summary>On-demand internal text track conversion; graphical and external inputs are explicit follow-ups.</summary>
public sealed class SubtitleDelivery(EncoderServices services) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(2);

    public void Dispose() => _slots.Dispose();

    public async Task<string> GetWebVtt(PlaybackSession session, int index, CancellationToken cancellationToken)
    {
        var track = session.Source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == index);
        if (track is null || !track.IsTextSubtitleStream || track.IsExternal)
        {
            throw new PlaybackException(422, "subtitle_format_not_supported");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stopped);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        await _slots.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            using var input = session.OpenOriginal();
            var start = new ProcessStartInfo(services.Encoder.EncoderPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            var descriptor = $"/proc/{Environment.ProcessId}/fd/{input.SafeFileHandle.DangerousGetHandle()}";
            var startSeconds = session.State is null ? 0 : session.Request.StartSeconds;
            foreach (var argument in new[] { "-nostdin", "-v", "error", "-ss", Math.Max(0, startSeconds - 30).ToString(System.Globalization.CultureInfo.InvariantCulture), "-copyts", "-i", descriptor, "-map", $"0:{index}", "-f", "webvtt", "pipe:1" })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new PlaybackException(503, "subtitle_process_failed");
            using var cancellation = timeout.Token.Register(() =>
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            });
            var errorDrain = Drain(process.StandardError, timeout.Token);
            var result = new StringBuilder();
            var buffer = new char[4096];
            try
            {
                int read;
                while ((read = await process.StandardOutput.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (result.Length + read > 4 * 1024 * 1024)
                    {
                        process.Kill(entireProcessTree: true);
                        throw new PlaybackException(422, "subtitle_too_large");
                    }

                    result.Append(buffer, 0, read);
                }

                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await errorDrain.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    throw new PlaybackException(422, "subtitle_conversion_failed");
                }

                // HLS sessions start at zero after a seek; shift cues to that session's timeline.
                return ShiftWebVtt(result.ToString(), startSeconds);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _slots.Release();
        }
    }

    private static async Task Drain(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer, token).ConfigureAwait(false) > 0)
        {
        }
    }

    internal static string ShiftWebVtt(string text, double seconds)
    {
        if (seconds == 0)
        {
            return text;
        }

        var output = new StringBuilder("WEBVTT\n\n");
        foreach (var block in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n');
            var timing = Array.FindIndex(lines, line => line.Contains(" --> ", StringComparison.Ordinal));
            if (timing < 0)
            {
                continue;
            }

            var endpoints = lines[timing].Split(" --> ", StringSplitOptions.None);
            static bool Parse(string value, out TimeSpan time)
            {
                // WebVTT permits mm:ss.mmm as well as hh:mm:ss.mmm.
                if (value.Count(c => c == ':') == 1)
                {
                    value = "00:" + value;
                }

                return TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out time);
            }

            if (!Parse(endpoints[0], out var start) || !Parse(endpoints[1], out var end))
            {
                continue;
            }

            if (end.TotalSeconds <= seconds)
            {
                continue;
            }

            static string Format(double value)
            {
                var span = TimeSpan.FromSeconds(Math.Max(0, value));
                return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}.{span.Milliseconds:000}";
            }

            lines[timing] = Format(start.TotalSeconds - seconds) + " --> " + Format(end.TotalSeconds - seconds);
            output.AppendJoin('\n', lines).Append("\n\n");
        }

        return output.ToString();
    }
}
