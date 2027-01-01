using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Playback.Tests;

public class DynamicHlsPlanTests
{
    [Fact]
    public void EqualLengthVideoTranscodeGeneratesCompleteVodPlaylist()
    {
        var source = new MediaSourceInfo
        {
            RunTimeTicks = TimeSpan.FromSeconds(10.5).Ticks,
            MediaStreams =
            [
                new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080, RealFrameRate = 24f },
                new MediaStream { Index = 1, Type = MediaStreamType.Audio, Codec = "aac", Channels = 2 },
                new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Codec = "subrip", Language = "chi", Title = "中文 SRT" }
            ]
        };
        var state = new EncodingJobInfo(TranscodingJobType.Hls)
        {
            BaseRequest = new BaseEncodingJobOptions(),
            VideoStream = source.MediaStreams[0],
            AudioStream = source.MediaStreams[1],
            OutputVideoCodec = "h264",
            OutputAudioCodec = "aac",
            OutputVideoBitrate = 4_000_000,
            OutputAudioBitrate = 192_000
        };

        var plan = DynamicHlsPlan.Create(source, state, desiredSegmentLengthSeconds: 3);
        Assert.Equal(4, plan.Segments.Count);
        Assert.Equal(0, plan.Segments[0].StartTicks);
        Assert.Equal(3.0, plan.Segments[0].DurationSeconds, precision: 3);
        Assert.Equal(9.0, plan.Segments[3].StartTicks / (double)TimeSpan.TicksPerSecond, precision: 3);
        Assert.Equal(1.5, plan.Segments[3].DurationSeconds, precision: 3);
        Assert.Equal(0, plan.FindSegmentIndex(0));
        Assert.Equal(1, plan.FindSegmentIndex(3.5));
        Assert.Equal(3, plan.FindSegmentIndex(10.0));

        var playlist = plan.RenderMediaPlaylist();
        Assert.Contains("#EXT-X-PLAYLIST-TYPE:VOD", playlist, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-ENDLIST", playlist, StringComparison.Ordinal);
        Assert.Contains("segment0.ts", playlist, StringComparison.Ordinal);
        Assert.Contains("segment3.ts", playlist, StringComparison.Ordinal);

        var master = plan.RenderMasterPlaylist(source, state, selectedSubtitleIndex: 2);
        Assert.Contains("#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",NAME=\"中文 SRT", master, StringComparison.Ordinal);
        Assert.Contains("LANGUAGE=\"chi\",DEFAULT=YES", master, StringComparison.Ordinal);
        Assert.Contains("URI=\"subtitles/2.m3u8\"", master, StringComparison.Ordinal);
        Assert.Contains("RESOLUTION=1920x1080", master, StringComparison.Ordinal);
        Assert.Contains("SUBTITLES=\"subs\"", master, StringComparison.Ordinal);
    }

    [Fact]
    public void RemuxUsesExtractedKeyframeBoundaries()
    {
        var source = new MediaSourceInfo
        {
            RunTimeTicks = TimeSpan.FromSeconds(22).Ticks,
            MediaStreams =
            [
                new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "h264", RealFrameRate = 24f }
            ]
        };
        var state = new EncodingJobInfo(TranscodingJobType.Hls)
        {
            BaseRequest = new BaseEncodingJobOptions(),
            VideoStream = source.MediaStreams[0],
            OutputVideoCodec = "copy",
            OutputAudioCodec = "aac"
        };
        var keyframes = new KeyframeData(
            TimeSpan.FromSeconds(22).Ticks,
            [
                0,
                TimeSpan.FromSeconds(5).Ticks,
                TimeSpan.FromSeconds(10).Ticks,
                TimeSpan.FromSeconds(15).Ticks,
                TimeSpan.FromSeconds(20).Ticks
            ]);

        var plan = DynamicHlsPlan.Create(source, state, desiredSegmentLengthSeconds: 3, keyframes);
        Assert.Equal(5, plan.Segments.Count);
        Assert.Equal(5.0, plan.Segments[0].DurationSeconds, precision: 3);
        Assert.Equal(5.0, plan.Segments[1].StartTicks / (double)TimeSpan.TicksPerSecond, precision: 3);
        Assert.Equal(2.0, plan.Segments[4].DurationSeconds, precision: 3);
        Assert.Equal(5, plan.TargetDurationSeconds);
    }

    [Fact]
    public void TinyTrailingSliverIsFoldedIntoPreviousSegment()
    {
        var durations = DynamicHlsPlan.ComputeEqualSegmentDurations(TimeSpan.FromSeconds(9.04).Ticks, 3000);
        Assert.Equal(3, durations.Count);
        Assert.Equal(3.04, durations[2], precision: 3);
    }

    [Fact]
    public void FractionalFramerateTranscodeAdjustsSegmentDuration()
    {
        var source = new MediaSourceInfo
        {
            RunTimeTicks = TimeSpan.FromSeconds(30).Ticks,
            MediaStreams =
            [
                new MediaStream { Index = 0, Type = MediaStreamType.Video, Codec = "hevc", RealFrameRate = 23.976f }
            ]
        };
        var state = new EncodingJobInfo(TranscodingJobType.Hls)
        {
            BaseRequest = new BaseEncodingJobOptions(),
            VideoStream = source.MediaStreams[0],
            OutputVideoCodec = "h264",
            OutputAudioCodec = "aac"
        };

        var plan = DynamicHlsPlan.Create(source, state, desiredSegmentLengthSeconds: 3);
        Assert.True(plan.Segments[0].DurationSeconds > 3.0);
        Assert.True(plan.Segments[0].DurationSeconds < 3.01);
    }
}
