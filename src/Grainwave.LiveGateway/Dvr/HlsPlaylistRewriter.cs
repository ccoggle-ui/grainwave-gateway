// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Provisioning;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Rewrites Dispatcharr in-progress HLS playlists so every segment URI routes through
/// the gateway (<c>/livetv/rec/{token}/seg/{segment}</c>) and no backend host or path
/// ever reaches the client. Refuses any absolute URI targeting another host/origin or
/// another recording (SSRF guard).
/// </summary>
public static partial class HlsPlaylistRewriter
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\.ts$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSegmentNameRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\.(?:ts|mp4|m4s|key|bin)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeAssetNameRegex();

    [GeneratedRegex("URI\\s*=\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TagUriAttributeRegex();

    public static bool IsSafeSegmentName(string? segment) =>
        !string.IsNullOrEmpty(segment)
        && !segment.Contains("..", StringComparison.Ordinal)
        && SafeSegmentNameRegex().IsMatch(segment);

    public static bool IsSafeSegmentOrAssetName(string? assetName) =>
        !string.IsNullOrEmpty(assetName)
        && !assetName.Contains("..", StringComparison.Ordinal)
        && SafeAssetNameRegex().IsMatch(assetName);

    public static bool TryRewrite(
        string playlistText,
        Uri backendBaseUri,
        int dispatcharrRecordingId,
        string gatewaySegmentPrefix,
        out string rewritten)
    {
        ArgumentNullException.ThrowIfNull(playlistText);
        ArgumentNullException.ThrowIfNull(backendBaseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewaySegmentPrefix);

        rewritten = string.Empty;

        var expectedHlsPrefix = BuildExpectedHlsPathPrefix(backendBaseUri, dispatcharrRecordingId);
        var normalizedGatewayPrefix = gatewaySegmentPrefix.TrimEnd('/') + "/";
        var output = new StringBuilder(playlistText.Length + 256);

        using var reader = new StringReader(playlistText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                output.Append('\n');
                continue;
            }

            if (trimmed[0] == '#')
            {
                if (!TryRewriteTagLine(trimmed, normalizedGatewayPrefix, out var rewrittenTag))
                {
                    return false;
                }

                output.Append(rewrittenTag);
                output.Append('\n');
                continue;
            }

            if (!TryExtractSafeSegmentName(trimmed, backendBaseUri, expectedHlsPrefix, out var segmentName))
            {
                return false;
            }

            output.Append(normalizedGatewayPrefix);
            output.Append(segmentName);
            output.Append('\n');
        }

        rewritten = output.ToString();
        return true;
    }

    private static bool TryRewriteTagLine(
        string line,
        string normalizedGatewayPrefix,
        out string rewrittenLine)
    {
        rewrittenLine = line;

        var matches = TagUriAttributeRegex().Matches(line);
        if (matches.Count == 0)
        {
            return true;
        }

        if (matches.Count > 1)
        {
            return false;
        }

        var isSupportedTag = line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase);
        if (!isSupportedTag)
        {
            return false;
        }

        var uriGroup = matches[0].Groups[1];
        var rawUri = uriGroup.Value.Trim();
        if (rawUri.Length == 0
            || rawUri.StartsWith("//", StringComparison.Ordinal)
            || rawUri.StartsWith('/')
            || rawUri.Contains('/', StringComparison.Ordinal)
            || rawUri.Contains('\\', StringComparison.Ordinal)
            || rawUri.Contains('%', StringComparison.Ordinal)
            || rawUri.IndexOfAny(['?', '#', ':']) >= 0
            || Uri.TryCreate(rawUri, UriKind.Absolute, out _)
            || !IsSafeSegmentOrAssetName(rawUri))
        {
            return false;
        }

        var rewrittenUri = normalizedGatewayPrefix + rawUri;
        rewrittenLine = string.Concat(
            line.AsSpan(0, uriGroup.Index),
            rewrittenUri,
            line.AsSpan(uriGroup.Index + uriGroup.Length));
        return true;
    }

    private static bool TryExtractSafeSegmentName(
        string rawLine,
        Uri backendBaseUri,
        string expectedHlsPrefix,
        out string segmentName)
    {
        segmentName = string.Empty;

        // Protocol-relative URLs (//evil.example/...) are always refused.
        if (rawLine.StartsWith("//", StringComparison.Ordinal) || rawLine.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        string candidatePath;
        if (Uri.TryCreate(rawLine, UriKind.Absolute, out var absoluteUri))
        {
            // Strict SSRF guard: must match the exact backend scheme, host, port, and recording HLS prefix.
            if (!string.Equals(absoluteUri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(absoluteUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!DispatcharrClient.IsSameOriginAndPrefix(backendBaseUri, absoluteUri))
            {
                return false;
            }

            if (!absoluteUri.AbsolutePath.StartsWith(expectedHlsPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            candidatePath = absoluteUri.AbsolutePath[expectedHlsPrefix.Length..];
        }
        else if (rawLine.StartsWith('/'))
        {
            var pathOnly = StripQueryAndFragment(rawLine);
            if (!pathOnly.StartsWith(expectedHlsPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            candidatePath = pathOnly[expectedHlsPrefix.Length..];
        }
        else
        {
            candidatePath = StripQueryAndFragment(rawLine);
        }

        if (candidatePath.Contains('/', StringComparison.Ordinal)
            || candidatePath.Contains('%', StringComparison.Ordinal)
            || !IsSafeSegmentName(candidatePath))
        {
            return false;
        }

        segmentName = candidatePath;
        return true;
    }

    private static string StripQueryAndFragment(string value)
    {
        var cut = value.IndexOfAny(['?', '#']);
        return cut < 0 ? value : value[..cut];
    }

    private static string BuildExpectedHlsPathPrefix(Uri backendBaseUri, int dispatcharrRecordingId)
    {
        var basePath = backendBaseUri.AbsolutePath.TrimEnd('/');
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{basePath}/api/channels/recordings/{dispatcharrRecordingId}/hls/");
    }
}
