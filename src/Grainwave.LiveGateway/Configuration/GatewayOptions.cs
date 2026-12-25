// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Grainwave.LiveGateway.Configuration;

/// <summary>
/// Environment-driven configuration for the gateway. Every value is read from a
/// <c>GRAINWAVE_*</c> environment variable so a container needs no config file.
/// </summary>
public sealed class GatewayOptions
{
    public const string DefaultPathBase = "/livetv";
    public const string DefaultPublicUrls = "http://0.0.0.0:8996";
    public const string DefaultAdminUrls = "http://127.0.0.1:8997";
    public const string DefaultDataDir = "data";
    public const string DefaultSourceUrl = "https://github.com/ccoggle-ui/grainwave-gateway";
    public const int DefaultMaxStreams = 6;
    public const int DefaultMaxTranscodes = 2;
    public const int DefaultMaxAudioTranscodes = 6;
    public const int DefaultLivePauseSeconds = 0;
    public const int MinLivePauseSeconds = 60;
    public const int MaxLivePauseSeconds = 7200;

    private static readonly string[] DefaultSportsPriorityLeagues =
    [
        "nfl",
        "nba",
        "college-football",
        "mens-college-basketball",
    ];

    /// <summary>Silo server base URL used for online token validation. Required.</summary>
    public string? SiloBaseUrl { get; set; }

    /// <summary>Path prefix the public listener serves. Normalized to a leading slash.</summary>
    public string PathBase { get; set; } = DefaultPathBase;

    /// <summary>Public listener URLs (health, info, source, and later the public API).</summary>
    public string[] PublicUrls { get; set; } = [DefaultPublicUrls];

    /// <summary>Admin listener URLs. Loopback by default; a container overrides the host.</summary>
    public string[] AdminUrls { get; set; } = [DefaultAdminUrls];

    /// <summary>LAN URL advertised to clients; optional.</summary>
    public string? LanBaseUrl { get; set; }

    /// <summary>Stream base URL; when unset the request base is advertised.</summary>
    public string? StreamBaseUrl { get; set; }

    /// <summary>Persistent data directory (SQLite database, logos, keys created by later tasks).</summary>
    public string DataDir { get; set; } = DefaultDataDir;

    public string? DataKeyFile { get; set; }

    public string? SigningKeyFile { get; set; }

    /// <summary>Path to the JSON array of Dispatcharr backends.</summary>
    public string? BackendsFile { get; set; }

    public string? TeamarrUrl { get; set; }

    /// <summary>Source offer for AGPL-3.0 section 13.</summary>
    public string SourceUrl { get; set; } = DefaultSourceUrl;

    /// <summary>Global concurrent stream cap.</summary>
    public int MaxStreams { get; set; } = DefaultMaxStreams;

    /// <summary>Concurrent video-transcoded variants; 0 refuses every video variant.</summary>
    public int MaxTranscodes { get; set; } = DefaultMaxTranscodes;

    /// <summary>Concurrent audio-transcoded (<c>aac</c>) streams; 0 refuses the <c>aac</c> variant.</summary>
    public int MaxAudioTranscodes { get; set; } = DefaultMaxAudioTranscodes;

    /// <summary>Live pause buffer length in seconds; 0 disables live pause.</summary>
    public int LivePauseSeconds { get; set; } = DefaultLivePauseSeconds;

    public string[] SportsPriorityLeagues { get; set; } = DefaultSportsPriorityLeagues;

    public static GatewayOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new GatewayOptions();
        options.Load(configuration);
        return options;
    }

    public void Load(IConfiguration configuration)
    {
        SiloBaseUrl = Read(configuration, "GRAINWAVE_SILO_BASE_URL");
        PathBase = NormalizePathBase(Read(configuration, "GRAINWAVE_PATH_BASE"));
        PublicUrls = ReadList(configuration, "GRAINWAVE_PUBLIC_URLS", [DefaultPublicUrls]);
        AdminUrls = ReadList(configuration, "GRAINWAVE_ADMIN_URLS", [DefaultAdminUrls]);
        LanBaseUrl = Read(configuration, "GRAINWAVE_LAN_BASE_URL");
        StreamBaseUrl = Read(configuration, "GRAINWAVE_STREAM_BASE_URL");
        DataDir = Read(configuration, "GRAINWAVE_DATA_DIR") ?? DefaultDataDir;
        DataKeyFile = Read(configuration, "GRAINWAVE_DATA_KEY_FILE");
        SigningKeyFile = Read(configuration, "GRAINWAVE_SIGNING_KEY_FILE");
        BackendsFile = Read(configuration, "GRAINWAVE_BACKENDS_FILE");
        TeamarrUrl = Read(configuration, "GRAINWAVE_TEAMARR_URL");
        SourceUrl = Read(configuration, "GRAINWAVE_SOURCE_URL") ?? DefaultSourceUrl;
        MaxStreams = ReadInt(configuration, "GRAINWAVE_MAX_STREAMS", DefaultMaxStreams);
        MaxTranscodes = ReadInt(configuration, "GRAINWAVE_MAX_TRANSCODES", DefaultMaxTranscodes);
        MaxAudioTranscodes = ReadInt(configuration, "GRAINWAVE_MAX_AUDIO_TRANSCODES", DefaultMaxAudioTranscodes);
        LivePauseSeconds = ReadInt(configuration, "GRAINWAVE_LIVE_PAUSE_SECONDS", DefaultLivePauseSeconds);
        SportsPriorityLeagues = ReadList(
            configuration,
            "GRAINWAVE_SPORTS_PRIORITY_LEAGUES",
            DefaultSportsPriorityLeagues);
    }

    /// <summary>
    /// True when the request arrived on one of the admin listeners. The port is the
    /// listener identity: the admin listener binds a different port from the public one.
    /// </summary>
    public bool IsAdminPort(int localPort)
    {
        if (localPort <= 0)
        {
            return false;
        }

        return AdminUrls.Any(url =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Port == localPort);
    }

    public bool TryGetSiloBaseUri(out Uri? uri)
    {
        return Uri.TryCreate(SiloBaseUrl, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static string? Read(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string NormalizePathBase(string? value)
    {
        if (value is null)
        {
            return DefaultPathBase;
        }

        var path = value.Replace('\\', '/');
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    private static string[] ReadList(IConfiguration configuration, string key, string[] fallback)
    {
        var value = Read(configuration, key);
        if (value is null)
        {
            return fallback;
        }

        var parts = value.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? fallback : parts;
    }

    private static int ReadInt(IConfiguration configuration, string key, int fallback)
    {
        var value = Read(configuration, key);
        if (value is null)
        {
            return fallback;
        }

        // An unparseable value becomes -1 so the options validator reports it instead
        // of silently falling back to the default.
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : -1;
    }
}
