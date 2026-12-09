// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Answers the ESPN client from the captured scoreboard files
/// (<c>espn-&lt;league&gt;-&lt;yyyyMMdd&gt;.json</c>) instead of <c>site.api.espn.com</c>.
/// </summary>
/// <remarks>
/// Only scoreboards are captured. Anything else (a game summary, for example) answers
/// <c>404</c>, which is exactly how the engine treats a missing ESPN document, so enrichment
/// reports <c>unavailable</c> rather than inventing data.
/// </remarks>
internal sealed class EspnFixtureHandler : HttpMessageHandler
{
    private readonly SportsFixtureMode _mode;

    public EspnFixtureHandler(SportsFixtureMode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        _mode = mode;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri;
        if (uri is null || !string.Equals(request.Method.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(NotFound());
        }

        // https://site.api.espn.com/apis/site/v2/sports/{sport}/{league}/scoreboard?dates=yyyyMMdd
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 7
            || !string.Equals(segments[0], "apis", StringComparison.Ordinal)
            || !string.Equals(segments[1], "site", StringComparison.Ordinal)
            || !string.Equals(segments[3], "sports", StringComparison.Ordinal)
            || !string.Equals(segments[6], "scoreboard", StringComparison.Ordinal))
        {
            return Task.FromResult(NotFound());
        }

        var league = segments[5];
        var date = ReadQueryValue(uri.Query, "dates");
        if (string.IsNullOrEmpty(league) || string.IsNullOrEmpty(date))
        {
            return Task.FromResult(NotFound());
        }

        var fileName = string.Concat(
            SportsFixtureFiles.EspnFilePrefix,
            league,
            "-",
            date,
            ".json");
        var bytes = SportsFixtureFiles.TryReadBytes(_mode.Directory!, fileName);
        if (bytes is null)
        {
            return Task.FromResult(NotFound());
        }

        return Task.FromResult(Json(bytes));
    }

    private static string? ReadQueryValue(string query, string name)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var key = separator < 0 ? pair : pair[..separator];
            if (!string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal))
            {
                continue;
            }

            return separator < 0
                ? string.Empty
                : Uri.UnescapeDataString(pair[(separator + 1)..]);
        }

        return null;
    }

    private static HttpResponseMessage Json(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes) { Headers = { { "Content-Type", "application/json" } } },
    };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
}

/// <summary>
/// Answers the Teamarr client from the captured <c>teamarr-managed-channels.json</c>, so the
/// optional Teamarr path runs in fixture mode without a Teamarr instance.
/// </summary>
internal sealed class TeamarrFixtureHandler : HttpMessageHandler
{
    /// <summary>The base address the fixture Teamarr client is pointed at.</summary>
    public const string BaseAddress = "http://teamarr.fixture.invalid/";

    private readonly SportsFixtureMode _mode;

    public TeamarrFixtureHandler(SportsFixtureMode mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        _mode = mode;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        // Only the read-only managed-channels document is ever requested.
        var path = request.RequestUri?.AbsolutePath.Trim('/');
        if (path is null
            || !string.Equals(
                path,
                TeamarrEventChannelSource.ManagedChannelsPath,
                StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        var bytes = SportsFixtureFiles.TryReadBytes(_mode.Directory!, SportsFixtureFiles.TeamarrFileName);
        if (bytes is null)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
            {
                Headers = { { "Content-Type", "application/json; charset=utf-8" } },
            },
        });
    }
}
