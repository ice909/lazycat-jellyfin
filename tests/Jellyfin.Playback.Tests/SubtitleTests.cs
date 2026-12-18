using Xunit;

namespace Jellyfin.Playback.Tests;

public class SubtitleTests
{
    [Fact]
    public void SeekingShiftsShortWebVttTimestampsAndDropsElapsedCues()
    {
        const string source = "WEBVTT\n\n00:01.000 --> 00:02.000\nPast\n\n00:03.000 --> 00:05.000\nVisible\n\n";
        var result = SubtitleDelivery.ShiftWebVtt(source, 4);
        Assert.DoesNotContain("Past", result, StringComparison.Ordinal);
        Assert.Contains("00:00:00.000 --> 00:00:01.000", result, StringComparison.Ordinal);
        Assert.Contains("Visible", result, StringComparison.Ordinal);
    }
}
