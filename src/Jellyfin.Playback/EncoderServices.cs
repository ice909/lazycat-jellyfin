using Emby.Server.Implementations;
using Emby.Server.Implementations.Configuration;
using Emby.Server.Implementations.IO;
using Emby.Server.Implementations.Library;
using Emby.Server.Implementations.Localization;
using Emby.Server.Implementations.Serialization;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.MediaEncoding.BdInfo;
using MediaBrowser.MediaEncoding.Configuration;
using MediaBrowser.MediaEncoding.Encoder;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Playback;

/// <summary>Composes real upstream encoder infrastructure without starting a Jellyfin server.</summary>
public sealed class EncoderServices : IDisposable
{
    private readonly MediaEncoder _encoder;

    public EncoderServices(PlaybackOptions options, Microsoft.Extensions.Configuration.IConfiguration configuration, ILoggerFactory logs)
    {
        Directory.CreateDirectory(options.DataPath);
        Directory.CreateDirectory(options.CachePath);
        var paths = new ServerApplicationPaths(options.DataPath, Path.Combine(options.CachePath, "logs"), Path.Combine(options.DataPath, "config"), options.CachePath, Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        Directory.CreateDirectory(paths.ConfigurationDirectoryPath);
        var config = new ServerConfigurationManager(paths, logs, new MyXmlSerializer());
        config.AddParts([new EncodingConfigurationFactory()]);
        Options = (EncodingOptions)config.GetConfiguration("encoding");
        ConfigureCommon(Options, options, options.HardwareAcceleration);
        SoftwareOptions = new EncodingOptions();
        ConfigureCommon(SoftwareOptions, options, "none");

        var files = new ManagedFileSystem(logs.CreateLogger<ManagedFileSystem>(), paths, []);
        var localization = new LocalizationManager(config, logs.CreateLogger<LocalizationManager>());
        localization.LoadAll().GetAwaiter().GetResult();
        _encoder = new MediaEncoder(logs.CreateLogger<MediaEncoder>(), config, files, new BdInfoExaminer(files), localization, configuration, config);
        if (!_encoder.SetFFmpegPath())
        {
            throw new InvalidOperationException("A supported jellyfin-ffmpeg installation is required. Set the ffmpeg configuration key.");
        }

        Helper = new EncodingHelper(paths, _encoder, new UnavailableSubtitleEncoder(), configuration, config, new PathManager(logs.CreateLogger<PathManager>(), config, paths));
    }

    public IMediaEncoder Encoder => _encoder;

    public EncodingHelper Helper { get; }

    public EncodingOptions Options { get; }

    public EncodingOptions SoftwareOptions { get; }

    public EncodingOptions GetEncodingOptions(bool forceSoftware)
        => forceSoftware ? SoftwareOptions : Options;

    public string[] SupportedTonemappingFilters =>
        new[] { "vpp_qsv", "tonemap_vaapi", "tonemap_opencl", "tonemapx", "libplacebo" }
            .Where(_encoder.SupportsFilter)
            .ToArray();

    public void Dispose() => _encoder.Dispose();

    private static void ConfigureCommon(EncodingOptions target, PlaybackOptions options, string hardwareAcceleration)
    {
        target.HardwareAccelerationType = hardwareAcceleration switch
        {
            "qsv" => HardwareAccelerationType.qsv,
            "vaapi" => HardwareAccelerationType.vaapi,
            "none" => HardwareAccelerationType.none,
            _ => throw new InvalidOperationException("Unsupported hardware acceleration mode")
        };
        target.EnableHardwareEncoding = target.HardwareAccelerationType != HardwareAccelerationType.none;
        target.VaapiDevice = options.RenderDevice;
        target.QsvDevice = options.RenderDevice;
        target.HardwareDecodingCodecs = ["h264", "hevc", "mpeg2video", "vc1", "vp8", "vp9", "av1"];
        target.EnableDecodingColorDepth10Hevc = true;
        target.EnableDecodingColorDepth10Vp9 = true;
        target.EnableTonemapping = options.EnableTonemapping;
        target.EnableVppTonemapping = options.EnableTonemapping && target.HardwareAccelerationType == HardwareAccelerationType.qsv;
        target.TonemappingAlgorithm = TonemappingAlgorithm.bt2390;
        target.TonemappingMode = TonemappingMode.auto;
        target.TonemappingRange = TonemappingRange.auto;
        target.TonemappingDesat = 0;
        target.TonemappingPeak = 100;
        target.TonemappingParam = 0;
        target.EncodingThreadCount = 2;
        target.TranscodingTempPath = options.CachePath;
    }
}
