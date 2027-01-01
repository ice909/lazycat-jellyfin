using Jellyfin.Data.Enums;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;

namespace Jellyfin.Playback;

public sealed class PlaybackPlanner(EncoderServices services, ILogger<PlaybackPlanner> logger)
{
    public StreamInfo Plan(MediaSourceInfo source, CreatePlaybackRequest request)
    {
        if (!double.IsFinite(request.StartSeconds) || request.StartSeconds < 0 || request.StartSeconds > TimeSpan.MaxValue.TotalSeconds / 2
            || request.MaxBitrate is <= 0 || request.MaxWidth is <= 0 || request.MaxHeight is <= 0)
        {
            throw new PlaybackException(400, "invalid_playback_options");
        }

        foreach (var index in new[] { (request.AudioStreamIndex, MediaStreamType.Audio), (request.SubtitleStreamIndex, MediaStreamType.Subtitle) })
        {
            if (index.Item1 is >= 0 && !source.MediaStreams.Any(s => s.Index == index.Item1 && s.Type == index.Item2))
            {
                throw new PlaybackException(400, "invalid_track");
            }
        }

        var profile = request.DeviceProfile ?? CreateDefaultNativeHlsProfile(request);
        var options = new MediaOptions
        {
            Profile = profile,
            MediaSources = [source],
            MediaSourceId = source.Id,
            ItemId = Guid.Parse(source.Id),
            AudioStreamIndex = request.AudioStreamIndex,
            SubtitleStreamIndex = request.SubtitleStreamIndex ?? -1,
            MaxBitrate = Math.Min(request.MaxBitrate ?? 120_000_000, 120_000_000),
            EnableDirectPlay = !request.DisableDirectPlay,
            EnableDirectStream = false, // Same restriction as Jellyfin MediaInfoHelper.
            AllowVideoStreamCopy = !request.DisableVideoCopy,
            AllowAudioStreamCopy = true
        };
        var builder = new StreamBuilder(services.Encoder, logger);
        var plan = source.VideoStream is null ? builder.GetOptimalAudioStream(options) : builder.GetOptimalVideoStream(options);
        if (plan is null)
        {
            throw new PlaybackException(422, "no_compatible_stream");
        }

        plan.StartPositionTicks = TimeSpan.FromSeconds(request.StartSeconds).Ticks;
        return plan;
    }

    public static DeviceProfile CreateDefaultNativeHlsProfile(CreatePlaybackRequest request)
    {
        var maxBitrate = Math.Min(request.MaxBitrate ?? 120_000_000, 120_000_000);
        var codecConditions = new List<ProfileCondition>();
        if (request.MaxWidth is > 0)
        {
            codecConditions.Add(new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.Width, request.MaxWidth.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), false));
        }

        if (request.MaxHeight is > 0)
        {
            codecConditions.Add(new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.Height, request.MaxHeight.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), false));
        }

        return new DeviceProfile
        {
            Name = "Native HLS Player",
            MaxStreamingBitrate = maxBitrate,
            MaxStaticBitrate = maxBitrate,
            DirectPlayProfiles =
            [
                new DirectPlayProfile { Type = DlnaProfileType.Video, Container = "mp4,mkv,webm,mov,ts", VideoCodec = "h264,hevc,av1,vp9", AudioCodec = "aac,ac3,eac3,opus,flac,mp3,dts" },
                new DirectPlayProfile { Type = DlnaProfileType.Audio, Container = "mp3,aac,flac,ogg,opus,m4a,wav" }
            ],
            TranscodingProfiles =
            [
                new TranscodingProfile { Type = DlnaProfileType.Video, Context = EncodingContext.Streaming, Protocol = MediaStreamProtocol.hls, Container = "ts", VideoCodec = "h264", AudioCodec = "aac", MaxAudioChannels = "6" },
                new TranscodingProfile { Type = DlnaProfileType.Audio, Context = EncodingContext.Streaming, Protocol = MediaStreamProtocol.hls, Container = "ts", AudioCodec = "aac", MaxAudioChannels = "2" }
            ],
            CodecProfiles = codecConditions.Count > 0
                ? [new CodecProfile { Type = CodecType.Video, Conditions = codecConditions.ToArray() }]
                : [],
            SubtitleProfiles =
            [
                new SubtitleProfile { Format = "vtt", Method = SubtitleDeliveryMethod.External }
            ]
        };
    }

    public EncodingJobInfo BuildEncodingState(MediaSourceInfo source, StreamInfo plan, CreatePlaybackRequest request)
    {
        var audio = plan.AudioCodecs.Count > 0 ? plan.AudioCodecs[0] : "aac";
        var video = plan.VideoCodecs.Count > 0 ? plan.VideoCodecs[0] : "h264";
        var job = new BaseEncodingJobOptions
        {
            Id = Guid.Parse(source.Id),
            MediaSourceId = source.Id,
            Container = "ts",
            AudioCodec = audio,
            VideoCodec = video,
            AudioStreamIndex = plan.AudioStreamIndex,
            SubtitleStreamIndex = -1,
            VideoBitRate = plan.VideoBitrate ?? 8_000_000,
            AudioBitRate = plan.AudioBitrate ?? 192_000,
            MaxAudioChannels = plan.TargetAudioChannels ?? 2,
            MaxWidth = request.MaxWidth ?? plan.MaxWidth,
            MaxHeight = request.MaxHeight ?? plan.MaxHeight,
            Profile = plan.TargetVideoProfile,
            Level = plan.TargetVideoLevel?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            MaxFramerate = plan.TargetFramerate,
            VideoRangeType = plan.TargetVideoRangeType.ToString(),
            StartTimeTicks = plan.StartPositionTicks,
            RequireAvc = plan.RequireAvc,
            RequireNonAnamorphic = plan.RequireNonAnamorphic,
            AllowVideoStreamCopy = !request.DisableVideoCopy,
            AllowAudioStreamCopy = true,
            TranscodeReasons = plan.TranscodeReasons.ToString(),
            StreamOptions = new Dictionary<string, string>(plan.StreamOptions, StringComparer.OrdinalIgnoreCase)
        };
        var state = new EncodingJobInfo(TranscodingJobType.Hls)
        {
            BaseRequest = job,
            IsVideoRequest = source.VideoStream is not null,
            IsInputVideo = source.VideoStream is not null,
            SupportedVideoCodecs = plan.VideoCodecs.Count > 0 ? plan.VideoCodecs.ToArray() : [video],
            SupportedAudioCodecs = plan.AudioCodecs.Count > 0 ? plan.AudioCodecs.ToArray() : [audio],
            OutputContainer = "ts",
            OutputVideoCodec = video,
            OutputAudioCodec = audio
        };
        var helper = services.Helper;
        helper.AttachMediaSourceInfo(state, services.Options, source, "stream.ts");
        state.OutputAudioChannels = helper.GetNumAudioChannelsParam(state, state.AudioStream, audio);
        state.OutputAudioBitrate = helper.GetAudioBitrateParam(job, state.AudioStream, state.OutputAudioChannels);
        state.OutputVideoBitrate = source.VideoStream is null ? null : helper.GetVideoBitrateParamValue(job, state.VideoStream, video);
        helper.TryStreamCopy(state, services.Options);
        return state;
    }

    public static string Describe(StreamInfo plan, EncodingJobInfo? state)
        => plan.PlayMethod == PlayMethod.DirectPlay ? "DirectPlay" : state?.VideoStream is not null && !EncodingHelper.IsCopyCodec(state.OutputVideoCodec) ? "VideoTranscode" : !EncodingHelper.IsCopyCodec(state?.OutputAudioCodec) ? "AudioTranscode" : "Remux";
}
