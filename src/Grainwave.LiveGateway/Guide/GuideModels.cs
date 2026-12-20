// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Grainwave.LiveGateway.Guide;

public sealed record GuideProgramme(
    string Id,
    DateTimeOffset Start,
    DateTimeOffset End,
    string Title,
    string? SubTitle,
    string? Description,
    ImmutableArray<string> Category,
    bool IsLive,
    bool IsNew = false,
    bool IsPremiere = false);

public sealed record ChannelGuideProgrammes(
    int ChannelId,
    IReadOnlyList<GuideProgramme> Programmes);

public sealed record GuideRefreshResult(
    bool Succeeded,
    GuideBackendSnapshot? Snapshot,
    int ParseErrors,
    string? ErrorMessage);

public sealed class GuideRefreshedEventArgs(
    string backendId,
    string eTag,
    DateTimeOffset refreshedAtUtc) : EventArgs
{
    public string BackendId { get; } = backendId;

    public string ETag { get; } = eTag;

    public DateTimeOffset RefreshedAtUtc { get; } = refreshedAtUtc;
}

internal sealed class ChannelGuideTrack
{
    public static readonly ChannelGuideTrack Empty = new([], []);

    public ChannelGuideTrack(GuideProgramme[] programmes, long[] prefixMaxEndTicks)
    {
        Programmes = programmes;
        PrefixMaxEndTicks = prefixMaxEndTicks;
    }

    public GuideProgramme[] Programmes { get; }

    public long[] PrefixMaxEndTicks { get; }

    public IReadOnlyList<GuideProgramme> Slice(long windowStartTicks, long windowEndTicks)
    {
        if (Programmes.Length == 0 || windowEndTicks <= windowStartTicks)
        {
            return [];
        }

        var firstIndex = FindFirstEndingAfter(PrefixMaxEndTicks, windowStartTicks);
        if (firstIndex >= Programmes.Length)
        {
            return [];
        }

        List<GuideProgramme>? matches = null;
        for (var i = firstIndex; i < Programmes.Length; i++)
        {
            var programme = Programmes[i];
            if (programme.Start.UtcTicks >= windowEndTicks)
            {
                break;
            }

            if (programme.End.UtcTicks > windowStartTicks)
            {
                matches ??= [];
                matches.Add(programme);
            }
        }

        return matches is null ? [] : matches;
    }

    public (GuideProgramme? Current, GuideProgramme? Next) GetNowAndNext(long nowTicks)
    {
        if (Programmes.Length == 0)
        {
            return (null, null);
        }

        var firstIndex = FindFirstEndingAfter(PrefixMaxEndTicks, nowTicks);
        if (firstIndex >= Programmes.Length)
        {
            return (null, null);
        }

        GuideProgramme? current = null;
        GuideProgramme? next = null;

        for (var i = firstIndex; i < Programmes.Length; i++)
        {
            var programme = Programmes[i];
            var startTicks = programme.Start.UtcTicks;
            var endTicks = programme.End.UtcTicks;

            if (current is null && startTicks <= nowTicks && endTicks > nowTicks)
            {
                current = programme;
                continue;
            }

            if (startTicks > nowTicks)
            {
                next = programme;
                break;
            }
        }

        return (current, next);
    }

    private static int FindFirstEndingAfter(long[] prefixMaxEndTicks, long targetTicks)
    {
        var lo = 0;
        var hi = prefixMaxEndTicks.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (prefixMaxEndTicks[mid] > targetTicks)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }
}

/// <summary>
/// Immutable per-backend windowed EPG snapshot holding per-channel time-sorted programme
/// arrays and prefix max-end indexes for sub-millisecond window slicing.
/// </summary>
public sealed record GuideBackendSnapshot
{
    private readonly FrozenDictionary<int, ChannelGuideTrack> _tracksByChannelId;

    internal GuideBackendSnapshot(
        string backendId,
        string eTag,
        DateTimeOffset refreshedAtUtc,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        bool stale,
        int parseErrors,
        long estimatedMemoryBytes,
        bool descriptionsTruncated,
        int truncatedDescriptionCount,
        ImmutableArray<int> orderedChannelIds,
        int programmeCount,
        FrozenDictionary<int, ChannelGuideTrack> tracksByChannelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eTag);

        BackendId = backendId;
        ETag = eTag;
        RefreshedAtUtc = refreshedAtUtc;
        WindowStartUtc = windowStartUtc;
        WindowEndUtc = windowEndUtc;
        Stale = stale;
        ParseErrors = parseErrors;
        EstimatedMemoryBytes = estimatedMemoryBytes;
        DescriptionsTruncated = descriptionsTruncated;
        TruncatedDescriptionCount = truncatedDescriptionCount;
        OrderedChannelIds = orderedChannelIds;
        ProgrammeCount = programmeCount;
        _tracksByChannelId = tracksByChannelId;
    }

    public string BackendId { get; }

    public string ETag { get; }

    public DateTimeOffset RefreshedAtUtc { get; }

    public DateTimeOffset WindowStartUtc { get; }

    public DateTimeOffset WindowEndUtc { get; }

    public bool Stale { get; init; }

    public int ParseErrors { get; }

    public long EstimatedMemoryBytes { get; }

    public bool DescriptionsTruncated { get; }

    public int TruncatedDescriptionCount { get; }

    public ImmutableArray<int> OrderedChannelIds { get; }

    public int TrackedChannelCount => _tracksByChannelId.Count;

    public int ProgrammeCount { get; }

    public IReadOnlyList<GuideProgramme> GetChannelProgrammes(
        int channelId,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        if (end <= start || !_tracksByChannelId.TryGetValue(channelId, out var track))
        {
            return [];
        }

        return track.Slice(start.UtcTicks, end.UtcTicks);
    }

    public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(
        DateTimeOffset start,
        DateTimeOffset end,
        IReadOnlyList<int> channelIds)
    {
        ArgumentNullException.ThrowIfNull(channelIds);

        var result = new Dictionary<int, IReadOnlyList<GuideProgramme>>(channelIds.Count);
        if (end <= start)
        {
            foreach (var channelId in channelIds)
            {
                result[channelId] = [];
            }

            return result;
        }

        var startTicks = start.UtcTicks;
        var endTicks = end.UtcTicks;
        foreach (var channelId in channelIds)
        {
            result[channelId] = _tracksByChannelId.TryGetValue(channelId, out var track)
                ? track.Slice(startTicks, endTicks)
                : [];
        }

        return result;
    }

    public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start)
        {
            yield break;
        }

        var startTicks = start.UtcTicks;
        var endTicks = end.UtcTicks;
        foreach (var channelId in OrderedChannelIds)
        {
            if (!_tracksByChannelId.TryGetValue(channelId, out var track))
            {
                continue;
            }

            var sliced = track.Slice(startTicks, endTicks);
            if (sliced.Count > 0)
            {
                yield return new ChannelGuideProgrammes(channelId, sliced);
            }
        }
    }

    public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(
        int channelId,
        DateTimeOffset asOf)
    {
        if (!_tracksByChannelId.TryGetValue(channelId, out var track))
        {
            return (null, null);
        }

        return track.GetNowAndNext(asOf.UtcTicks);
    }
}

public sealed record GuideProgrammeDto(
    string Id,
    DateTimeOffset Start,
    DateTimeOffset End,
    string Title,
    string? SubTitle,
    string? Desc,
    IReadOnlyList<string> Category,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool IsLive = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool IsNew = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool IsPremiere = false);

public sealed record GuideResponse(
    IReadOnlyDictionary<string, IReadOnlyList<GuideProgrammeDto>> Programmes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Stale = false);

public sealed record NowChannelDto(
    GuideProgrammeDto? Current,
    GuideProgrammeDto? Next);

public sealed record NowResponse(
    DateTimeOffset AsOf,
    IReadOnlyDictionary<string, NowChannelDto> Channels,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Stale = false);
