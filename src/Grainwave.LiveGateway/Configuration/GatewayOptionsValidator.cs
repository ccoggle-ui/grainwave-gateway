// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Configuration;

/// <summary>
/// Fails startup when the gateway cannot serve correctly: no Silo URL, an unusable
/// listener URL, a path base that would expose the API at the root, or overlapping
/// public and admin listeners.
/// </summary>
public sealed class GatewayOptionsValidator : IValidateOptions<GatewayOptions>
{
    public const int MaxAllowedStreams = 64;

    public ValidateOptionsResult Validate(string? name, GatewayOptions options)
    {
        var failures = new List<string>();

        ValidateAbsoluteHttpUrl(
            "GRAINWAVE_SILO_BASE_URL",
            options.SiloBaseUrl,
            required: true,
            failures);
        ValidatePathBase(options.PathBase, failures);

        var publicEndpoints = ValidateListeners(
            "GRAINWAVE_PUBLIC_URLS",
            options.PublicUrls,
            failures);
        var adminEndpoints = ValidateListeners(
            "GRAINWAVE_ADMIN_URLS",
            options.AdminUrls,
            failures);

        foreach (var publicEndpoint in publicEndpoints)
        {
            if (adminEndpoints.Any(admin => admin.Port == publicEndpoint.Port))
            {
                failures.Add(
                    "GRAINWAVE_ADMIN_URLS must use ports that GRAINWAVE_PUBLIC_URLS does not use; "
                    + $"port {publicEndpoint.Port} appears in both.");
            }
        }

        ValidateAbsoluteHttpUrl(
            "GRAINWAVE_LAN_BASE_URL",
            options.LanBaseUrl,
            required: false,
            failures);
        ValidateAbsoluteHttpUrl(
            "GRAINWAVE_STREAM_BASE_URL",
            options.StreamBaseUrl,
            required: false,
            failures);
        ValidateAbsoluteHttpUrl(
            "GRAINWAVE_TEAMARR_URL",
            options.TeamarrUrl,
            required: false,
            failures);
        ValidateAbsoluteHttpUrl(
            "GRAINWAVE_SOURCE_URL",
            options.SourceUrl,
            required: true,
            failures);

        if (options.MaxStreams is < 1 or > MaxAllowedStreams)
        {
            failures.Add(
                $"GRAINWAVE_MAX_STREAMS must be an integer between 1 and {MaxAllowedStreams}.");
        }

        if (options.MaxTranscodes is < 0 or > MaxAllowedStreams)
        {
            failures.Add(
                $"GRAINWAVE_MAX_TRANSCODES must be an integer between 0 and {MaxAllowedStreams}.");
        }

        if (options.MaxAudioTranscodes is < 0 or > MaxAllowedStreams)
        {
            failures.Add(
                $"GRAINWAVE_MAX_AUDIO_TRANSCODES must be an integer between 0 and {MaxAllowedStreams}.");
        }

        if (options.LivePauseSeconds != 0
            && options.LivePauseSeconds is < GatewayOptions.MinLivePauseSeconds or > GatewayOptions.MaxLivePauseSeconds)
        {
            failures.Add(
                $"GRAINWAVE_LIVE_PAUSE_SECONDS must be 0 or an integer between {GatewayOptions.MinLivePauseSeconds} and {GatewayOptions.MaxLivePauseSeconds}.");
        }

        if (string.IsNullOrWhiteSpace(options.DataDir))
        {
            failures.Add("GRAINWAVE_DATA_DIR must not be empty.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidatePathBase(string pathBase, List<string> failures)
    {
        if (pathBase == "/")
        {
            failures.Add(
                "GRAINWAVE_PATH_BASE must be a non-root prefix such as /livetv; a root path base "
                + "would expose the public API without a prefix.");
            return;
        }

        if (!pathBase.StartsWith('/')
            || pathBase.Contains('?', StringComparison.Ordinal)
            || pathBase.Contains('#', StringComparison.Ordinal)
            || pathBase.Any(char.IsWhiteSpace))
        {
            failures.Add(
                "GRAINWAVE_PATH_BASE must start with '/' and contain no whitespace, query or fragment.");
        }
    }

    private static List<ListenerEndpoint> ValidateListeners(
        string variable,
        string[] urls,
        List<string> failures)
    {
        var endpoints = new List<ListenerEndpoint>(urls.Length);

        if (urls.Length == 0)
        {
            failures.Add($"{variable} must list at least one listener URL.");
            return endpoints;
        }

        foreach (var url in urls)
        {
            if (ListenerEndpoint.TryParse(url, out var endpoint, out var error) && endpoint is not null)
            {
                endpoints.Add(endpoint);
            }
            else
            {
                failures.Add($"{variable} contains an invalid listener: {error}");
            }
        }

        return endpoints;
    }

    private static void ValidateAbsoluteHttpUrl(
        string variable,
        string? value,
        bool required,
        List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
            {
                failures.Add($"{variable} is required and must be an absolute http(s) URL.");
            }

            return;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            failures.Add($"{variable} must be an absolute http(s) URL without a query or fragment.");
        }
    }
}
