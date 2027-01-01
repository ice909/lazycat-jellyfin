namespace Jellyfin.Playback;

public sealed class PlaybackOptions
{
    public string DataPath { get; set; } = "/lzcapp/var/playback";

    public string CachePath { get; set; } = "/lzcapp/cache/playback";

    public string HomeRoot { get; set; } = "/lzcapp/run/mnt/home";

    public string RemoteRoot { get; set; } = "/lzcapp/media/RemoteFS";

    // Explicit per-user roots for external disks or administrator-approved sources.
    public Dictionary<string, string[]> AdditionalRoots { get; } = new(StringComparer.Ordinal);

    public int MaxSessions { get; set; } = 8;

    public int MaxSessionsPerUser { get; set; } = 3;

    public int MaxTranscodes { get; set; } = 2;

    public string HardwareAcceleration { get; set; } = "none";

    public bool EnableHardwareFallback { get; set; } = true;

    public bool EnableTonemapping { get; set; } = true;

    public string RenderDevice { get; set; } = "/dev/dri/renderD128";

    public bool EnableThrottling { get; set; } = true;

    public int ThrottleLeadSeconds { get; set; } = 90;

    public int ThrottleResumeSeconds { get; set; } = 45;

    public int IdleSeconds { get; set; } = 120;

    public int ReapIntervalSeconds { get; set; } = 10;

    public int SegmentLengthSeconds { get; set; } = 3;

    public int DynamicSeekThresholdSeconds { get; set; } = 24;

    public int SegmentWaitTimeoutSeconds { get; set; } = 20;

    public int KeyframeExtractTimeoutSeconds { get; set; } = 5;

    public int PlayTokenTtlSeconds { get; set; } = 21600;

    public int MaxSignBatchSize { get; set; } = 200;

    public string? InternalApiToken { get; set; }

    public bool AutoGenerateInternalApiToken { get; set; }

    public string? SigningKey { get; set; }

    public int ProbeTimeoutSeconds { get; set; } = 30;

    public int ProbeCacheEntries { get; set; } = 128;

    public int ProbeCacheMinutes { get; set; } = 30;

    public int StartupTimeoutSeconds { get; set; } = 30;

    public long MaxCacheBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    public long MinFreeBytes { get; set; } = 1024L * 1024 * 1024;

    // Enabled only in ASPNETCORE_ENVIRONMENT=Development; never accepted in production.
    public string? DevelopmentUser { get; set; }
}
