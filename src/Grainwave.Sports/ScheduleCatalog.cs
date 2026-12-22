// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Team metadata in the v2 <see cref="ScheduleCatalog"/>.
/// </summary>
public sealed record CatalogTeam(
    string? EspnId,
    string Name,
    string Abbr,
    string? Logo = null,
    string? Record = null,
    string? Score = null,
    bool? Winner = null,
    string? Color = null,
    string? AltColor = null,
    string? LogoLarge = null,
    string? ShortName = null,
    string? LogoDark = null);

/// <summary>
/// A channel carrying a catalog game, retaining its independent programme airing window.
/// </summary>
public sealed record CatalogChannel(
    int Idx,
    string Id,
    string Num,
    string Name,
    string Source,
    string Title,
    DateTime AirStartUtc,
    DateTime AirEndUtc,
    string? LogoUrl = null,
    bool Confirmed = true,
    string? Label = null,
    string? TeamId = null);

/// <summary>
/// One game or non-team event in the v2 <see cref="ScheduleCatalogSnapshot"/>.
/// Stores only matched channels; per-user availability and ranking are computed at request time.
/// </summary>
public sealed record CatalogGame(
    string Id,
    IReadOnlyList<string> Aliases,
    string Sport,
    string League,
    string LeagueName,
    string Kind,
    string Title,
    CatalogTeam? Away,
    CatalogTeam? Home,
    DateTime StartUtc,
    DateTime? EndUtc,
    string State,
    string? Detail,
    string? Network,
    IReadOnlyList<ScheduledBroadcast> Broadcasts,
    ScheduledVenue? Venue,
    ScheduledOdds? Odds,
    DateTime? OddsAsOfUtc,
    IReadOnlyList<CatalogChannel> Channels);

/// <summary>
/// Immutable v2 sports schedule catalog snapshot spanning ET <c>yesterday..day+ScheduleDays-1</c>
/// for ESPN games plus channel-sourced games and non-team "Other" events within the channel horizon.
/// </summary>
public sealed class ScheduleCatalogSnapshot
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ScheduleCatalogSnapshot"/> class.
    /// </summary>
    public ScheduleCatalogSnapshot(
        long generation,
        DateTime builtUtc,
        long guideGeneration,
        string? sourceToken,
        DateOnly minEtDate,
        DateOnly maxEtDate,
        int channelMatchHorizonHours,
        string enrichmentStatus,
        DateTime? espnAsOfUtc,
        IReadOnlyDictionary<(string LeagueId, DateOnly Date), DateTime> espnAsOfByLeagueDay,
        IReadOnlyList<CatalogGame> games)
    {
        Generation = generation;
        BuiltUtc = builtUtc;
        GuideGeneration = guideGeneration;
        SourceToken = sourceToken;
        MinEtDate = minEtDate;
        MaxEtDate = maxEtDate;
        ChannelMatchHorizonHours = channelMatchHorizonHours;
        EnrichmentStatus = enrichmentStatus;
        EspnAsOfUtc = espnAsOfUtc;
        EspnAsOfByLeagueDay = espnAsOfByLeagueDay;
        Games = games;

        var byId = new Dictionary<string, CatalogGame>(games.Count, StringComparer.Ordinal);
        foreach (var game in games)
        {
            byId[game.Id] = game;
        }

        GamesById = byId;
    }

    /// <summary>Gets the monotonic catalog generation (increments on build, ESPN merge, and live update).</summary>
    public long Generation { get; }

    /// <summary>Gets when the underlying guide scan was built (UTC).</summary>
    public DateTime BuiltUtc { get; }

    /// <summary>Gets the guide refresh generation observed when built.</summary>
    public long GuideGeneration { get; }

    /// <summary>Gets the channel snapshot's shared token when built.</summary>
    public string? SourceToken { get; }

    /// <summary>Gets the earliest US Eastern date covered by the ESPN window.</summary>
    public DateOnly MinEtDate { get; }

    /// <summary>Gets the latest US Eastern date covered by the ESPN window.</summary>
    public DateOnly MaxEtDate { get; }

    /// <summary>Gets the configured channel-matching horizon in hours.</summary>
    public int ChannelMatchHorizonHours { get; }

    /// <summary>Gets the normalized ESPN enrichment state ("on", "off", or "degraded").</summary>
    public string EnrichmentStatus { get; }

    /// <summary>Gets the latest ESPN fetch timestamp across loaded days, if any.</summary>
    public DateTime? EspnAsOfUtc { get; }

    /// <summary>Gets the latest ESPN fetch timestamp per <c>(LeagueId, EasternDate)</c>.</summary>
    public IReadOnlyDictionary<(string LeagueId, DateOnly Date), DateTime> EspnAsOfByLeagueDay { get; }

    /// <summary>Gets all catalog games ordered by start time, league display name, title, and id.</summary>
    public IReadOnlyList<CatalogGame> Games { get; }

    /// <summary>Gets games indexed by canonical id.</summary>
    public IReadOnlyDictionary<string, CatalogGame> GamesById { get; }
}

/// <summary>
/// Bounded, 48-hour persisted map from provisional <c>t:&lt;hash&gt;</c> ids to canonical
/// <c>espn:&lt;eventId&gt;</c> ids stored in <c>$GRAINWAVE_DATA_DIR/sports-aliases.json</c>.
/// </summary>
public sealed class SportsAliasStore
{
    /// <summary>Duration for which merged <c>t:&rarr;espn:</c> aliases are retained.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(48);

    /// <summary>Maximum number of persisted alias entries.</summary>
    public const int MaxEntries = 2000;

    /// <summary>Alias file name inside <see cref="SportsOptions.DataDirectory"/>.</summary>
    public const string FileName = "sports-aliases.json";

    private static readonly TimeSpan RefreshPersistThreshold = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly object _gate = new();
    private readonly Func<string?> _dataDirectoryProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;
    private readonly Dictionary<string, AliasEntry> _entries = new(StringComparer.Ordinal);
    private DateTime _lastPersistedUtc = DateTime.MinValue;
    private bool _loaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsAliasStore"/> class.
    /// </summary>
    public SportsAliasStore(
        string? dataDirectory = null,
        TimeProvider? timeProvider = null,
        ILogger? logger = null)
        : this(() => dataDirectory, timeProvider, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsAliasStore"/> class with a directory provider.
    /// </summary>
    public SportsAliasStore(
        Func<string?>? dataDirectoryProvider,
        TimeProvider? timeProvider = null,
        ILogger? logger = null)
    {
        _dataDirectoryProvider = dataDirectoryProvider ?? (() => null);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Gets the current number of non-expired aliases in memory.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                EnsureLoadedLocked();
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                PruneExpiredLocked(now);
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Resolves <paramref name="idOrAlias"/> to its canonical target id if an unexpired alias exists,
    /// otherwise returns <paramref name="idOrAlias"/> trimmed.
    /// </summary>
    public string ResolveId(string idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias))
        {
            return string.Empty;
        }

        var trimmed = idOrAlias.Trim();
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (_entries.TryGetValue(trimmed, out var entry))
            {
                var now = _timeProvider.GetUtcNow().UtcDateTime;
                if (now - entry.RecordedUtc < Retention)
                {
                    return entry.Target;
                }

                _entries.Remove(trimmed);
                TrySaveLocked(now);
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Records a single <c>t:&rarr;espn:</c> alias mapping, enforcing the 48h TTL and 2000-entry cap.
    /// </summary>
    public void Record(string alias, string target, DateTime? nowUtc = null)
        => RecordBatchAndSnapshotByTarget(new[] { (alias, target) }, nowUtc ?? _timeProvider.GetUtcNow().UtcDateTime);

    /// <summary>
    /// Records one or more <c>t:&rarr;espn:</c> aliases, enforcing the 48h TTL and 2000-entry cap,
    /// and returns all active aliases grouped by target id.
    /// </summary>
    public Dictionary<string, List<string>> RecordBatchAndSnapshotByTarget(
        IEnumerable<(string Alias, string Target)> mappings,
        DateTime nowUtc)
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            var changed = PruneExpiredLocked(nowUtc);
            var refreshFlush = false;

            foreach (var (rawAlias, rawTarget) in mappings)
            {
                if (string.IsNullOrWhiteSpace(rawAlias)
                    || string.IsNullOrWhiteSpace(rawTarget)
                    || !rawAlias.StartsWith("t:", StringComparison.Ordinal)
                    || !rawTarget.StartsWith("espn:", StringComparison.Ordinal))
                {
                    continue;
                }

                if (_entries.TryGetValue(rawAlias, out var existing))
                {
                    if (!string.Equals(existing.Target, rawTarget, StringComparison.Ordinal))
                    {
                        _entries[rawAlias] = new AliasEntry(rawAlias, rawTarget, nowUtc);
                        changed = true;
                    }
                    else if (nowUtc - existing.RecordedUtc >= RefreshPersistThreshold)
                    {
                        _entries[rawAlias] = new AliasEntry(rawAlias, rawTarget, nowUtc);
                        refreshFlush = true;
                    }
                }
                else
                {
                    _entries[rawAlias] = new AliasEntry(rawAlias, rawTarget, nowUtc);
                    changed = true;
                }
            }

            if (EnforceCapLocked())
            {
                changed = true;
            }

            if (changed || (refreshFlush && nowUtc - _lastPersistedUtc >= RefreshPersistThreshold))
            {
                TrySaveLocked(nowUtc);
            }

            var byTarget = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var entry in _entries.Values)
            {
                if (!byTarget.TryGetValue(entry.Target, out var list))
                {
                    list = new List<string>(2);
                    byTarget[entry.Target] = list;
                }

                list.Add(entry.Alias);
            }

            foreach (var list in byTarget.Values)
            {
                if (list.Count > 1)
                {
                    list.Sort(StringComparer.Ordinal);
                }
            }

            return byTarget;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        var path = ResolveFilePath();
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            var doc = JsonSerializer.Deserialize<AliasDocument>(bytes, JsonOptions);
            if (doc?.Entries is null)
            {
                _logger?.LogWarning("Sports alias store {Path} had no entries payload; renaming to .bad and starting empty", path);
                _entries.Clear();
                QuarantineCorruptFileLocked(path);
                return;
            }

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            foreach (var item in doc.Entries)
            {
                if (item is null
                    || string.IsNullOrWhiteSpace(item.Alias)
                    || string.IsNullOrWhiteSpace(item.Target)
                    || !item.Alias.StartsWith("t:", StringComparison.Ordinal)
                    || !item.Target.StartsWith("espn:", StringComparison.Ordinal))
                {
                    continue;
                }

                var recorded = item.RecordedUtc.Kind == DateTimeKind.Utc
                    ? item.RecordedUtc
                    : DateTime.SpecifyKind(item.RecordedUtc, DateTimeKind.Utc);
                if (now - recorded >= Retention)
                {
                    continue;
                }

                if (!_entries.TryGetValue(item.Alias, out var existing) || recorded > existing.RecordedUtc)
                {
                    _entries[item.Alias] = new AliasEntry(item.Alias, item.Target, recorded);
                }
            }

            EnforceCapLocked();
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Corrupt sports alias store {Path}; renaming to .bad and starting empty", path);
            _entries.Clear();
            QuarantineCorruptFileLocked(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Could not read sports alias store {Path}; starting fresh", path);
            _entries.Clear();
        }
    }

    private void QuarantineCorruptFileLocked(string path)
    {
        var badPath = path + ".bad";
        try
        {
            File.Move(path, badPath, overwrite: true);
        }
        catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(moveEx, "Could not rename corrupt sports alias store {Path} to {BadPath}", path, badPath);
        }
    }

    private bool PruneExpiredLocked(DateTime nowUtc)
    {
        List<string>? expired = null;
        foreach (var kv in _entries)
        {
            if (nowUtc - kv.Value.RecordedUtc >= Retention)
            {
                expired ??= new List<string>();
                expired.Add(kv.Key);
            }
        }

        if (expired is null)
        {
            return false;
        }

        foreach (var key in expired)
        {
            _entries.Remove(key);
        }

        return true;
    }

    private bool EnforceCapLocked()
    {
        if (_entries.Count <= MaxEntries)
        {
            return false;
        }

        var overflow = _entries.Count - MaxEntries;
        var toRemove = _entries.Values
            .OrderBy(e => e.RecordedUtc)
            .ThenBy(e => e.Alias, StringComparer.Ordinal)
            .Take(overflow)
            .Select(e => e.Alias)
            .ToList();

        foreach (var key in toRemove)
        {
            _entries.Remove(key);
        }

        return toRemove.Count > 0;
    }

    private void TrySaveLocked(DateTime nowUtc)
    {
        var path = ResolveFilePath();
        if (path is null)
        {
            return;
        }

        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        var tempPath = Path.Combine(dir, $"sports-aliases.{Guid.NewGuid():N}.tmp");
        var doc = new AliasDocument
        {
            Entries = _entries.Values
                .OrderBy(e => e.RecordedUtc)
                .ThenBy(e => e.Alias, StringComparer.Ordinal)
                .ToList()
        };

        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, path, overwrite: true);
            _lastPersistedUtc = nowUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Failed to persist sports alias store to {Path}", path);
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    private string? ResolveFilePath()
    {
        var root = _dataDirectoryProvider();
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, FileName);
    }

    private sealed class AliasDocument
    {
        [JsonPropertyName("entries")]
        public List<AliasEntry> Entries { get; set; } = new();
    }

    private sealed record AliasEntry(
        [property: JsonPropertyName("alias")] string Alias,
        [property: JsonPropertyName("target")] string Target,
        [property: JsonPropertyName("recordedUtc")] DateTime RecordedUtc);
}

/// <summary>
/// Maintains the v2 sports schedule catalog across priority builds, incremental late/backfill ESPN
/// day refreshes (without guide rebuilds), live score updates, and persisted <c>t:&rarr;espn:</c> aliases.
/// </summary>
public sealed class ScheduleCatalog : IDisposable
{
    /// <summary>Minimum allowed channel-matching horizon in hours.</summary>
    public const int MinChannelMatchHorizonHours = 24;

    /// <summary>Maximum allowed channel-matching horizon in hours.</summary>
    public const int MaxChannelMatchHorizonHours = 168;

    /// <summary>Default channel-matching horizon in hours, tied to <see cref="GameIndex.WindowAhead"/>.</summary>
    public const int DefaultChannelMatchHorizonHours = GameIndex.WindowAheadHours;

    private const int MaxLiveOverlayEntries = 500;
    private static readonly TimeSpan WindowBack = TimeSpan.FromHours(6);
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan AmbiguityMinDeltaDiff = TimeSpan.FromMinutes(60);
    private static readonly TimeZoneInfo EasternTimeZone = ResolveEasternTimeZone();

    private static readonly Regex TeamarrSidesSeparatorRegex = new(@"\s+(?:vs\.?|v|versus|@|at)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly LeagueScheduleService _leagueSchedules;
    private readonly IGameChannelSource? _channelSource;
    private readonly TimeProvider _timeProvider;
    private readonly Func<SportsOptions> _optionsProvider;
    private readonly ILogger<ScheduleCatalog>? _logger;
    private readonly SportsAliasStore _aliasStore;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<(string LeagueId, string Group, DateOnly Date), StoredEspnDay> _espnDays = new();
    private readonly Dictionary<string, LiveEventOverlay> _liveOverlays = new(StringComparer.Ordinal);

    private CatalogBuildBase? _base;
    private ScheduleCatalogSnapshot? _current;
    private long _generation;
    private long _lastBuildSequence;
    private long _espnVersionSequence;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ScheduleCatalog"/> class for DI.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public ScheduleCatalog(
        LeagueScheduleService leagueSchedules,
        ILogger<ScheduleCatalog> logger,
        SportsOptions options,
        IGameChannelSource? channelSource = null,
        TimeProvider? timeProvider = null)
        : this(
            leagueSchedules,
            logger,
            dataDirectory: null,
            timeProvider: timeProvider,
            optionsProvider: () => options,
            channelSource: channelSource)
    {
        ArgumentNullException.ThrowIfNull(options);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ScheduleCatalog"/> class with an explicit
    /// <paramref name="dataDirectory"/> and optional test overrides.
    /// </summary>
    public ScheduleCatalog(
        LeagueScheduleService leagueSchedules,
        ILogger<ScheduleCatalog>? logger,
        string? dataDirectory,
        TimeProvider? timeProvider = null,
        Func<SportsOptions>? optionsProvider = null,
        IGameChannelSource? channelSource = null)
    {
        ArgumentNullException.ThrowIfNull(leagueSchedules);

        _leagueSchedules = leagueSchedules;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _optionsProvider = optionsProvider ?? (() => new SportsOptions());
        _channelSource = channelSource;
        _aliasStore = new SportsAliasStore(
            () => !string.IsNullOrWhiteSpace(dataDirectory) ? dataDirectory : _optionsProvider().DataDirectory,
            _timeProvider,
            logger);
        _leagueSchedules.OnDaysRefreshed += HandleDaysRefreshed;
        _leagueSchedules.OnHealthChanged += HandleHealthChanged;
    }

    /// <summary>
    /// Occurs after <see cref="Current"/> is replaced by a build, day refresh, or live score update.
    /// Never triggers a guide rebuild or prewarm.
    /// </summary>
    public event Action? Updated;

    /// <summary>Gets the current catalog snapshot without blocking.</summary>
    public ScheduleCatalogSnapshot? Current => Volatile.Read(ref _current);

    /// <summary>Gets the current catalog generation (0 before first build).</summary>
    public long Generation => Volatile.Read(ref _current)?.Generation ?? 0;

    /// <summary>Gets the number of active (non-expired) aliases in the store.</summary>
    public int AliasCount => _aliasStore.Count;

    /// <summary>
    /// Fetches the priority ESPN window, queries the injected <see cref="IGameChannelSource"/> (if any),
    /// publishes a new <see cref="ScheduleCatalogSnapshot"/>, and schedules background ESPN backfill
    /// when <see cref="SportsOptions.ScheduleDays"/> exceeds 2.
    /// </summary>
    public async Task<ScheduleCatalogSnapshot?> BuildAsync(
        DateTime? nowUtc = null,
        long guideGeneration = 0,
        string? sourceToken = null,
        int? scheduleDays = null,
        int? channelMatchHorizonHours = null,
        long? buildSequence = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return Current;
        }

        using var buildCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var buildToken = buildCts.Token;

        try
        {
            await _buildLock.WaitAsync(buildToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _disposed)
        {
            return Current;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed)
            {
                return Current;
            }

            var options = _optionsProvider();
            var effectiveDays = Math.Clamp(
                scheduleDays ?? options.ScheduleDays,
                SportsOptions.MinScheduleDays,
                SportsOptions.MaxScheduleDays);
            var effectiveHorizonHours = Math.Clamp(
                channelMatchHorizonHours ?? DefaultChannelMatchHorizonHours,
                MinChannelMatchHorizonHours,
                MaxChannelMatchHorizonHours);

            var effectiveNow = NormalizeUtc(nowUtc ?? _timeProvider.GetUtcNow().UtcDateTime);
            var windowStart = effectiveNow - WindowBack;
            var windowEnd = effectiveNow + TimeSpan.FromHours(effectiveHorizonHours);

            var espnTask = _leagueSchedules.FetchPriorityWindowAsync(
                Leagues.All,
                effectiveDays,
                cancellationToken: buildToken);

            var channelGames = _channelSource is not null
                ? _channelSource.GetGames(
                    new DateTimeOffset(windowStart, TimeSpan.Zero),
                    new DateTimeOffset(windowEnd, TimeSpan.Zero))
                : Array.Empty<ChannelGame>();

            EspnWindowResult espnWindow;
            try
            {
                espnWindow = await espnTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _disposed)
            {
                return Current;
            }

            var published = PublishBuild(
                channelGames,
                espnWindow,
                effectiveNow,
                guideGeneration,
                sourceToken,
                effectiveDays,
                effectiveHorizonHours,
                buildSequence);

            if (effectiveDays > 2
                && options.EnableEspnEnrichment
                && !_disposed
                && !buildToken.IsCancellationRequested)
            {
                _leagueSchedules.StartBackfill(Leagues.All, effectiveDays, _disposeCts.Token);
            }

            return published;
        }
        finally
        {
            _buildLock.Release();
        }
    }

    /// <summary>
    /// Publishes a full channel-backed catalog snapshot from <paramref name="channelGames"/>
    /// (covering <c>now - 6h .. now + ChannelMatchHorizonHours</c>) and the priority ESPN window.
    /// </summary>
    public ScheduleCatalogSnapshot PublishBuild(
        IReadOnlyList<ChannelGame> channelGames,
        EspnWindowResult espnWindow,
        DateTime nowUtc,
        long guideGeneration = 0,
        string? sourceToken = null,
        int? scheduleDays = null,
        int? channelMatchHorizonHours = null,
        long? buildSequence = null)
    {
        ArgumentNullException.ThrowIfNull(channelGames);
        ArgumentNullException.ThrowIfNull(espnWindow);

        var normalizedNow = NormalizeUtc(nowUtc);
        ScheduleCatalogSnapshot published;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return _current!;
            }

            if (buildSequence.HasValue)
            {
                if (buildSequence.Value < _lastBuildSequence)
                {
                    return _current!;
                }

                _lastBuildSequence = buildSequence.Value;
            }
            else if (_base is not null && normalizedNow < _base.BuiltUtc)
            {
                return _current!;
            }

            var options = _optionsProvider();
            var effectiveDays = Math.Clamp(
                scheduleDays ?? options.ScheduleDays,
                SportsOptions.MinScheduleDays,
                SportsOptions.MaxScheduleDays);
            var effectiveHorizonHours = Math.Clamp(
                channelMatchHorizonHours ?? DefaultChannelMatchHorizonHours,
                MinChannelMatchHorizonHours,
                MaxChannelMatchHorizonHours);

            var easternToday = DateOnly.FromDateTime(ToEasternDateTime(normalizedNow));
            var minEtDate = easternToday.AddDays(-1);
            var maxEtDate = easternToday.AddDays(effectiveDays - 1);

            foreach (var day in espnWindow.Days)
            {
                if (day.Date < minEtDate || day.Date > maxEtDate)
                {
                    continue;
                }

                if (day.Status is EspnFetchStatus.Ok or EspnFetchStatus.OkEmpty or EspnFetchStatus.Stale
                    && day.AsOfUtc.HasValue)
                {
                    TryUpsertEspnDayLocked(day, out _);
                }
            }

            PruneEspnDaysOutsideWindowLocked(minEtDate, maxEtDate, normalizedNow);

            var windowStart = normalizedNow - WindowBack;
            var windowEnd = normalizedNow + TimeSpan.FromHours(effectiveHorizonHours);
            var candidateBase = ExtractBuildBase(
                channelGames,
                normalizedNow,
                windowStart,
                windowEnd,
                guideGeneration,
                sourceToken,
                minEtDate,
                maxEtDate,
                effectiveHorizonHours);

            _base = candidateBase;
            var enrichmentStatus = espnWindow.PriorityTimedOut
                ? _leagueSchedules.GetHealth().EnrichmentStatus
                : espnWindow.Health.EnrichmentStatus;
            published = BuildSnapshotLocked(candidateBase, _current, enrichmentStatus);
            Volatile.Write(ref _current, published);
        }

        SafeInvokeUpdated();
        return published;
    }

    /// <summary>
    /// Incrementally merges late priority or backfilled ESPN days into the current catalog
    /// without re-querying <see cref="IGameChannelSource"/>.
    /// </summary>
    public bool ApplyDaysRefreshed(IReadOnlyList<EspnDayResult> days)
    {
        if (days is null || days.Count == 0)
        {
            return false;
        }

        ScheduleCatalogSnapshot? updated = null;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            var anyAccepted = false;
            var anyGamesChanged = false;

            foreach (var day in days)
            {
                if (day.Status is not (EspnFetchStatus.Ok or EspnFetchStatus.OkEmpty or EspnFetchStatus.Stale)
                    || !day.AsOfUtc.HasValue)
                {
                    continue;
                }

                if (_base is not null && (day.Date < _base.MinEtDate || day.Date > _base.MaxEtDate))
                {
                    continue;
                }

                if (!TryUpsertEspnDayLocked(day, out var dayGamesChanged))
                {
                    continue;
                }

                if (dayGamesChanged)
                {
                    anyGamesChanged = true;
                }

                anyAccepted = true;
            }

            if (!anyAccepted || _base is null)
            {
                return false;
            }

            var enrichmentStatus = _leagueSchedules.GetHealth().EnrichmentStatus;
            if (anyGamesChanged || _current is null)
            {
                updated = BuildSnapshotLocked(_base, _current, enrichmentStatus);
            }
            else
            {
                var (espnAsOfByLeagueDay, latestAsOf) = BuildAsOfMetadataLocked(_base.MinEtDate, _base.MaxEtDate, _optionsProvider());
                var nextGen = Interlocked.Increment(ref _generation);
                updated = new ScheduleCatalogSnapshot(
                    nextGen,
                    _current.BuiltUtc,
                    _current.GuideGeneration,
                    _current.SourceToken,
                    _current.MinEtDate,
                    _current.MaxEtDate,
                    _current.ChannelMatchHorizonHours,
                    enrichmentStatus,
                    latestAsOf,
                    espnAsOfByLeagueDay,
                    _current.Games);
            }

            Volatile.Write(ref _current, updated);
        }

        SafeInvokeUpdated();
        return true;
    }

    /// <summary>
    /// Publishes an updated catalog snapshot when ESPN enrichment health transitions
    /// (for example, from <c>"degraded"</c> to <c>"on"</c>) without changing games or re-querying channels.
    /// Publishes at most once per status change.
    /// </summary>
    public bool ApplyHealthStatus()
    {
        ScheduleCatalogSnapshot? updated = null;
        lock (_stateLock)
        {
            if (_disposed || _base is null || _current is null)
            {
                return false;
            }

            var enrichmentStatus = _leagueSchedules.GetHealth().EnrichmentStatus;
            if (string.Equals(_current.EnrichmentStatus, enrichmentStatus, StringComparison.Ordinal))
            {
                return false;
            }

            var nextGen = Interlocked.Increment(ref _generation);
            updated = new ScheduleCatalogSnapshot(
                nextGen,
                _current.BuiltUtc,
                _current.GuideGeneration,
                _current.SourceToken,
                _current.MinEtDate,
                _current.MaxEtDate,
                _current.ChannelMatchHorizonHours,
                enrichmentStatus,
                _current.EspnAsOfUtc,
                _current.EspnAsOfByLeagueDay,
                _current.Games);

            Volatile.Write(ref _current, updated);
        }

        SafeInvokeUpdated();
        return true;
    }

    /// <summary>
    /// Updates live scoreboard state, scores, and odds in place for matching <c>espn:</c> entries
    /// without re-scanning channel sources, recording a bounded chronological overlay so live state
    /// survives unrelated refreshes and full rebuilds without being overwritten by older data.
    /// </summary>
    public bool ApplyLiveScores(IReadOnlyList<ScheduledGame> liveGames, DateTime asOfUtc)
    {
        if (liveGames is null || liveGames.Count == 0)
        {
            return false;
        }

        var normalizedAsOf = NormalizeUtc(asOfUtc);
        ScheduleCatalogSnapshot? updated = null;
        lock (_stateLock)
        {
            if (_disposed || _current is null)
            {
                return false;
            }

            var updatesById = new Dictionary<string, ScheduledGame>(StringComparer.Ordinal);
            foreach (var g in liveGames)
            {
                if (!string.IsNullOrWhiteSpace(g.EventId))
                {
                    updatesById["espn:" + g.EventId] = g;
                }
            }

            if (updatesById.Count == 0)
            {
                return false;
            }

            var dayGamesByEventId = BuildAuthoritativeDayGamesLocked();
            var acceptedUpdates = new List<(ScheduledGame Live, ScheduledGame? BaseGame)>();
            var acceptedById = new Dictionary<string, ScheduledGame>(StringComparer.Ordinal);
            foreach (var (id, live) in updatesById)
            {
                var eventId = live.EventId!;
                DateTime? maxAuthoritativeAsOf = null;
                ScheduledGame? baseGame = null;
                if (dayGamesByEventId.TryGetValue(eventId, out var dayEntry))
                {
                    maxAuthoritativeAsOf = dayEntry.AsOfUtc;
                    baseGame = dayEntry.Game;
                }

                if (_liveOverlays.TryGetValue(eventId, out var existingOverlay)
                    && (!maxAuthoritativeAsOf.HasValue || existingOverlay.AsOfUtc > maxAuthoritativeAsOf.Value))
                {
                    maxAuthoritativeAsOf = existingOverlay.AsOfUtc;
                }

                if (maxAuthoritativeAsOf.HasValue && normalizedAsOf < maxAuthoritativeAsOf.Value)
                {
                    continue;
                }

                acceptedById[id] = live;
                acceptedUpdates.Add((live, baseGame));
            }

            if (acceptedById.Count == 0)
            {
                return false;
            }

            var changed = false;
            var newGames = new List<CatalogGame>(_current.Games.Count);
            foreach (var existing in _current.Games)
            {
                if (acceptedById.TryGetValue(existing.Id, out var live))
                {
                    var broadcasts = live.Broadcasts ?? existing.Broadcasts;
                    var network = PickPrimaryNetwork(broadcasts) ?? existing.Network;
                    var odds = live.Odds ?? existing.Odds;
                    var oddsAsOf = live.Odds is not null ? normalizedAsOf : existing.OddsAsOfUtc;
                    var next = existing with
                    {
                        Away = live.Away is not null ? MergeCatalogTeam(existing.Away, live.Away) : existing.Away,
                        Home = live.Home is not null ? MergeCatalogTeam(existing.Home, live.Home) : existing.Home,
                        StartUtc = live.StartUtc,
                        State = live.State,
                        Detail = live.Detail,
                        Broadcasts = broadcasts,
                        Network = network,
                        Venue = live.Venue ?? existing.Venue,
                        Odds = odds,
                        OddsAsOfUtc = oddsAsOf,
                    };

                    if (!Equals(next, existing))
                    {
                        changed = true;
                    }

                    newGames.Add(next);
                }
                else
                {
                    newGames.Add(existing);
                }
            }

            if (!changed)
            {
                return false;
            }

            foreach (var (live, baseGame) in acceptedUpdates)
            {
                var mergedLive = baseGame is not null ? MergeScheduledWithLive(baseGame, live) : live;
                _liveOverlays[live.EventId!] = new LiveEventOverlay(
                    live.EventId!,
                    mergedLive,
                    normalizedAsOf,
                    ++_espnVersionSequence);
            }

            EnforceLiveOverlayCapLocked();

            var asOfMap = new Dictionary<(string LeagueId, DateOnly Date), DateTime>(_current.EspnAsOfByLeagueDay);
            var latestAsOf = _current.EspnAsOfUtc;
            foreach (var (live, _) in acceptedUpdates)
            {
                var etDate = DateOnly.FromDateTime(ToEasternDateTime(live.StartUtc));
                if (etDate >= _current.MinEtDate && etDate <= _current.MaxEtDate)
                {
                    var key = (live.LeagueId, etDate);
                    if (!asOfMap.TryGetValue(key, out var cur) || normalizedAsOf > cur)
                    {
                        asOfMap[key] = normalizedAsOf;
                    }
                }

                if (!latestAsOf.HasValue || normalizedAsOf > latestAsOf.Value)
                {
                    latestAsOf = normalizedAsOf;
                }
            }

            var nextGen = Interlocked.Increment(ref _generation);
            updated = new ScheduleCatalogSnapshot(
                nextGen,
                _current.BuiltUtc,
                _current.GuideGeneration,
                _current.SourceToken,
                _current.MinEtDate,
                _current.MaxEtDate,
                _current.ChannelMatchHorizonHours,
                _leagueSchedules.GetHealth().EnrichmentStatus,
                latestAsOf,
                asOfMap,
                newGames);

            Volatile.Write(ref _current, updated);
        }

        SafeInvokeUpdated();
        return true;
    }

    /// <summary>
    /// Resolves a canonical or aliased game id to the canonical id (following unexpired <c>t:&rarr;espn:</c> aliases).
    /// </summary>
    public string ResolveId(string idOrAlias) => _aliasStore.ResolveId(idOrAlias);

    /// <summary>
    /// Resolves a canonical or aliased game id against the current snapshot.
    /// </summary>
    public CatalogGame? Resolve(string idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias))
        {
            return null;
        }

        var snapshot = Current;
        if (snapshot is null)
        {
            return null;
        }

        var trimmed = idOrAlias.Trim();
        if (snapshot.GamesById.TryGetValue(trimmed, out var direct))
        {
            return direct;
        }

        var resolvedId = _aliasStore.ResolveId(trimmed);
        if (!string.Equals(resolvedId, trimmed, StringComparison.Ordinal)
            && snapshot.GamesById.TryGetValue(resolvedId, out var aliased))
        {
            return aliased;
        }

        return null;
    }

    /// <summary>
    /// Attempts to resolve <paramref name="idOrAlias"/> to a <see cref="CatalogGame"/> in the current snapshot.
    /// </summary>
    public bool TryGetGame(string idOrAlias, out CatalogGame? game)
    {
        game = Resolve(idOrAlias);
        return game is not null;
    }

    /// <summary>
    /// Returns the game's channels whose ids appear in <paramref name="visibleChannelIds"/>.
    /// Never leaks hidden channels.
    /// </summary>
    public static IReadOnlyList<CatalogChannel> GetVisibleChannels(
        CatalogGame game,
        IReadOnlySet<string> visibleChannelIds)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(visibleChannelIds);

        if (game.Channels.Count == 0 || visibleChannelIds.Count == 0)
        {
            return Array.Empty<CatalogChannel>();
        }

        List<CatalogChannel>? visible = null;
        foreach (var ch in game.Channels)
        {
            if (visibleChannelIds.Contains(ch.Id))
            {
                visible ??= new List<CatalogChannel>(game.Channels.Count);
                visible.Add(ch);
            }
        }

        return (IReadOnlyList<CatalogChannel>?)visible ?? Array.Empty<CatalogChannel>();
    }

    /// <summary>
    /// Returns the game's channels visible in <paramref name="visibleChannelIndexes"/>,
    /// with <see cref="CatalogChannel.Idx"/> remapped to the caller's view index.
    /// Never leaks hidden channels.
    /// </summary>
    public static IReadOnlyList<CatalogChannel> GetVisibleChannels(
        CatalogGame game,
        IReadOnlyDictionary<string, int> visibleChannelIndexes)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(visibleChannelIndexes);

        if (game.Channels.Count == 0 || visibleChannelIndexes.Count == 0)
        {
            return Array.Empty<CatalogChannel>();
        }

        List<CatalogChannel>? visible = null;
        foreach (var ch in game.Channels)
        {
            if (visibleChannelIndexes.TryGetValue(ch.Id, out var viewIdx))
            {
                visible ??= new List<CatalogChannel>(game.Channels.Count);
                visible.Add(ch with { Idx = viewIdx });
            }
        }

        return (IReadOnlyList<CatalogChannel>?)visible ?? Array.Empty<CatalogChannel>();
    }

    /// <summary>
    /// Counts the channels carrying <paramref name="game"/> present in <paramref name="visibleChannelIds"/>
    /// and determines whether any visible channel is airing it at <paramref name="nowUtc"/>.
    /// </summary>
    public static int CountVisibleChannels(
        CatalogGame game,
        IReadOnlySet<string> visibleChannelIds,
        DateTime nowUtc,
        out bool onNow)
        => CountVisibleChannels(game, visibleChannelIds, nowUtc, out onNow, out _);

    /// <summary>
    /// Counts the channels carrying <paramref name="game"/> present in <paramref name="visibleChannelIds"/>,
    /// counts confirmed channels among them, and determines whether any visible channel is airing it at <paramref name="nowUtc"/>.
    /// </summary>
    public static int CountVisibleChannels(
        CatalogGame game,
        IReadOnlySet<string> visibleChannelIds,
        DateTime nowUtc,
        out bool onNow,
        out int confirmedChannelCount)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(visibleChannelIds);

        onNow = false;
        confirmedChannelCount = 0;
        if (game.Channels.Count == 0 || visibleChannelIds.Count == 0)
        {
            return 0;
        }

        var normalizedNow = NormalizeUtc(nowUtc);
        var count = 0;
        foreach (var ch in game.Channels)
        {
            if (visibleChannelIds.Contains(ch.Id))
            {
                count++;
                if (ch.Confirmed)
                {
                    confirmedChannelCount++;
                }

                if (!onNow && SportsChannelLinks.IsChannelOnNow(ch, game.State, game.StartUtc, normalizedNow))
                {
                    onNow = true;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Counts the channels carrying <paramref name="game"/> present in <paramref name="visibleChannelIndexes"/>
    /// and determines whether any visible channel is airing it at <paramref name="nowUtc"/>.
    /// </summary>
    public static int CountVisibleChannels(
        CatalogGame game,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        DateTime nowUtc,
        out bool onNow)
        => CountVisibleChannels(game, visibleChannelIndexes, nowUtc, out onNow, out _);

    /// <summary>
    /// Counts the channels carrying <paramref name="game"/> present in <paramref name="visibleChannelIndexes"/>,
    /// counts confirmed channels among them, and determines whether any visible channel is airing it at <paramref name="nowUtc"/>.
    /// </summary>
    public static int CountVisibleChannels(
        CatalogGame game,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        DateTime nowUtc,
        out bool onNow,
        out int confirmedChannelCount)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(visibleChannelIndexes);

        onNow = false;
        confirmedChannelCount = 0;
        if (game.Channels.Count == 0 || visibleChannelIndexes.Count == 0)
        {
            return 0;
        }

        var normalizedNow = NormalizeUtc(nowUtc);
        var count = 0;
        foreach (var ch in game.Channels)
        {
            if (visibleChannelIndexes.ContainsKey(ch.Id))
            {
                count++;
                if (ch.Confirmed)
                {
                    confirmedChannelCount++;
                }

                if (!onNow && SportsChannelLinks.IsChannelOnNow(ch, game.State, game.StartUtc, normalizedNow))
                {
                    onNow = true;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Computes the per-user availability status (<c>"available"</c>, <c>"pending"</c>, or <c>"none"</c>)
    /// using the snapshot's channel-matching horizon.
    /// </summary>
    public string GetAvailability(CatalogGame game, int visibleChannelCount, DateTime nowUtc)
    {
        var horizonHours = Current?.ChannelMatchHorizonHours ?? DefaultChannelMatchHorizonHours;
        return GetAvailability(game, visibleChannelCount, nowUtc, horizonHours);
    }

    /// <summary>
    /// Computes the per-user availability status (<c>"available"</c>, <c>"pending"</c>, or <c>"none"</c>)
    /// for an explicit <paramref name="horizonHours"/>.
    /// </summary>
    public static string GetAvailability(CatalogGame game, int visibleChannelCount, DateTime nowUtc, int horizonHours)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (visibleChannelCount > 0)
        {
            return "available";
        }

        return game.StartUtc > NormalizeUtc(nowUtc).AddHours(horizonHours) ? "pending" : "none";
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _disposeCts.Cancel();
        _leagueSchedules.OnDaysRefreshed -= HandleDaysRefreshed;
        _leagueSchedules.OnHealthChanged -= HandleHealthChanged;
        GC.SuppressFinalize(this);
    }

    private void HandleDaysRefreshed(IReadOnlyList<EspnDayResult> days)
    {
        try
        {
            _ = ApplyDaysRefreshed(days);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to apply refreshed ESPN days to ScheduleCatalog");
        }
    }

    private void HandleHealthChanged(EspnHealthSnapshot health)
    {
        try
        {
            ApplyHealthStatus();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to apply ESPN health transition to ScheduleCatalog");
        }
    }

    private void SafeInvokeUpdated()
    {
        try
        {
            Updated?.Invoke();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Subscriber failed handling ScheduleCatalog.Updated");
        }
    }

    private bool TryUpsertEspnDayLocked(EspnDayResult day, out bool gamesChanged)
    {
        gamesChanged = false;
        var key = (day.League.Id, day.Group ?? string.Empty, day.Date);
        if (_espnDays.TryGetValue(key, out var existing) && day.AsOfUtc!.Value < existing.AsOfUtc)
        {
            return false;
        }

        var hadGames = existing is not null && existing.Games.Count > 0;
        var incomingGames = day.Games ?? Array.Empty<ScheduledGame>();
        var hasGames = incomingGames.Count > 0;
        gamesChanged = hadGames || hasGames;

        var incomingAsOf = NormalizeUtc(day.AsOfUtc!.Value);
        _espnDays[key] = new StoredEspnDay(
            day.League.Id,
            day.Group ?? string.Empty,
            day.Date,
            day.Status,
            incomingGames,
            incomingAsOf);

        // Strictly newer authoritative day data supersedes any older live overlay for those events.
        foreach (var game in incomingGames)
        {
            if (!string.IsNullOrWhiteSpace(game.EventId)
                && _liveOverlays.TryGetValue(game.EventId, out var overlay)
                && incomingAsOf > overlay.AsOfUtc)
            {
                _liveOverlays.Remove(game.EventId);
            }
        }

        return true;
    }

    private void PruneEspnDaysOutsideWindowLocked(DateOnly minEtDate, DateOnly maxEtDate, DateTime nowUtc)
    {
        List<(string, string, DateOnly)>? stale = null;
        foreach (var key in _espnDays.Keys)
        {
            if (key.Date < minEtDate || key.Date > maxEtDate)
            {
                stale ??= new List<(string, string, DateOnly)>();
                stale.Add(key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                _espnDays.Remove(key);
            }
        }

        if (_liveOverlays.Count == 0)
        {
            return;
        }

        var activeEventIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in _espnDays.Values)
        {
            foreach (var game in day.Games)
            {
                if (!string.IsNullOrWhiteSpace(game.EventId))
                {
                    activeEventIds.Add(game.EventId);
                }
            }
        }

        List<string>? expiredOverlays = null;
        foreach (var overlay in _liveOverlays.Values)
        {
            if (activeEventIds.Contains(overlay.EventId))
            {
                continue;
            }

            var etDate = DateOnly.FromDateTime(ToEasternDateTime(overlay.Game.StartUtc));
            if (etDate < minEtDate || etDate > maxEtDate || nowUtc - overlay.AsOfUtc >= SportsAliasStore.Retention)
            {
                expiredOverlays ??= new List<string>();
                expiredOverlays.Add(overlay.EventId);
            }
        }

        if (expiredOverlays is not null)
        {
            foreach (var eventId in expiredOverlays)
            {
                _liveOverlays.Remove(eventId);
            }
        }
    }

    private void EnforceLiveOverlayCapLocked()
    {
        if (_liveOverlays.Count <= MaxLiveOverlayEntries)
        {
            return;
        }

        var overflow = _liveOverlays.Count - MaxLiveOverlayEntries;
        var toRemove = _liveOverlays.Values
            .OrderBy(o => o.AsOfUtc)
            .ThenBy(o => o.Sequence)
            .ThenBy(o => o.EventId, StringComparer.Ordinal)
            .Take(overflow)
            .Select(o => o.EventId)
            .ToList();

        foreach (var id in toRemove)
        {
            _liveOverlays.Remove(id);
        }
    }

    private Dictionary<string, (ScheduledGame Game, DateTime AsOfUtc, DateTime? OddsAsOfUtc)> BuildAuthoritativeDayGamesLocked(
        DateOnly? minEtDate = null,
        DateOnly? maxEtDate = null,
        SportsOptions? options = null)
    {
        var effectiveMin = minEtDate ?? _base?.MinEtDate ?? DateOnly.MinValue;
        var effectiveMax = maxEtDate ?? _base?.MaxEtDate ?? DateOnly.MaxValue;
        var effectiveOptions = options ?? _optionsProvider();

        var byEventId = new Dictionary<string, (ScheduledGame Game, DateTime AsOfUtc, DateTime? OddsAsOfUtc)>(StringComparer.Ordinal);
        foreach (var day in _espnDays.Values)
        {
            if (day.Date < effectiveMin || day.Date > effectiveMax || !IsLeagueEnabled(day.LeagueId, effectiveOptions))
            {
                continue;
            }

            foreach (var game in day.Games)
            {
                if (string.IsNullOrWhiteSpace(game.EventId))
                {
                    continue;
                }

                if (!byEventId.TryGetValue(game.EventId, out var existing) || day.AsOfUtc >= existing.AsOfUtc)
                {
                    byEventId[game.EventId] = (game, day.AsOfUtc, game.Odds is not null ? day.AsOfUtc : null);
                }
            }
        }

        return byEventId;
    }

    private (Dictionary<(string LeagueId, DateOnly Date), DateTime> ByLeagueDay, DateTime? Latest) BuildAsOfMetadataLocked(
        DateOnly minEtDate,
        DateOnly maxEtDate,
        SportsOptions options)
    {
        var byLeagueDay = new Dictionary<(string LeagueId, DateOnly Date), DateTime>();
        DateTime? latest = null;

        foreach (var day in _espnDays.Values)
        {
            if (day.Date < minEtDate || day.Date > maxEtDate || !IsLeagueEnabled(day.LeagueId, options))
            {
                continue;
            }

            var ldKey = (day.LeagueId, day.Date);
            if (!byLeagueDay.TryGetValue(ldKey, out var cur) || day.AsOfUtc > cur)
            {
                byLeagueDay[ldKey] = day.AsOfUtc;
            }

            if (!latest.HasValue || day.AsOfUtc > latest.Value)
            {
                latest = day.AsOfUtc;
            }
        }

        foreach (var overlay in _liveOverlays.Values)
        {
            if (!IsLeagueEnabled(overlay.Game.LeagueId, options))
            {
                continue;
            }

            var etDate = DateOnly.FromDateTime(ToEasternDateTime(overlay.Game.StartUtc));
            if (etDate < minEtDate || etDate > maxEtDate)
            {
                continue;
            }

            var ldKey = (overlay.Game.LeagueId, etDate);
            if (!byLeagueDay.TryGetValue(ldKey, out var cur) || overlay.AsOfUtc > cur)
            {
                byLeagueDay[ldKey] = overlay.AsOfUtc;
            }

            if (!latest.HasValue || overlay.AsOfUtc > latest.Value)
            {
                latest = overlay.AsOfUtc;
            }
        }

        return (byLeagueDay, latest);
    }

    private ScheduleCatalogSnapshot BuildSnapshotLocked(
        CatalogBuildBase buildBase,
        ScheduleCatalogSnapshot? previousSnapshot,
        string enrichmentStatus)
    {
        var options = _optionsProvider();
        var (espnAsOfByLeagueDay, latestAsOf) = BuildAsOfMetadataLocked(buildBase.MinEtDate, buildBase.MaxEtDate, options);

        // Deduplicate ESPN games across groups/days by EventId, preferring the freshest AsOfUtc,
        // then apply bounded live overlays that are >= the underlying day AsOfUtc.
        var espnByEventId = BuildAuthoritativeDayGamesLocked(buildBase.MinEtDate, buildBase.MaxEtDate, options);

        foreach (var overlay in _liveOverlays.Values)
        {
            if (!IsLeagueEnabled(overlay.Game.LeagueId, options))
            {
                continue;
            }

            if (espnByEventId.TryGetValue(overlay.EventId, out var baseEntry))
            {
                if (overlay.AsOfUtc >= baseEntry.AsOfUtc)
                {
                    var merged = MergeScheduledWithLive(baseEntry.Game, overlay.Game);
                    var oddsAsOf = overlay.Game.Odds is not null ? overlay.AsOfUtc : baseEntry.OddsAsOfUtc;
                    espnByEventId[overlay.EventId] = (merged, overlay.AsOfUtc, oddsAsOf);
                }
            }
        }

        var espnList = espnByEventId.Values.Select(v => v.Game).ToList();
        var matcher = new GameMatcher(espnList);
        var accumulator = new CatalogAccumulator(
            buildBase.WindowStartUtc,
            buildBase.WindowEndUtc,
            matcher,
            espnByEventId);

        foreach (var channelGame in buildBase.ChannelGames)
        {
            accumulator.AddChannelGame(channelGame);
        }

        var aliasMappings = new List<(string Alias, string Target)>(accumulator.DiscoveredAliases);
        var builtGames = accumulator.BuildGames(out var espnChannelMap);

        // Also map any t: id from the immediately preceding snapshot whose channel+airStart now belongs to an espn: game.
        if (previousSnapshot is not null)
        {
            foreach (var prev in previousSnapshot.Games)
            {
                if (!prev.Id.StartsWith("t:", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var ch in prev.Channels)
                {
                    if (espnChannelMap.TryGetValue((ch.Id, ch.AirStartUtc), out var espnId))
                    {
                        aliasMappings.Add((prev.Id, espnId));
                        break;
                    }
                }
            }
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var aliasesByTarget = _aliasStore.RecordBatchAndSnapshotByTarget(aliasMappings, nowUtc);

        var finalGames = new List<CatalogGame>(builtGames.Count);
        foreach (var game in builtGames)
        {
            IReadOnlyList<string> aliases = game.Id.StartsWith("espn:", StringComparison.Ordinal)
                && aliasesByTarget.TryGetValue(game.Id, out var list)
                ? list
                : Array.Empty<string>();
            finalGames.Add(aliases.Count > 0 ? game with { Aliases = aliases } : game);
        }

        var nextGen = Interlocked.Increment(ref _generation);
        return new ScheduleCatalogSnapshot(
            nextGen,
            buildBase.BuiltUtc,
            buildBase.GuideGeneration,
            buildBase.SourceToken,
            buildBase.MinEtDate,
            buildBase.MaxEtDate,
            buildBase.HorizonHours,
            enrichmentStatus,
            latestAsOf,
            espnAsOfByLeagueDay,
            finalGames);
    }

    private static CatalogBuildBase ExtractBuildBase(
        IReadOnlyList<ChannelGame> channelGames,
        DateTime nowUtc,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        long guideGeneration,
        string? sourceToken,
        DateOnly minEtDate,
        DateOnly maxEtDate,
        int horizonHours)
    {
        var windowed = new List<ChannelGame>(channelGames.Count);
        foreach (var game in channelGames)
        {
            if (game is null || game.Channels is null || game.Channels.Count == 0)
            {
                continue;
            }

            List<ChannelGameChannel>? activeChannels = null;
            foreach (var ch in game.Channels)
            {
                if (string.IsNullOrWhiteSpace(ch.ChannelId))
                {
                    continue;
                }

                var airStart = ch.AirStartUtc.UtcDateTime;
                var airEnd = ch.AirEndUtc.UtcDateTime;
                if (airStart >= windowEndUtc || airEnd < windowStartUtc || airEnd <= airStart)
                {
                    continue;
                }

                activeChannels ??= new List<ChannelGameChannel>(game.Channels.Count);
                activeChannels.Add(ch);
            }

            if (activeChannels is not null)
            {
                windowed.Add(activeChannels.Count == game.Channels.Count
                    ? game
                    : game with { Channels = activeChannels });
            }
        }

        return new CatalogBuildBase(
            nowUtc,
            windowStartUtc,
            windowEndUtc,
            guideGeneration,
            sourceToken,
            minEtDate,
            maxEtDate,
            horizonHours,
            windowed);
    }

    private static bool IsLeagueEnabled(string leagueId, SportsOptions options)
    {
        if (!options.EnableEspnEnrichment)
        {
            return false;
        }

        return !options.EspnDisabledLeagues.Any(id => string.Equals(id, leagueId, StringComparison.OrdinalIgnoreCase));
    }

    private static string? PickPrimaryNetwork(IReadOnlyList<ScheduledBroadcast>? broadcasts)
    {
        if (broadcasts is null || broadcasts.Count == 0)
        {
            return null;
        }

        foreach (var b in broadcasts)
        {
            if (string.Equals(b.Market, "national", StringComparison.OrdinalIgnoreCase) && b.Names.Count > 0)
            {
                return b.Names[0];
            }
        }

        foreach (var b in broadcasts)
        {
            if (b.Names.Count > 0)
            {
                return b.Names[0];
            }
        }

        return null;
    }

    private static CatalogTeam MergeCatalogTeam(CatalogTeam? existing, ScheduledTeam live)
        => new(
            live.EspnId ?? existing?.EspnId,
            live.Name,
            string.IsNullOrWhiteSpace(live.Abbreviation) ? live.Name : live.Abbreviation,
            live.Logo ?? existing?.Logo,
            live.Record ?? existing?.Record,
            live.Score,
            live.Winner,
            live.Color ?? existing?.Color,
            live.AltColor ?? existing?.AltColor,
            live.LogoLarge ?? existing?.LogoLarge,
            live.ShortName ?? existing?.ShortName,
            live.LogoDark ?? existing?.LogoDark);

    private static ScheduledTeam MergeScheduledTeam(ScheduledTeam? baseTeam, ScheduledTeam live)
        => new(
            live.EspnId ?? baseTeam?.EspnId,
            live.Name,
            live.Abbreviation,
            live.Logo ?? baseTeam?.Logo,
            live.Record ?? baseTeam?.Record,
            live.Score,
            live.Winner,
            live.Color ?? baseTeam?.Color,
            live.AltColor ?? baseTeam?.AltColor,
            live.LogoLarge ?? baseTeam?.LogoLarge,
            live.ShortName ?? baseTeam?.ShortName,
            live.LogoDark ?? baseTeam?.LogoDark);

    private static ScheduledGame MergeScheduledWithLive(ScheduledGame baseGame, ScheduledGame live)
        => baseGame with
        {
            StartUtc = live.StartUtc,
            Away = live.Away is not null ? MergeScheduledTeam(baseGame.Away, live.Away) : baseGame.Away,
            Home = live.Home is not null ? MergeScheduledTeam(baseGame.Home, live.Home) : baseGame.Home,
            State = live.State,
            Detail = live.Detail,
            Broadcasts = live.Broadcasts ?? baseGame.Broadcasts,
            Venue = live.Venue ?? baseGame.Venue,
            Odds = live.Odds ?? baseGame.Odds,
        };

    private static CatalogTeam ToCatalogTeam(ScheduledTeam team)
        => new(
            team.EspnId,
            team.Name,
            string.IsNullOrWhiteSpace(team.Abbreviation) ? team.Name : team.Abbreviation,
            team.Logo,
            team.Record,
            team.Score,
            team.Winner,
            team.Color,
            team.AltColor,
            team.LogoLarge,
            team.ShortName,
            team.LogoDark);

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
    };

    private static DateTime ToEasternDateTime(DateTime utc)
        => TimeZoneInfo.ConvertTimeFromUtc(NormalizeUtc(utc), EasternTimeZone);

    private static TimeZoneInfo ResolveEasternTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private static string BuildUnmatchedGameId(
        string league,
        ParsedEvent? parsed,
        string title,
        DateTime startUtc,
        string? firstChannelId)
    {
        var seed = parsed is not null
            ? $"{league}|{parsed.Key}|{startUtc:yyyyMMddHHmm}"
            : $"{league}|{title}|{startUtc:yyyyMMddHHmm}|{firstChannelId}";
        return "t:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(seed)), 0, 6).ToLowerInvariant();
    }

    private static ParsedEvent? ParsedFromTeams(ScheduledGame? game)
    {
        if (game?.Away is not { } away || game.Home is not { } home)
        {
            return null;
        }

        return ParsedFromNames(away.Name, home.Name, game.LeagueId);
    }

    private static ParsedEvent? ParsedFromSides(string away, string home, string competition)
        => ParsedFromNames(away, home, competition);

    private static ParsedEvent? ParsedFromNames(string away, string home, string competition)
    {
        var a = SportMatching.CanonTeam(away);
        var b = SportMatching.CanonTeam(home);
        if (a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.Ordinal))
        {
            return null;
        }

        var pair = string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";
        return new ParsedEvent(competition, pair, true);
    }

    private static string[]? SplitTeamarrSides(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var s = SportMatching.MatchupLine(name).Trim();
        var bar = s.IndexOf('|');
        if (bar >= 0)
        {
            s = s[(bar + 1)..].Trim();
        }
        else
        {
            var colon = s.IndexOf(':');
            if (colon >= 0)
            {
                s = s[(colon + 1)..].Trim();
            }
        }

        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            parts = TeamarrSidesSeparatorRegex.Split(s).Where(p => p.Length > 0).Select(p => p.Trim()).ToArray();
        }

        if (parts.Length != 2)
        {
            return null;
        }

        return parts[0].Length is >= 2 and <= 40 && parts[1].Length is >= 2 and <= 40 ? parts : null;
    }

    private static decimal ParseChannelNumber(string? number)
        => decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value
            : decimal.MaxValue;

    private sealed record StoredEspnDay(
        string LeagueId,
        string Group,
        DateOnly Date,
        EspnFetchStatus Status,
        IReadOnlyList<ScheduledGame> Games,
        DateTime AsOfUtc);

    private sealed record LiveEventOverlay(
        string EventId,
        ScheduledGame Game,
        DateTime AsOfUtc,
        long Sequence);

    private sealed record CatalogBuildBase(
        DateTime BuiltUtc,
        DateTime WindowStartUtc,
        DateTime WindowEndUtc,
        long GuideGeneration,
        string? SourceToken,
        DateOnly MinEtDate,
        DateOnly MaxEtDate,
        int HorizonHours,
        IReadOnlyList<ChannelGame> ChannelGames);

    private sealed class CatalogAccumulator
    {
        private static readonly HashSet<string> KnownLeagueIds =
            new(Leagues.All.Select(l => l.Id), StringComparer.Ordinal);

        private readonly DateTime _windowStart;
        private readonly DateTime _windowEnd;
        private readonly GameMatcher _matcher;
        private readonly IReadOnlyList<ScheduledGame> _schedule;
        private readonly Dictionary<string, CatalogBuilder> _byEventId = new(StringComparer.Ordinal);
        private readonly List<CatalogBuilder> _unmatched = new();
        private readonly List<CatalogBuilder> _unique = new();

        public CatalogAccumulator(
            DateTime windowStart,
            DateTime windowEnd,
            GameMatcher matcher,
            Dictionary<string, (ScheduledGame Game, DateTime AsOfUtc, DateTime? OddsAsOfUtc)> espnByEventId)
        {
            _windowStart = windowStart;
            _windowEnd = windowEnd;
            _matcher = matcher;
            _schedule = espnByEventId.Values.Select(v => v.Game).ToList();

            foreach (var (espn, _, oddsAsOfUtc) in espnByEventId.Values)
            {
                var sport = Leagues.SportOf(espn.LeagueId);
                var away = espn.Away is not null ? ToCatalogTeam(espn.Away) : null;
                var home = espn.Home is not null ? ToCatalogTeam(espn.Home) : null;
                var broadcasts = espn.Broadcasts ?? Array.Empty<ScheduledBroadcast>();
                var title = !string.IsNullOrWhiteSpace(espn.Label)
                    ? espn.Label
                    : (away is not null && home is not null ? $"{away.Name} @ {home.Name}" : espn.LeagueId);

                _byEventId[espn.EventId!] = new CatalogBuilder
                {
                    EventId = espn.EventId,
                    League = espn.LeagueId,
                    LeagueName = Leagues.DisplayName(espn.LeagueId),
                    Sport = sport,
                    Kind = sport != "other" && away is not null && home is not null ? "matchup" : "event",
                    Title = title,
                    Away = away,
                    Home = home,
                    StartUtc = espn.StartUtc,
                    EndUtc = null,
                    State = espn.State,
                    Detail = espn.Detail,
                    Broadcasts = broadcasts,
                    Network = PickPrimaryNetwork(broadcasts),
                    Venue = espn.Venue,
                    Odds = espn.Odds,
                    OddsAsOfUtc = oddsAsOfUtc,
                    Parsed = ParsedFromTeams(espn),
                };
            }
        }

        public List<(string Alias, string Target)> DiscoveredAliases { get; } = new();

        public void AddChannelGame(ChannelGame channelGame)
        {
            if (channelGame.Channels is null || channelGame.Channels.Count == 0)
            {
                return;
            }

            var activeChannels = new List<CatalogChannel>(channelGame.Channels.Count);
            foreach (var ch in channelGame.Channels)
            {
                if (string.IsNullOrWhiteSpace(ch.ChannelId))
                {
                    continue;
                }

                var airStart = ch.AirStartUtc.UtcDateTime;
                var airEnd = ch.AirEndUtc.UtcDateTime;
                if (airStart >= _windowEnd || airEnd < _windowStart || airEnd <= airStart)
                {
                    continue;
                }

                activeChannels.Add(new CatalogChannel(
                    ch.Index,
                    ch.ChannelId,
                    ch.Number,
                    ch.Name,
                    ch.Source,
                    ch.Title,
                    airStart,
                    airEnd,
                    ch.LogoUrl,
                    ch.Confirmed,
                    ch.Label,
                    ch.TeamId));
            }

            if (activeChannels.Count == 0)
            {
                return;
            }

            var startUtc = channelGame.StartUtc.UtcDateTime;
            DateTime? endUtc = null;
            foreach (var ch in activeChannels)
            {
                if (SportsChannelLinks.HasRealAirWindow(ch.Source)
                    && (!endUtc.HasValue || ch.AirEndUtc > endUtc.Value))
                {
                    endUtc = ch.AirEndUtc;
                }
            }

            var leagueId = ResolveLeagueId(channelGame);
            var sport = !string.IsNullOrWhiteSpace(channelGame.Sport)
                ? channelGame.Sport.Trim()
                : Leagues.SportOf(leagueId);
            var leagueName = !string.IsNullOrWhiteSpace(channelGame.LeagueName)
                ? channelGame.LeagueName.Trim()
                : Leagues.DisplayName(leagueId);
            var title = string.IsNullOrWhiteSpace(channelGame.Title)
                ? activeChannels[0].Title
                : channelGame.Title.Trim();

            if (channelGame.Id.StartsWith("espn:", StringComparison.Ordinal))
            {
                var eventId = channelGame.Id["espn:".Length..].Trim();
                if (eventId.Length > 0)
                {
                    if (!_byEventId.ContainsKey(eventId))
                    {
                        var awayTeam = !string.IsNullOrWhiteSpace(channelGame.AwayTeam)
                            ? new CatalogTeam(null, channelGame.AwayTeam.Trim(), channelGame.AwayTeam.Trim())
                            : null;
                        var homeTeam = !string.IsNullOrWhiteSpace(channelGame.HomeTeam)
                            ? new CatalogTeam(null, channelGame.HomeTeam.Trim(), channelGame.HomeTeam.Trim())
                            : null;

                        _byEventId[eventId] = new CatalogBuilder
                        {
                            EventId = eventId,
                            League = leagueId,
                            LeagueName = leagueName,
                            Sport = sport,
                            Kind = !string.Equals(sport, "other", StringComparison.Ordinal) && awayTeam is not null && homeTeam is not null
                                ? "matchup"
                                : "event",
                            Title = title,
                            Away = awayTeam,
                            Home = homeTeam,
                            StartUtc = startUtc,
                            EndUtc = endUtc,
                            State = "unknown",
                            Parsed = awayTeam is not null && homeTeam is not null
                                ? ParsedFromSides(awayTeam.Name, homeTeam.Name, leagueId)
                                : null,
                        };
                    }

                    foreach (var ch in activeChannels)
                    {
                        AttachChannelToEspn(eventId, ch);
                    }

                    return;
                }
            }

            var hasTeamarr = activeChannels.Any(c => string.Equals(c.Source, "teamarr", StringComparison.OrdinalIgnoreCase));
            var skipEspnMatch = string.Equals(channelGame.Sport, "other", StringComparison.Ordinal)
                || (hasTeamarr && string.Equals(sport, "other", StringComparison.Ordinal));

            if (skipEspnMatch)
            {
                var provisionalId = channelGame.Id.StartsWith("t:", StringComparison.Ordinal) ? channelGame.Id : null;
                AddCandidate(
                    new CatalogBuilder
                    {
                        EventId = null,
                        ProvisionalId = provisionalId,
                        League = leagueId,
                        LeagueName = leagueName,
                        Sport = "other",
                        Kind = "event",
                        Title = title,
                        Away = null,
                        Home = null,
                        StartUtc = startUtc,
                        EndUtc = endUtc,
                        State = "unknown",
                        Parsed = null,
                    },
                    activeChannels,
                    espnAmbiguous: false);
                return;
            }

            var ambiguous = channelGame.IsAmbiguous;

            if (!ambiguous)
            {
                var espn = hasTeamarr
                    ? FindTeamarrScheduleUnambiguous(
                        channelGame,
                        activeChannels,
                        KnownLeagueIds.Contains(leagueId) ? leagueId : null,
                        startUtc,
                        out ambiguous)
                    : FindLinearScheduleUnambiguous(channelGame, activeChannels, startUtc, out ambiguous);

                if (espn is not null && !string.IsNullOrEmpty(espn.EventId))
                {
                    if (channelGame.Id.StartsWith("t:", StringComparison.Ordinal))
                    {
                        DiscoveredAliases.Add((channelGame.Id, "espn:" + espn.EventId));
                    }

                    foreach (var ch in activeChannels)
                    {
                        AttachChannelToEspn(espn.EventId, ch);
                    }

                    return;
                }
            }

            var (awaySide, homeSide) = ResolveSides(channelGame, activeChannels, hasTeamarr);
            if (!ambiguous && IsReplay(leagueId, title, awaySide, homeSide, startUtc))
            {
                return;
            }

            var away = awaySide is not null ? new CatalogTeam(null, awaySide, awaySide) : null;
            var home = homeSide is not null ? new CatalogTeam(null, homeSide, homeSide) : null;

            ParsedEvent? parsed = null;
            if (away is not null && home is not null)
            {
                parsed = ParsedFromSides(away.Name, home.Name, leagueId);
            }
            else
            {
                var parsedTitle = SportMatching.Parse(title);
                if (parsedTitle.IsMatch)
                {
                    parsed = new ParsedEvent(leagueId, parsedTitle.Key, true);
                }
            }

            var unmatchedProvisionalId = channelGame.Id.StartsWith("t:", StringComparison.Ordinal)
                ? channelGame.Id
                : null;

            AddCandidate(
                new CatalogBuilder
                {
                    EventId = null,
                    ProvisionalId = unmatchedProvisionalId,
                    League = leagueId,
                    LeagueName = leagueName,
                    Sport = sport,
                    Kind = away is not null && home is not null ? "matchup" : "event",
                    Title = title,
                    Away = away,
                    Home = home,
                    StartUtc = startUtc,
                    EndUtc = endUtc,
                    State = "unknown",
                    Parsed = parsed,
                },
                activeChannels,
                ambiguous);
        }

        public IReadOnlyList<CatalogGame> BuildGames(out Dictionary<(string ChannelId, DateTime AirStartUtc), string> espnChannelMap)
        {
            espnChannelMap = new Dictionary<(string ChannelId, DateTime AirStartUtc), string>();

            var allBuilders = new List<CatalogBuilder>(_byEventId.Count + _unmatched.Count + _unique.Count);
            allBuilders.AddRange(_byEventId.Values);
            allBuilders.AddRange(_unmatched);
            allBuilders.AddRange(_unique);

            var games = new List<CatalogGame>(allBuilders.Count);
            foreach (var b in allBuilders)
            {
                var id = b.EventId is not null
                    ? "espn:" + b.EventId
                    : !string.IsNullOrWhiteSpace(b.ProvisionalId)
                        ? b.ProvisionalId
                        : BuildUnmatchedGameId(
                            b.League,
                            b.Parsed,
                            b.Title,
                            b.StartUtc,
                            b.Channels.FirstOrDefault()?.Id);

                var orderedChannels = b.Channels
                    .OrderBy(c => SportsChannelLinks.GetSourceRank(c.Source, c.Confirmed))
                    .ThenBy(c => ParseChannelNumber(c.Num))
                    .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(c => c.Id, StringComparer.Ordinal)
                    .ToList();

                // Derive game end time and espnChannelMap from real-window sources (teamarr / linear) only.
                DateTime? endUtc = null;
                foreach (var ch in orderedChannels)
                {
                    if (SportsChannelLinks.HasRealAirWindow(ch.Source)
                        && (!endUtc.HasValue || ch.AirEndUtc > endUtc.Value))
                    {
                        endUtc = ch.AirEndUtc;
                    }
                }

                if (b.EventId is not null)
                {
                    foreach (var ch in orderedChannels)
                    {
                        if (SportsChannelLinks.HasRealAirWindow(ch.Source))
                        {
                            espnChannelMap[(ch.Id, ch.AirStartUtc)] = id;
                        }
                    }
                }

                games.Add(new CatalogGame(
                    id,
                    Array.Empty<string>(),
                    b.Sport,
                    b.League,
                    b.LeagueName,
                    b.Kind,
                    b.Title,
                    b.Away,
                    b.Home,
                    b.StartUtc,
                    endUtc,
                    b.State,
                    b.Detail,
                    b.Network,
                    b.Broadcasts,
                    b.Venue,
                    b.Odds,
                    b.OddsAsOfUtc,
                    orderedChannels));
            }

            return games
                .OrderBy(g => g.StartUtc)
                .ThenBy(g => g.LeagueName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Id, StringComparer.Ordinal)
                .ToList();
        }

        private static string ResolveLeagueId(ChannelGame game)
        {
            if (!string.IsNullOrWhiteSpace(game.League))
            {
                var trimmed = game.League.Trim();
                if (KnownLeagueIds.Contains(trimmed))
                {
                    return trimmed;
                }

                return Leagues.FromCompetitionKey(trimmed)?.Id ?? trimmed;
            }

            var comp = SportMatching.CompetitionOf(game.Title);
            if (comp is not null)
            {
                return Leagues.FromCompetitionKey(comp)?.Id ?? comp;
            }

            return "other";
        }

        private static (string? Away, string? Home) ResolveSides(
            ChannelGame game,
            IReadOnlyList<CatalogChannel> channels,
            bool hasTeamarr)
        {
            if (!string.IsNullOrWhiteSpace(game.AwayTeam) && !string.IsNullOrWhiteSpace(game.HomeTeam))
            {
                return (game.AwayTeam.Trim(), game.HomeTeam.Trim());
            }

            string[]? sides = hasTeamarr
                ? SplitTeamarrSides(game.Title)
                : GameIndex.SplitSides(game.Title);

            if (sides is null)
            {
                foreach (var ch in channels)
                {
                    sides = hasTeamarr
                        ? SplitTeamarrSides(ch.Title) ?? SplitTeamarrSides(ch.Name)
                        : GameIndex.SplitSides(ch.Title);
                    if (sides is not null)
                    {
                        break;
                    }
                }
            }

            return sides is not null ? (sides[0], sides[1]) : (null, null);
        }

        private void AttachChannelToEspn(string eventId, CatalogChannel channel)
        {
            if (!_byEventId.TryGetValue(eventId, out var target))
            {
                return;
            }

            target.AddOrMergeChannel(channel);

            if (target.Parsed is not null)
            {
                for (var i = _unmatched.Count - 1; i >= 0; i--)
                {
                    var candidate = _unmatched[i];
                    if (candidate.Parsed is not null
                        && SportMatching.SameEvent(target.Parsed, target.StartUtc, candidate.Parsed, candidate.StartUtc))
                    {
                        _unmatched.RemoveAt(i);
                        var oldId = !string.IsNullOrWhiteSpace(candidate.ProvisionalId)
                            ? candidate.ProvisionalId
                            : BuildUnmatchedGameId(
                                candidate.League,
                                candidate.Parsed,
                                candidate.Title,
                                candidate.StartUtc,
                                candidate.Channels.FirstOrDefault()?.Id);
                        DiscoveredAliases.Add((oldId, "espn:" + eventId));
                        foreach (var ch in candidate.Channels)
                        {
                            target.AddOrMergeChannel(ch);
                        }
                    }
                }
            }
        }

        private void AddCandidate(
            CatalogBuilder candidate,
            IReadOnlyList<CatalogChannel> channels,
            bool espnAmbiguous)
        {
            CatalogBuilder? target = null;
            if (candidate.Parsed is not null)
            {
                target = _unmatched.FirstOrDefault(b => IsSameUnmatchedEvent(b, candidate));
                if (target is null && !espnAmbiguous)
                {
                    target = _byEventId.Values.FirstOrDefault(b => IsSameUnmatchedEvent(b, candidate));
                }
            }

            if (target is null)
            {
                foreach (var ch in channels)
                {
                    candidate.AddOrMergeChannel(ch);
                }

                if (candidate.Parsed is not null)
                {
                    _unmatched.Add(candidate);
                }
                else
                {
                    _unique.Add(candidate);
                }

                return;
            }

            if (target.EventId is not null)
            {
                var oldId = !string.IsNullOrWhiteSpace(candidate.ProvisionalId)
                    ? candidate.ProvisionalId
                    : BuildUnmatchedGameId(
                        candidate.League,
                        candidate.Parsed,
                        candidate.Title,
                        candidate.StartUtc,
                        channels[0].Id);
                DiscoveredAliases.Add((oldId, "espn:" + target.EventId));
            }

            foreach (var ch in channels)
            {
                if (SportsChannelLinks.HasRealAirWindow(ch.Source)
                    && (!target.EndUtc.HasValue || ch.AirEndUtc > target.EndUtc.Value))
                {
                    target.EndUtc = ch.AirEndUtc;
                }

                target.AddOrMergeChannel(ch);
            }
        }

        /// <summary>
        /// Gets whether a title without an ESPN game of its own is a re-air: the same league has a game of
        /// the same two teams that started within the previous 24 hours. Decided here and not in
        /// <see cref="GameIndex"/>, so the airing is judged again when a late ESPN day arrives.
        /// </summary>
        private bool IsReplay(string leagueId, string title, string? away, string? home, DateTime startUtc)
        {
            IEnumerable<ScheduledGame> games = _matcher.FindGames(title);
            if (away is not null && home is not null)
            {
                games = games.Concat(_matcher.FindGames($"{away} vs {home}"));
            }

            return games.Any(g => string.Equals(g.LeagueId, leagueId, StringComparison.Ordinal)
                && g.State is not ("postponed" or "canceled")
                && g.StartUtc < startUtc
                && startUtc - g.StartUtc <= ReplayWindow);
        }

        private ScheduledGame? FindLinearScheduleUnambiguous(
            ChannelGame game,
            IReadOnlyList<CatalogChannel> channels,
            DateTime startUtc,
            out bool ambiguous)
        {
            var candidates = new List<ScheduledGame>();
            if (!string.IsNullOrWhiteSpace(game.Title))
            {
                candidates.AddRange(_matcher.FindGames(game.Title));
            }

            if (!string.IsNullOrWhiteSpace(game.AwayTeam) && !string.IsNullOrWhiteSpace(game.HomeTeam))
            {
                candidates.AddRange(_matcher.FindGames($"{game.AwayTeam} vs {game.HomeTeam}"));
            }

            foreach (var ch in channels)
            {
                if (!string.IsNullOrWhiteSpace(ch.Title))
                {
                    candidates.AddRange(_matcher.FindGames(ch.Title));
                }
            }

            return SelectUnambiguousBest(candidates, startUtc, out ambiguous);
        }

        private ScheduledGame? FindTeamarrScheduleUnambiguous(
            ChannelGame game,
            IReadOnlyList<CatalogChannel> channels,
            string? leagueId,
            DateTime startUtc,
            out bool ambiguous)
        {
            var candidates = new List<ScheduledGame>();
            if (!string.IsNullOrWhiteSpace(game.Title))
            {
                AddFiltered(candidates, _matcher.FindGames(game.Title), leagueId);
            }

            if (!string.IsNullOrWhiteSpace(game.AwayTeam) && !string.IsNullOrWhiteSpace(game.HomeTeam))
            {
                AddFiltered(candidates, _matcher.FindGames($"{game.AwayTeam} vs {game.HomeTeam}"), leagueId);
            }

            foreach (var ch in channels)
            {
                if (!string.IsNullOrWhiteSpace(ch.Title))
                {
                    AddFiltered(candidates, _matcher.FindGames(ch.Title), leagueId);
                }

                if (!string.IsNullOrWhiteSpace(ch.Name))
                {
                    AddFiltered(candidates, _matcher.FindGames(ch.Name), leagueId);
                }
            }

            var matched = SelectUnambiguousBest(candidates, startUtc, out ambiguous);
            if (matched is not null || ambiguous)
            {
                return matched;
            }

            var (awaySide, homeSide) = ResolveSides(game, channels, hasTeamarr: true);
            if (awaySide is null || homeSide is null)
            {
                return null;
            }

            var a = GameMatcher.Normalize(awaySide);
            var b = GameMatcher.Normalize(homeSide);
            if (a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.Ordinal))
            {
                return null;
            }

            var fallbackCandidates = new List<ScheduledGame>();
            foreach (var scheduled in _schedule)
            {
                if (leagueId is not null && !string.Equals(scheduled.LeagueId, leagueId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!GameMatcher.StartsNear(scheduled, startUtc))
                {
                    continue;
                }

                var sameOrder = scheduled.AwayNames.Contains(a) && scheduled.HomeNames.Contains(b);
                var reversed = scheduled.AwayNames.Contains(b) && scheduled.HomeNames.Contains(a);
                if (sameOrder || reversed)
                {
                    fallbackCandidates.Add(scheduled);
                }
            }

            return SelectUnambiguousBest(fallbackCandidates, startUtc, out ambiguous);
        }

        private static void AddFiltered(List<ScheduledGame> dest, IReadOnlyList<ScheduledGame> found, string? leagueId)
        {
            foreach (var g in found)
            {
                if (leagueId is null || string.Equals(g.LeagueId, leagueId, StringComparison.Ordinal))
                {
                    dest.Add(g);
                }
            }
        }

        private static ScheduledGame? SelectUnambiguousBest(
            IEnumerable<ScheduledGame> candidates,
            DateTime startUtc,
            out bool ambiguous)
        {
            ambiguous = false;
            Dictionary<string, (ScheduledGame Game, TimeSpan Delta)>? byKey = null;

            foreach (var game in candidates)
            {
                if (!GameMatcher.StartsNear(game, startUtc))
                {
                    continue;
                }

                var key = !string.IsNullOrEmpty(game.EventId)
                    ? "espn:" + game.EventId
                    : $"{game.LeagueId}|{game.Label}|{game.StartUtc:O}";

                var delta = (game.StartUtc - startUtc).Duration();
                byKey ??= new Dictionary<string, (ScheduledGame, TimeSpan)>(StringComparer.Ordinal);
                if (!byKey.TryGetValue(key, out var existing) || delta < existing.Delta)
                {
                    byKey[key] = (game, delta);
                }
            }

            if (byKey is null || byKey.Count == 0)
            {
                return null;
            }

            if (byKey.Count == 1)
            {
                return byKey.Values.First().Game;
            }

            var ordered = byKey.Values.OrderBy(x => x.Delta).ToList();
            if (ordered[1].Delta - ordered[0].Delta < AmbiguityMinDeltaDiff)
            {
                ambiguous = true;
                return null;
            }

            return ordered[0].Game;
        }

        private static bool IsSameUnmatchedEvent(CatalogBuilder existing, CatalogBuilder candidate)
            => existing.Parsed is not null
                && candidate.Parsed is not null
                && SportMatching.SameEvent(existing.Parsed, existing.StartUtc, candidate.Parsed, candidate.StartUtc);

        private sealed class CatalogBuilder
        {
            public string? EventId { get; init; }

            public string? ProvisionalId { get; init; }

            public string Sport { get; init; } = "other";

            public string League { get; init; } = "other";

            public string LeagueName { get; init; } = "Other";

            public string Kind { get; init; } = "event";

            public string Title { get; init; } = string.Empty;

            public CatalogTeam? Away { get; init; }

            public CatalogTeam? Home { get; init; }

            public DateTime StartUtc { get; init; }

            public DateTime? EndUtc { get; set; }

            public string State { get; init; } = "unknown";

            public string? Detail { get; init; }

            public string? Network { get; init; }

            public IReadOnlyList<ScheduledBroadcast> Broadcasts { get; init; } = Array.Empty<ScheduledBroadcast>();

            public ScheduledVenue? Venue { get; init; }

            public ScheduledOdds? Odds { get; init; }

            public DateTime? OddsAsOfUtc { get; init; }

            public ParsedEvent? Parsed { get; init; }

            public List<CatalogChannel> Channels { get; } = new();

            public void AddOrMergeChannel(CatalogChannel incoming)
            {
                var incomingRank = SportsChannelLinks.GetSourceRank(incoming.Source, incoming.Confirmed);
                for (var i = 0; i < Channels.Count; i++)
                {
                    var existing = Channels[i];
                    if (string.Equals(existing.Id, incoming.Id, StringComparison.Ordinal))
                    {
                        var existingRank = SportsChannelLinks.GetSourceRank(existing.Source, existing.Confirmed);
                        if (incomingRank < existingRank)
                        {
                            // Higher-ranked source replaces lower-ranked one; keep winner's air window.
                            Channels[i] = incoming;
                        }
                        else if (incomingRank == existingRank && SportsChannelLinks.HasRealAirWindow(existing.Source))
                        {
                            var minStart = incoming.AirStartUtc < existing.AirStartUtc ? incoming.AirStartUtc : existing.AirStartUtc;
                            var maxEnd = incoming.AirEndUtc > existing.AirEndUtc ? incoming.AirEndUtc : existing.AirEndUtc;
                            if (minStart != existing.AirStartUtc || maxEnd != existing.AirEndUtc)
                            {
                                Channels[i] = existing with { AirStartUtc = minStart, AirEndUtc = maxEnd };
                            }
                        }

                        return;
                    }
                }

                Channels.Add(incoming);
            }
        }
    }
}
