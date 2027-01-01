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

        // Dynamic VOD HLS and DirectPlay both expose the full 0..duration timeline.
        var startSeconds = session.State is null || session.HlsPlan is not null ? 0 : session.Request.StartSeconds;
        var sessionRoot = Path.GetDirectoryName(session.Directory);
        var cachePath = startSeconds == 0 && !string.IsNullOrEmpty(sessionRoot)
            ? Path.Combine(sessionRoot, $"subtitle-{index.ToString(System.Globalization.CultureInfo.InvariantCulture)}.vtt")
            : null;
        if (cachePath is not null && File.Exists(cachePath))
        {
            return await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Stopped);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        await _slots.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            if (cachePath is not null && File.Exists(cachePath))
            {
                return await File.ReadAllTextAsync(cachePath, cancellationToken).ConfigureAwait(false);
            }

            using var input = session.OpenOriginal();
            var start = new ProcessStartInfo(services.Encoder.EncoderPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            var descriptor = $"/proc/{Environment.ProcessId}/fd/{input.SafeFileHandle.DangerousGetHandle()}";
            var arguments = new List<string> { "-nostdin", "-v", "error" };
            if (startSeconds > 0)
            {
                arguments.Add("-ss");
                arguments.Add(Math.Max(0, startSeconds - 30).ToString(System.Globalization.CultureInfo.InvariantCulture));
                arguments.Add("-copyts");
            }

            arguments.AddRange(["-i", descriptor, "-map", $"0:{index}", "-f", "webvtt", "pipe:1"]);
            foreach (var argument in arguments)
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

                // Shift cues only when a non-zero session timeline offset is used.
                var vtt = ShiftWebVtt(result.ToString(), startSeconds);
                if (cachePath is not null && !session.IsDisposed)
                {
                    try
                    {
                        Directory.CreateDirectory(sessionRoot!);
                        var temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        await File.WriteAllTextAsync(temp, vtt, cancellationToken).ConfigureAwait(false);
                        File.Move(temp, cachePath, overwrite: true);
                    }
                    catch (IOException)
                    {
                    }
                }

                return vtt;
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
