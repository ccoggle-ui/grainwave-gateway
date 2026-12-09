// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.Sports;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Reads Teamarr's managed event channels over its read-only channel endpoint and adapts them
/// to <see cref="ITeamarrEventChannelSource"/>.
/// </summary>
/// <remarks>
/// <para>
/// Only <c>GET /api/v1/channels/managed</c> is ever requested. Teamarr's
/// <c>/api/v1/settings/dispatcharr</c> endpoint returns the Dispatcharr admin API key, so it is
/// never called: <see cref="ManagedChannelsPath"/> is the single path this class builds.
/// </para>
/// <para>
/// Teamarr is optional. <see cref="RefreshAsync"/> is driven by the hosted game index; a
/// failed refresh keeps the previous snapshot, so a Teamarr outage degrades to guide-only
/// matching instead of losing every event channel.
/// </para>
/// </remarks>
public sealed class TeamarrEventChannelSource : ITeamarrEventChannelSource
{
    /// <summary>The named <see cref="HttpClient"/> the gateway registers for Teamarr.</summary>
    public const string HttpClientName = "teamarr";

    /// <summary>The only Teamarr path this gateway reads.</summary>
    public const string ManagedChannelsPath = "api/v1/channels/managed";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // Teamarr's payload is snake_case (dispatcharr_channel_id, event_provider, ...).
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly HttpClient _httpClient;
    private readonly IBackendRegistry _backends;
    private readonly IChannelCatalog _catalog;
    private readonly ILogger<TeamarrEventChannelSource>? _logger;

    private IReadOnlyList<TeamarrEventChannel> _current = Array.Empty<TeamarrEventChannel>();

    /// <summary>
    /// Initializes a new instance of the <see cref="TeamarrEventChannelSource"/> class.
    /// </summary>
    /// <param name="httpClient">The Teamarr client, with its base address already set.</param>
    /// <param name="backends">The configured backends, used to resolve Teamarr's channel ids.</param>
    /// <param name="catalog">The shared channel catalog cache.</param>
    /// <param name="logger">Optional logger.</param>
    public TeamarrEventChannelSource(
        HttpClient httpClient,
        IBackendRegistry backends,
        IChannelCatalog catalog,
        ILogger<TeamarrEventChannelSource>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(catalog);

        _httpClient = httpClient;
        _backends = backends;
        _catalog = catalog;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<TeamarrEventChannel> GetEventChannels() => Volatile.Read(ref _current);

    /// <summary>
    /// Gets whether a Teamarr base URL was configured, i.e. whether refreshing can do anything.
    /// </summary>
    public bool IsConfigured => _httpClient.BaseAddress is not null;

    /// <summary>
    /// Fetches the managed channels and replaces the cached event channels.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The event channels now cached; the previous ones when the fetch failed.</returns>
    public async Task<IReadOnlyList<TeamarrEventChannel>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var response = await _httpClient
                .GetAsync(ManagedChannelsPath, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger?.LogWarning(
                    "Teamarr managed channels request failed with HTTP {StatusCode}; keeping {Count} cached event channels",
                    (int)response.StatusCode,
                    _current.Count);
                return _current;
            }

            var payload = await response.Content
                .ReadFromJsonAsync<ManagedChannelsResponse>(JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            var index = BuildChannelIdIndex();
            var events = new List<TeamarrEventChannel>();
            foreach (var channel in payload?.Channels ?? [])
            {
                if (channel is null)
                {
                    continue;
                }

                var dispatcharrChannelId = ReadChannelId(channel.DispatcharrChannelId);
                if (dispatcharrChannelId is null)
                {
                    continue;
                }

                var tvgId = channel.TvgId?.Trim();
                var isEvent = string.Equals(channel.ChannelType?.Trim(), "event", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(tvgId)
                        && tvgId.StartsWith(GameIndex.TeamarrEventTvgIdPrefix, StringComparison.OrdinalIgnoreCase));
                if (!isEvent)
                {
                    continue;
                }

                if (!TryResolveChannelId(index, dispatcharrChannelId.Value, tvgId, out var channelId))
                {
                    // Teamarr knows the channel but no backend catalog has it yet.
                    continue;
                }

                events.Add(new TeamarrEventChannel(
                    channelId,
                    EspnEventId(channel),
                    Clean(channel.League),
                    Clean(channel.Sport),
                    Clean(channel.HomeTeam),
                    Clean(channel.AwayTeam),
                    Clean(channel.EventName),
                    channel.EventDate,
                    tvgId,
                    Clean(channel.ChannelNumber)));
            }

            events.Sort(static (left, right) => string.CompareOrdinal(left.ChannelId, right.ChannelId));
            Volatile.Write(ref _current, events);
            return events;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Teamarr managed channels could not be read; keeping {Count} cached event channels",
                _current.Count);
            return _current;
        }
    }

    private static string? EspnEventId(ManagedChannel channel)
    {
        // An event id is only an ESPN event id when ESPN published the event.
        if (!string.Equals(channel.EventProvider?.Trim(), "espn", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var eventId = channel.EventId?.Trim();
        return string.IsNullOrEmpty(eventId) ? null : eventId;
    }

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? ReadChannelId(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => element.TryGetInt32(out var number) ? number : null,
        JsonValueKind.String => int.TryParse(
            element.GetString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : null,
        _ => null,
    };

    private Dictionary<int, List<BackendChannel>> BuildChannelIdIndex()
    {
        var index = new Dictionary<int, List<BackendChannel>>();
        foreach (var backend in _backends.GetAll())
        {
            var snapshot = _catalog.GetSnapshot(backend.Id);
            if (snapshot is null)
            {
                continue;
            }

            foreach (var channel in snapshot.Channels)
            {
                if (!index.TryGetValue(channel.Id, out var list))
                {
                    list = new List<BackendChannel>(1);
                    index[channel.Id] = list;
                }

                list.Add(new BackendChannel(backend.Id, channel.TvgId));
            }
        }

        return index;
    }

    private static bool TryResolveChannelId(
        IReadOnlyDictionary<int, List<BackendChannel>> index,
        int dispatcharrChannelId,
        string? tvgId,
        out string channelId)
    {
        channelId = string.Empty;
        if (!index.TryGetValue(dispatcharrChannelId, out var candidates) || candidates.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(tvgId))
        {
            foreach (var candidate in candidates)
            {
                if (string.Equals(candidate.TvgId, tvgId, StringComparison.OrdinalIgnoreCase))
                {
                    channelId = SportsChannelId.Encode(candidate.BackendId, dispatcharrChannelId);
                    return true;
                }
            }
        }

        channelId = SportsChannelId.Encode(candidates[0].BackendId, dispatcharrChannelId);
        return true;
    }

    private readonly record struct BackendChannel(string BackendId, string? TvgId);

    private sealed class ManagedChannelsResponse
    {
        public List<ManagedChannel?>? Channels { get; set; }
    }

    private sealed class ManagedChannel
    {
        public string? ChannelType { get; set; }

        public string? EventId { get; set; }

        public string? EventProvider { get; set; }

        public string? TvgId { get; set; }

        /// <summary>Teamarr sends a number, but older payloads send a numeric string.</summary>
        public JsonElement DispatcharrChannelId { get; set; }

        public string? HomeTeam { get; set; }

        public string? AwayTeam { get; set; }

        public string? EventName { get; set; }

        public string? League { get; set; }

        public string? Sport { get; set; }

        public DateTimeOffset? EventDate { get; set; }

        public string? ChannelNumber { get; set; }
    }
}
