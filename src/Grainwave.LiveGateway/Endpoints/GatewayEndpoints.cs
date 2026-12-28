// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>Health, the client-facing info document, the caller document and the AGPL source offer.</summary>
public static class GatewayEndpoints
{
    private const int DefaultSearchLimit = 50;
    private const int MaxSearchLimit = 200;

    public static IEndpointRouteBuilder MapGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/healthz", GetHealthz);

        endpoints.MapGet("/api/v1/info", (
            HttpRequest request,
            HttpContext context,
            IOptions<GatewayOptions> options) =>
        {
            var gateway = options.Value;
            var streamBaseUrl = gateway.StreamBaseUrl
                ?? $"{request.Scheme}://{request.Host}{request.PathBase}";
            // Resolved defensively: a host that composes part of the gateway has no fixture switch.
            var fixtureMode = context.RequestServices.GetService<SportsFixtureMode>();

            return Results.Ok(new GatewayInfoResponse(
                GatewayVersion.Value,
                fixtureMode is { Enabled: true } ? GatewayFeatures.AllWithFixtureMode : GatewayFeatures.All,
                gateway.SourceUrl,
                gateway.LanBaseUrl,
                streamBaseUrl));
        });

        endpoints.MapGet("/api/v1/me", GetMeAsync)
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        endpoints.MapGet("/api/v1/channels", GetChannelsAsync)
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        endpoints.MapGet("/api/v1/guide", GetGuideAsync)
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        endpoints.MapGet("/api/v1/now", GetNowAsync)
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        endpoints.MapGet("/api/v1/search", SearchAsync)
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        endpoints.MapPost("/api/v1/streams/{channelId:int}", IssueStreamAsync)
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        endpoints.MapGet("/stream/{token}.ts", RelayStreamAsync)
            .AllowAnonymous();

        endpoints.MapGet("/hls/{token}/index.m3u8", RelayHlsPlaylistAsync)
            .AllowAnonymous();

        endpoints.MapGet("/hls/{token}/{sequence:int}.ts", RelayHlsSegmentAsync)
            .AllowAnonymous();

        endpoints.MapPost("/hls/{token}/pause", PauseHlsSessionAsync)
            .AllowAnonymous();

        endpoints.MapPost("/hls/{token}/resume", ResumeHlsSessionAsync)
            .AllowAnonymous();

        // Ends an HLS session at once so its stream slot is free for the next channel, instead of
        // waiting out the idle sweep. The session URL is the credential, as for the GET routes.
        endpoints.MapDelete("/hls/{token}", EndHlsSessionAsync)
            .AllowAnonymous();
        endpoints.MapDelete("/hls/{token}/index.m3u8", EndHlsSessionAsync)
            .AllowAnonymous();

        endpoints.MapUserSyncEndpoints();

        endpoints.MapSportsEndpoints();
        endpoints.MapSportsTeamsEndpoints();

        endpoints.MapDvrEndpoints();

        endpoints.MapGet("/api/v1/logos/{backendId}/{logoId:int}", GetLogoAsync)
            .AllowAnonymous();

        // AGPL-3.0 section 13: network users are offered the corresponding source.
        endpoints.MapGet("/source", (IOptions<GatewayOptions> options) =>
            Results.Redirect(options.Value.SourceUrl));

        return endpoints;
    }

    private static IResult GetHealthz(
        [FromServices] IBackendRegistry backendRegistry,
        [FromServices] IBackendStatusTracker statusTracker)
    {
        var guideParseErrors = 0;
        foreach (var backend in backendRegistry.GetAll())
        {
            guideParseErrors += statusTracker
                .GetStatus(backend.Id, backend.Name, backend.ChannelProfileId)
                .GuideParseErrors;
        }

        return Results.Ok(new HealthResponse("ok", guideParseErrors));
    }

    private static async Task<IResult> GetGuideAsync(
        string? start,
        string? end,
        string? channelIds,
        HttpContext context,
        [FromServices] IUserStore store,
        [FromServices] IChannelCatalog catalog,
        [FromServices] IChannelLayoutProjection layoutProjection,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] IGuideIndex guideIndex,
        [FromServices] IOptions<GuideCacheOptions> guideOptions,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var user = await ResolveLiveTvUserAsync(context, store, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var options = guideOptions.Value;
        var now = clock.GetUtcNow();

        DateTimeOffset effectiveStart;
        if (string.IsNullOrWhiteSpace(start))
        {
            effectiveStart = now;
        }
        else if (!TryParseIsoUtc(start, out effectiveStart))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        DateTimeOffset effectiveEnd;
        if (string.IsNullOrWhiteSpace(end))
        {
            effectiveEnd = effectiveStart + options.DefaultQueryWindow;
        }
        else if (!TryParseIsoUtc(end, out effectiveEnd))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        if (effectiveEnd <= effectiveStart || (effectiveEnd - effectiveStart) > options.MaxQuerySpan)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        if (!TryParseChannelIds(channelIds, options.MaxChannelIds, out var requestedChannelIds))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var snapshot = await guideIndex.GetSnapshotAsync(user.BackendId, cancellationToken);
        if (snapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.GuideUnavailable);
        }

        var filteredCatalog = await providerCatalogFilter.FilterAsync(
            user,
            catalog.GetSnapshot(user.BackendId),
            cancellationToken);
        if (!filteredCatalog.IsAvailable)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        var allowedIds = filteredCatalog.AllowedSourceChannelIds;
        var targetChannelIds = requestedChannelIds
            ?? SelectChannelIdsByNumber(filteredCatalog.Snapshot, snapshot, options.MaxChannelIds, allowedIds);
        var useGzip = AcceptsGzip(context.Request.Headers.AcceptEncoding);
        var representationETag = ComputeGuideRepresentationETag(
            snapshot,
            effectiveStart,
            effectiveEnd,
            targetChannelIds,
            useGzip,
            filteredCatalog.AllowedSetHash);

        context.Response.Headers.ETag = $"\"{representationETag}\"";
        context.Response.Headers.CacheControl = "private, no-cache";
        context.Response.Headers.Vary = "Accept-Encoding";

        if (MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, representationETag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        var queryChannelIds = allowedIds is null || requestedChannelIds is null
            ? targetChannelIds
            : FilterAllowedIds(targetChannelIds, allowedIds);
        var window = snapshot.QueryWindow(effectiveStart, effectiveEnd, queryChannelIds);
        var programmesDto = new Dictionary<string, IReadOnlyList<GuideProgrammeDto>>(
            targetChannelIds.Count,
            StringComparer.Ordinal);

        foreach (var channelId in targetChannelIds)
        {
            var items = (allowedIds is null || allowedIds.Contains(channelId))
                && window.TryGetValue(channelId, out var list)
                    ? list
                    : [];
            if (items.Count == 0)
            {
                programmesDto[channelId.ToString(CultureInfo.InvariantCulture)] = [];
                continue;
            }

            var dtoList = new GuideProgrammeDto[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                dtoList[i] = ToGuideProgrammeDto(items[i]);
            }

            programmesDto[channelId.ToString(CultureInfo.InvariantCulture)] = dtoList;
        }

        var payload = new GuideResponse(programmesDto, snapshot.Stale);
        await WriteJsonMaybeGzipAsync(context, payload, jsonOptions.Value.SerializerOptions, useGzip, cancellationToken);
        return Results.Empty;
    }

    private static async Task<IResult> GetNowAsync(
        string? channelIds,
        HttpContext context,
        [FromServices] IUserStore store,
        [FromServices] IChannelCatalog catalog,
        [FromServices] IChannelLayoutProjection layoutProjection,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] IGuideIndex guideIndex,
        [FromServices] IOptions<GuideCacheOptions> guideOptions,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var user = await ResolveLiveTvUserAsync(context, store, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        if (!TryParseChannelIds(channelIds, guideOptions.Value.MaxChannelIds, out var requestedChannelIds))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var snapshot = await guideIndex.GetSnapshotAsync(user.BackendId, cancellationToken);
        if (snapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.GuideUnavailable);
        }

        var filteredCatalog = await providerCatalogFilter.FilterAsync(
            user,
            catalog.GetSnapshot(user.BackendId),
            cancellationToken);
        if (!filteredCatalog.IsAvailable)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        var allowedIds = filteredCatalog.AllowedSourceChannelIds;
        var targetChannelIds = requestedChannelIds
            ?? SelectChannelIdsByNumber(filteredCatalog.Snapshot, snapshot, maxCount: int.MaxValue, allowedIds);

        var asOf = clock.GetUtcNow();
        var channelsDto = new Dictionary<string, NowChannelDto>(targetChannelIds.Count, StringComparer.Ordinal);
        foreach (var channelId in targetChannelIds)
        {
            var (current, next) = allowedIds is null || allowedIds.Contains(channelId)
                ? snapshot.GetCurrentAndNext(channelId, asOf)
                : (null, null);
            channelsDto[channelId.ToString(CultureInfo.InvariantCulture)] = new NowChannelDto(
                current is null ? null : ToGuideProgrammeDto(current),
                next is null ? null : ToGuideProgrammeDto(next));
        }

        context.Response.Headers.CacheControl = "private, no-cache";
        context.Response.Headers.Vary = "Accept-Encoding";

        var payload = new NowResponse(asOf, channelsDto, snapshot.Stale);
        await WriteJsonMaybeGzipAsync(
            context,
            payload,
            jsonOptions.Value.SerializerOptions,
            AcceptsGzip(context.Request.Headers.AcceptEncoding),
            cancellationToken);
        return Results.Empty;
    }

    private static async Task<IResult> SearchAsync(
        string? q,
        string? limit,
        HttpContext context,
        [FromServices] IUserStore store,
        [FromServices] IChannelCatalog catalog,
        [FromServices] IChannelLayoutProjection layoutProjection,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] IGuideIndex guideIndex,
        [FromServices] IOptions<GuideCacheOptions> guideOptions,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var user = await ResolveLiveTvUserAsync(context, store, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        if (!TryParseSearchQuery(q, out var foldedQuery)
            || !TryParseSearchLimit(limit, out var effectiveLimit))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var rawCatalogSnapshot = await catalog.GetSnapshotAsync(user.BackendId, cancellationToken);
        ChannelCatalogSnapshot? catalogSnapshot;
        if (user.EffectiveProviderList is not null)
        {
            if (rawCatalogSnapshot is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.CatalogUnavailable);
            }

            var filteredCatalog = await providerCatalogFilter.FilterAsync(
                user,
                layoutProjection.Project(rawCatalogSnapshot),
                cancellationToken);
            if (!filteredCatalog.IsAvailable)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.CatalogUnavailable);
            }

            catalogSnapshot = filteredCatalog.Snapshot!;
        }
        else
        {
            catalogSnapshot = rawCatalogSnapshot is null ? null : layoutProjection.Project(rawCatalogSnapshot);
        }

        var guideSnapshot = await guideIndex.GetSnapshotAsync(user.BackendId, cancellationToken);
        if (catalogSnapshot is null && guideSnapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.BackendUnavailable);
        }

        var channelHits = new List<ChannelDto>();
        if (catalogSnapshot is not null)
        {
            foreach (var channel in catalogSnapshot.Channels)
            {
                if (!ContainsCaseAndDiacriticInsensitive(channel.Name, foldedQuery))
                {
                    continue;
                }

                channelHits.Add(new ChannelDto(
                    channel.Id,
                    channel.Number,
                    channel.Name,
                    channel.TvgId,
                    channel.GroupId,
                    channel.LogoUrl));

                if (channelHits.Count >= effectiveLimit)
                {
                    break;
                }
            }
        }

        var remainingBudget = effectiveLimit - channelHits.Count;
        List<SearchProgrammeHitDto> programmeHits = [];
        if (remainingBudget > 0 && guideSnapshot is not null)
        {
            var now = clock.GetUtcNow();
            var windowEnd = now + guideOptions.Value.Lookahead;
            var matches = new List<(int ChannelId, double ChannelNumber, GuideProgramme Programme)>();

            foreach (var channelProgrammes in guideSnapshot.EnumerateWindow(now, windowEnd))
            {
                CatalogChannel? catalogChannel = null;
                if (catalogSnapshot is not null
                    && !catalogSnapshot.TryGetChannel(channelProgrammes.ChannelId, out catalogChannel))
                {
                    continue;
                }

                var channelNumber = catalogChannel?.Number ?? double.MaxValue;
                foreach (var programme in channelProgrammes.Programmes)
                {
                    if (ContainsCaseAndDiacriticInsensitive(programme.Title, foldedQuery)
                        || ContainsCaseAndDiacriticInsensitive(programme.SubTitle, foldedQuery))
                    {
                        matches.Add((channelProgrammes.ChannelId, channelNumber, programme));
                    }
                }
            }

            if (matches.Count > 0)
            {
                matches.Sort(static (left, right) =>
                {
                    var startCompare = left.Programme.Start.CompareTo(right.Programme.Start);
                    if (startCompare != 0)
                    {
                        return startCompare;
                    }

                    var numberCompare = left.ChannelNumber.CompareTo(right.ChannelNumber);
                    if (numberCompare != 0)
                    {
                        return numberCompare;
                    }

                    var channelCompare = left.ChannelId.CompareTo(right.ChannelId);
                    if (channelCompare != 0)
                    {
                        return channelCompare;
                    }

                    var titleCompare = StringComparer.Ordinal.Compare(left.Programme.Title, right.Programme.Title);
                    return titleCompare != 0
                        ? titleCompare
                        : StringComparer.Ordinal.Compare(left.Programme.Id, right.Programme.Id);
                });

                var takeCount = Math.Min(remainingBudget, matches.Count);
                programmeHits = new List<SearchProgrammeHitDto>(takeCount);
                for (var i = 0; i < takeCount; i++)
                {
                    var match = matches[i];
                    programmeHits.Add(new SearchProgrammeHitDto(
                        match.ChannelId,
                        ToGuideProgrammeDto(match.Programme)));
                }
            }
        }

        var stale = (catalogSnapshot?.Stale ?? false) || (guideSnapshot?.Stale ?? false);
        context.Response.Headers.CacheControl = "private, no-cache";
        context.Response.Headers.Vary = "Accept-Encoding";

        var payload = new SearchResponse(channelHits, programmeHits, stale);
        await WriteJsonMaybeGzipAsync(
            context,
            payload,
            jsonOptions.Value.SerializerOptions,
            AcceptsGzip(context.Request.Headers.AcceptEncoding),
            cancellationToken);
        return Results.Empty;
    }

    private static bool TryParseSearchQuery(string? raw, out string foldedQuery)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            foldedQuery = string.Empty;
            return false;
        }

        var folded = FoldDiacritics(raw.Trim()).Trim();
        if (new StringInfo(folded).LengthInTextElements < 2)
        {
            foldedQuery = string.Empty;
            return false;
        }

        foldedQuery = folded;
        return true;
    }

    private static bool TryParseSearchLimit(string? raw, out int limit)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            limit = DefaultSearchLimit;
            return true;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 1
            || parsed > MaxSearchLimit)
        {
            limit = 0;
            return false;
        }

        limit = parsed;
        return true;
    }

    private static bool ContainsCaseAndDiacriticInsensitive(string? source, string foldedQuery)
    {
        if (string.IsNullOrEmpty(source))
        {
            return false;
        }

        if (Ascii.IsValid(source))
        {
            return source.Contains(foldedQuery, StringComparison.OrdinalIgnoreCase);
        }

        return FoldDiacritics(source).Contains(foldedQuery, StringComparison.OrdinalIgnoreCase);
    }

    private static string FoldDiacritics(string value)
    {
        if (Ascii.IsValid(value))
        {
            return value;
        }

        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(ch);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static GuideProgrammeDto ToGuideProgrammeDto(GuideProgramme programme) =>
        new(
            programme.Id,
            programme.Start,
            programme.End,
            programme.Title,
            programme.SubTitle,
            programme.Description,
            programme.Category,
            programme.IsLive,
            programme.IsNew,
            programme.IsPremiere);

    internal static bool TryParseIsoUtc(string value, out DateTimeOffset parsed) =>
        DateTimeOffset.TryParse(
            value.Trim(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed);

    private static bool TryParseChannelIds(
        string? raw,
        int maxCount,
        out IReadOnlyList<int>? channelIds)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            channelIds = null;
            return true;
        }

        var parts = raw.Split(',', StringSplitOptions.None);
        if (parts.Length > maxCount)
        {
            channelIds = null;
            return false;
        }

        var seen = new HashSet<int>();
        var list = new List<int>(parts.Length);
        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0
                || !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                || id <= 0)
            {
                channelIds = null;
                return false;
            }

            if (seen.Add(id))
            {
                list.Add(id);
            }
        }

        channelIds = list;
        return true;
    }

    private static IReadOnlyList<int> SelectChannelIdsByNumber(
        ChannelCatalogSnapshot? catalogSnapshot,
        GuideBackendSnapshot guideSnapshot,
        int maxCount,
        IReadOnlySet<int>? allowedChannelIds = null)
    {
        if (catalogSnapshot is not null)
        {
            var count = Math.Min(maxCount, catalogSnapshot.Channels.Count);
            var ids = new int[count];
            for (var i = 0; i < count; i++)
            {
                ids[i] = catalogSnapshot.Channels[i].Id;
            }

            return ids;
        }

        if (allowedChannelIds is not null)
        {
            var filtered = new List<int>(Math.Min(maxCount, guideSnapshot.OrderedChannelIds.Length));
            for (var i = 0; i < guideSnapshot.OrderedChannelIds.Length && filtered.Count < maxCount; i++)
            {
                var id = guideSnapshot.OrderedChannelIds[i];
                if (allowedChannelIds.Contains(id))
                {
                    filtered.Add(id);
                }
            }

            return filtered;
        }

        var guideCount = Math.Min(maxCount, guideSnapshot.OrderedChannelIds.Length);
        if (guideCount == guideSnapshot.OrderedChannelIds.Length)
        {
            return guideSnapshot.OrderedChannelIds;
        }

        var fallback = new int[guideCount];
        for (var i = 0; i < guideCount; i++)
        {
            fallback[i] = guideSnapshot.OrderedChannelIds[i];
        }

        return fallback;
    }

    private static IReadOnlyList<int> FilterAllowedIds(
        IReadOnlyList<int> requestedChannelIds,
        IReadOnlySet<int> allowedChannelIds)
    {
        var filtered = new List<int>(requestedChannelIds.Count);
        for (var i = 0; i < requestedChannelIds.Count; i++)
        {
            var id = requestedChannelIds[i];
            if (allowedChannelIds.Contains(id))
            {
                filtered.Add(id);
            }
        }

        return filtered;
    }

    internal static bool AcceptsGzip(StringValues acceptEncoding)
    {
        foreach (var rawHeader in acceptEncoding)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            foreach (var item in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var segments = item.Split(';', StringSplitOptions.TrimEntries);
                if (!string.Equals(segments[0], "gzip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var allowed = true;
                for (var i = 1; i < segments.Length; i++)
                {
                    if (!segments[i].StartsWith("q=", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (double.TryParse(segments[i].AsSpan(2), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var q)
                        && q <= 0.0)
                    {
                        allowed = false;
                        break;
                    }
                }

                if (allowed)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ComputeGuideRepresentationETag(
        GuideBackendSnapshot snapshot,
        DateTimeOffset effectiveStart,
        DateTimeOffset effectiveEnd,
        IReadOnlyList<int> targetChannelIds,
        bool useGzip,
        string? allowedSetHash = null)
    {
        var snapshotETagByteCount = Encoding.UTF8.GetByteCount(snapshot.ETag);
        var allowedHashByteCount = allowedSetHash is null ? 0 : Encoding.UTF8.GetByteCount(allowedSetHash);
        var totalBytes = sizeof(int) + snapshotETagByteCount
            + 1
            + sizeof(long)
            + sizeof(long)
            + 1
            + sizeof(int)
            + (targetChannelIds.Count * sizeof(int))
            + (allowedSetHash is null ? 0 : 1 + sizeof(int) + allowedHashByteCount);

        byte[]? rented = null;
        Span<byte> buffer = totalBytes <= 2048
            ? stackalloc byte[totalBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(totalBytes)).AsSpan(0, totalBytes);

        try
        {
            var offset = 0;
            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], snapshotETagByteCount);
            offset += sizeof(int);

            offset += Encoding.UTF8.GetBytes(snapshot.ETag, buffer[offset..]);

            buffer[offset++] = snapshot.Stale ? (byte)1 : (byte)0;

            BinaryPrimitives.WriteInt64LittleEndian(buffer[offset..], effectiveStart.UtcTicks);
            offset += sizeof(long);

            BinaryPrimitives.WriteInt64LittleEndian(buffer[offset..], effectiveEnd.UtcTicks);
            offset += sizeof(long);

            buffer[offset++] = useGzip ? (byte)1 : (byte)0;

            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], targetChannelIds.Count);
            offset += sizeof(int);

            for (var i = 0; i < targetChannelIds.Count; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], targetChannelIds[i]);
                offset += sizeof(int);
            }

            if (allowedSetHash is not null)
            {
                buffer[offset++] = 1;
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], allowedHashByteCount);
                offset += sizeof(int);
                offset += Encoding.UTF8.GetBytes(allowedSetHash, buffer[offset..]);
            }

            Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
            SHA1.HashData(buffer[..offset], digest);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static async Task WriteJsonMaybeGzipAsync<T>(
        HttpContext context,
        T payload,
        JsonSerializerOptions serializerOptions,
        bool useGzip,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";

        if (!useGzip)
        {
            await JsonSerializer.SerializeAsync(context.Response.Body, payload, serializerOptions, cancellationToken);
            return;
        }

        context.Response.Headers.ContentEncoding = "gzip";
        await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
        await JsonSerializer.SerializeAsync(gzip, payload, serializerOptions, cancellationToken);
    }

    /// <summary>
    /// Answers from the allowlist row the LiveTvUser policy already read, so a request
    /// costs one store lookup.
    /// </summary>
    private static async Task<IResult> GetMeAsync(
        HttpContext context,
        IUserStore store,
        [FromServices] IOptions<GatewayOptions> options,
        [FromServices] IBackendRegistry backends,
        CancellationToken cancellationToken)
    {
        var user = await ResolveLiveTvUserAsync(context, store, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var livePauseSeconds = LivePauseSecondsFor(options.Value, backends, user.BackendId);
        return await BackfillAndRespondAsync(context, store, user, livePauseSeconds, cancellationToken);
    }

    private static async Task<IResult> GetChannelsAsync(
        HttpContext context,
        [FromServices] IUserStore store,
        [FromServices] IChannelCatalog catalog,
        [FromServices] IChannelLayoutProjection layoutProjection,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        CancellationToken cancellationToken)
    {
        var user = await ResolveLiveTvUserAsync(context, store, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var rawSnapshot = await catalog.GetSnapshotAsync(user.BackendId, cancellationToken);
        if (rawSnapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        var projectedSnapshot = layoutProjection.Project(rawSnapshot);
        var filtered = await providerCatalogFilter.FilterAsync(user, projectedSnapshot, cancellationToken);
        if (!filtered.IsAvailable)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        var snapshot = filtered.Snapshot!;

        var etagHeader = $"\"{snapshot.ETag}\"";
        context.Response.Headers.ETag = etagHeader;
        context.Response.Headers.CacheControl = "private, no-cache";

        if (MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, snapshot.ETag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Ok(new ChannelsResponse(
            snapshot.ETag,
            snapshot.Groups.Select(static g => new ChannelGroupDto(g.Id, g.Name, g.Order, g.ChannelCount, g.SportsOnly)).ToList(),
            snapshot.Channels.Select(static c => new ChannelDto(c.Id, c.Number, c.Name, c.TvgId, c.GroupId, c.LogoUrl)).ToList(),
            snapshot.Stale));
    }

    private static async Task<IResult> IssueStreamAsync(
        int channelId,
        HttpContext context,
        [FromServices] IUserStore store,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IChannelCatalog catalog,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] HlsRelay hlsRelay,
        [FromServices] IBackendRegistry backends,
        [FromServices] IOptions<GatewayOptions> options,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken,
        [FromServices] IProviderChannelResolver? providerResolver = null,
        [FromQuery] string? variant = null,
        [FromQuery] string? format = null)
    {
        var user = await ResolveLiveTvUserAsync(context, store, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        if (channelId <= 0)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var account = await accounts.FindAsync(user.SiloUserId, cancellationToken);
        if (account is null || !account.Enabled)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var snapshot = await catalog.GetSnapshotAsync(account.BackendId, cancellationToken);
        if (snapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        if (!snapshot.TryGetChannel(channelId, out _))
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.NotFound);
        }

        // Re-check account after catalog lookup so a concurrent backend switch or disable
        // cannot mint a token whose channel was only validated against the old backend.
        var confirmedAccount = await accounts.FindAsync(user.SiloUserId, cancellationToken);
        if (confirmedAccount is null || !confirmedAccount.Enabled)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        if (!string.Equals(confirmedAccount.BackendId, account.BackendId, StringComparison.Ordinal))
        {
            var switchedSnapshot = await catalog.GetSnapshotAsync(confirmedAccount.BackendId, cancellationToken);
            if (switchedSnapshot is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.CatalogUnavailable);
            }

            if (!switchedSnapshot.TryGetChannel(channelId, out _))
            {
                return GatewayProblem.Result(
                    StatusCodes.Status404NotFound,
                    GatewayProblemCodes.NotFound);
            }
        }

        if (confirmedAccount.EffectiveProviderList is { } effectiveList)
        {
            var resolution = providerResolver is null
                ? ProviderChannelResolution.Denied
                : await providerResolver.ResolveFreshAsync(
                    confirmedAccount.BackendId,
                    effectiveList,
                    channelId,
                    cancellationToken);
            if (resolution.IsTemporarilyUnavailable)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.CatalogUnavailable);
            }

            if (!resolution.IsAllowed)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status404NotFound,
                    GatewayProblemCodes.NotFound);
            }
        }

        // HLS is for devices that cannot play a progressive stream, chiefly a Cast receiver, which
        // cannot refresh a URL either: the session token lasts hours and the player re-presents it.
        var hls = string.Equals(format, "hls", StringComparison.Ordinal);

        var bodyResult = await TryReadStreamIssuanceRequestAsync(context, cancellationToken);
        if (!bodyResult.Valid)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.ReplacesInvalid);
        }

        StreamToken? replacedClaims = null;
        if (bodyResult.HasReplaces)
        {
            if (!hls || LivePauseSecondsFor(options.Value, backends, confirmedAccount.BackendId) <= 0)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.ReplacesInvalid);
            }

            var replaceValidation = tokenCodec.ValidateIgnoringExpiry(bodyResult.Replaces);
            if (!replaceValidation.IsValid
                || replaceValidation.Token is not { IsHls: false } candidate
                || !string.Equals(candidate.SiloUserId, confirmedAccount.SiloUserId, StringComparison.Ordinal)
                || candidate.ChannelId != channelId
                || !string.Equals(candidate.BackendId, confirmedAccount.BackendId, StringComparison.Ordinal)
                || candidate.RevocationEpoch != confirmedAccount.RevocationEpoch)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.ReplacesInvalid);
            }

            replacedClaims = candidate;
        }

        // A hand-over keeps the replaced stream's variant regardless of the query string.
        // Otherwise a variant is honoured only when this backend maps it to an Output Profile
        // and its matching transcode cap (video or audio) allows any. Anything else (unknown name,
        // unmapped, cap of 0) is answered with the source stream and says so in the response,
        // so a client never assumes a transcode it will not get.
        var resolvedVariant = StreamVariants.Source;
        if (replacedClaims is not null)
        {
            resolvedVariant = replacedClaims.Variant;
        }
        else if (variant is not null && StreamVariants.IsKnown(variant))
        {
            var transcodeKind = StreamVariants.TranscodeKindFor(variant);
            var capAllows = transcodeKind switch
            {
                StreamTranscodeKind.Video => options.Value.MaxTranscodes > 0,
                StreamTranscodeKind.Audio => options.Value.MaxAudioTranscodes > 0,
                _ => false,
            };
            if (capAllows
                && backends.Find(confirmedAccount.BackendId)?.OutputProfiles?.ContainsKey(variant) == true)
            {
                resolvedVariant = variant;
            }
        }

        var now = clock.GetUtcNow();
        var expiresAt = now.AddSeconds(hls ? StreamTokenCodec.HlsLifetimeSeconds : StreamTokenCodec.LifetimeSeconds);
        var token = tokenCodec.Issue(new StreamToken(
            confirmedAccount.SiloUserId,
            confirmedAccount.BackendId,
            channelId,
            confirmedAccount.RevocationEpoch,
            expiresAt.ToUnixTimeSeconds(),
            resolvedVariant,
            hls));

        if (replacedClaims is not null)
        {
            hlsRelay.RegisterHandover(token, bodyResult.Replaces!);
        }

        var streamBase = options.Value.StreamBaseUrl?.TrimEnd('/')
            ?? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}";
        var url = hls ? $"{streamBase}/hls/{token}/index.m3u8" : $"{streamBase}/stream/{token}.ts";

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new StreamIssuanceResponse(url, expiresAt, resolvedVariant));
    }

    private static async Task<IResult> RelayStreamAsync(
        string token,
        HttpContext context,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] StreamRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken,
        [FromServices] IProviderChannelResolver? providerResolver = null)
    {
        var validation = tokenCodec.Validate(token, clock.GetUtcNow().ToUnixTimeSeconds());
        if (!validation.IsValid || validation.Token is not { } claims || claims.IsHls)
        {
            return GatewayProblem.Result(
                StatusCodes.Status401Unauthorized,
                SiloAuthFailureCodes.InvalidCredential);
        }

        var account = await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (!IsAccountAuthorizedForToken(account, claims))
        {
            return GatewayProblem.Result(
                StatusCodes.Status401Unauthorized,
                SiloAuthFailureCodes.InvalidCredential);
        }

        var currentAccount = account!;
        var tokenKey = ActiveStreamRegistry.ComputeTokenKey(token);
        var lastChangeWasGroup = false;
        const int MaxRegistrationAttempts = 3;

        for (var attempt = 0; attempt < MaxRegistrationAttempts; attempt++)
        {
            var registrationResult = activeStreams.TryRegister(
                currentAccount.SiloUserId,
                currentAccount.StreamLimit,
                dispatcharrRecordingId: null,
                transcodeKind: StreamVariants.TranscodeKindFor(claims.Variant),
                groupId: currentAccount.GroupId,
                groupStreamLimit: currentAccount.GroupLimit,
                tokenKey: tokenKey);
            if (registrationResult.Status != StreamRegistrationStatus.Registered
                || registrationResult.Registration is null)
            {
                var reason = registrationResult.Status switch
                {
                    StreamRegistrationStatus.UserLimitReached => StreamRelayError.UserLimitReached,
                    StreamRegistrationStatus.GroupLimitReached => StreamRelayError.GroupLimitReached,
                    StreamRegistrationStatus.TranscodeLimitReached => StreamRelayError.TranscodeLimitReached,
                    StreamRegistrationStatus.AudioTranscodeLimitReached => StreamRelayError.AudioTranscodeLimitReached,
                    _ => StreamRelayError.GlobalLimitReached,
                };
                await StreamRelay.WriteJsonAsync(
                    context,
                    StatusCodes.Status429TooManyRequests,
                    new StreamRelayError(reason));
                return Results.Empty;
            }

            await using (registrationResult.Registration)
            {
                // Post-registration validation closes the race between account read and
                // TryRegister: if an admin disabled/switched/held the user or changed their
                // group membership/limits before registration entered the registry, this read
                // observes the committed state; if after, CancelUser already cancelled or will
                // cancel this registration.
                var confirmedAccount = await accounts.FindAsync(claims.SiloUserId, cancellationToken);
                if (!IsAccountAuthorizedForToken(confirmedAccount, claims)
                    || registrationResult.Registration.IsCancellationRequested)
                {
                    return GatewayProblem.Result(
                        StatusCodes.Status401Unauthorized,
                        SiloAuthFailureCodes.InvalidCredential);
                }

                if (HasSameEnforcementLimits(currentAccount, confirmedAccount!))
                {
                    int upstreamChannelId;
                    if (confirmedAccount!.EffectiveProviderList is { } effectiveList)
                    {
                        ProviderChannelResolution resolution;
                        if (providerResolver is null)
                        {
                            resolution = ProviderChannelResolution.Denied;
                        }
                        else
                        {
                            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(
                                cancellationToken,
                                registrationResult.Registration.CancellationToken);
                            try
                            {
                                resolution = await providerResolver.ResolveFreshAsync(
                                    confirmedAccount.BackendId,
                                    effectiveList,
                                    claims.ChannelId,
                                    resolveCts.Token);
                            }
                            catch (OperationCanceledException) when (registrationResult.Registration.IsCancellationRequested)
                            {
                                return GatewayProblem.Result(
                                    StatusCodes.Status401Unauthorized,
                                    SiloAuthFailureCodes.InvalidCredential);
                            }
                        }

                        if (registrationResult.Registration.IsCancellationRequested)
                        {
                            return GatewayProblem.Result(
                                StatusCodes.Status401Unauthorized,
                                SiloAuthFailureCodes.InvalidCredential);
                        }

                        if (!resolution.IsAllowed || resolution.UpstreamChannelId is not int resolvedId)
                        {
                            await StreamRelay.WriteJsonAsync(
                                context,
                                StatusCodes.Status503ServiceUnavailable,
                                new StreamRelayError(StreamRelayError.BackendUnavailable));
                            return Results.Empty;
                        }

                        upstreamChannelId = resolvedId;
                    }
                    else
                    {
                        upstreamChannelId = claims.ChannelId;
                    }

                    activeStreams.SetResolvedChannel(
                        registrationResult.Registration,
                        confirmedAccount.BackendId,
                        claims.ChannelId,
                        upstreamChannelId);

                    await relay.RelayAsync(
                        context,
                        claims,
                        confirmedAccount,
                        registrationResult.Registration,
                        upstreamChannelId);
                    return Results.Empty;
                }

                // Group membership or stream limits changed concurrently before TryRegister
                // entered the registry: release this slot and retry under the committed limits.
                lastChangeWasGroup = !string.Equals(currentAccount.GroupId, confirmedAccount!.GroupId, StringComparison.Ordinal)
                    || currentAccount.GroupLimit != confirmedAccount.GroupLimit;
                currentAccount = confirmedAccount;
            }
        }

        await StreamRelay.WriteJsonAsync(
            context,
            StatusCodes.Status429TooManyRequests,
            new StreamRelayError(lastChangeWasGroup
                ? StreamRelayError.GroupLimitReached
                : StreamRelayError.UserLimitReached));
        return Results.Empty;
    }

    private static async Task<IResult> RelayHlsPlaylistAsync(
        string token,
        HttpContext context,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] HlsRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var claims = ValidateHlsToken(tokenCodec, token, clock);
        var account = claims is null ? null : await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (claims is null || !IsAccountAuthorizedForToken(account, claims))
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        await relay.RelayPlaylistAsync(context, token, claims, account!);
        return Results.Empty;
    }

    private static async Task<IResult> RelayHlsSegmentAsync(
        string token,
        int sequence,
        HttpContext context,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] HlsRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var claims = ValidateHlsToken(tokenCodec, token, clock);
        var account = claims is null ? null : await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (claims is null || !IsAccountAuthorizedForToken(account, claims) || sequence < 0)
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        await relay.RelaySegmentAsync(context, token, claims, sequence);
        return Results.Empty;
    }

    private static async Task<IResult> PauseHlsSessionAsync(
        string token,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] HlsRelay relay,
        [FromServices] IOptions<GatewayOptions> options,
        [FromServices] IBackendRegistry backends,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var claims = ValidateHlsToken(tokenCodec, token, clock);
        if (options.Value.LivePauseSeconds <= 0
            || (claims is not null && LivePauseSecondsFor(options.Value, backends, claims.BackendId) <= 0))
        {
            return Results.NotFound();
        }

        var account = claims is null ? null : await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (claims is null || !IsAccountAuthorizedForToken(account, claims))
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        return relay.PauseSession(token) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> ResumeHlsSessionAsync(
        string token,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] HlsRelay relay,
        [FromServices] IOptions<GatewayOptions> options,
        [FromServices] IBackendRegistry backends,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var claims = ValidateHlsToken(tokenCodec, token, clock);
        if (options.Value.LivePauseSeconds <= 0
            || (claims is not null && LivePauseSecondsFor(options.Value, backends, claims.BackendId) <= 0))
        {
            return Results.NotFound();
        }

        var account = claims is null ? null : await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (claims is null || !IsAccountAuthorizedForToken(account, claims))
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        return relay.ResumeSession(token) ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> EndHlsSessionAsync(
        string token,
        [FromServices] StreamTokenCodec tokenCodec,
        [FromServices] HlsRelay relay,
        [FromServices] TimeProvider clock,
        [FromQuery(Name = "return")] string? returnSlot = null)
    {
        if (ValidateHlsToken(tokenCodec, token, clock) is null)
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        // return=1 gives the slot back to a replaced .ts stream that is still running, for a pause
        // that failed before the app switched to the HLS session.
        await relay.EndSessionAsync(token, returnSlot: string.Equals(returnSlot, "1", StringComparison.Ordinal));
        return Results.NoContent();
    }

    private static async Task<(bool Valid, bool HasReplaces, string? Replaces)> TryReadStreamIssuanceRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        const int MaxBodyBytes = 4096;
        if (context.Request.ContentLength == 0)
        {
            return (true, false, null);
        }

        if (context.Request.ContentLength > MaxBodyBytes)
        {
            return (false, true, null);
        }

        var buffer = new byte[MaxBodyBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await context.Request.Body.ReadAsync(
                buffer.AsMemory(total, buffer.Length - total),
                cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        if (total == 0)
        {
            return (true, false, null);
        }

        if (total > MaxBodyBytes)
        {
            return (false, true, null);
        }

        var text = Encoding.UTF8.GetString(buffer, 0, total);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (true, false, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (false, true, null);
            }

            if (!doc.RootElement.TryGetProperty("replaces", out var prop)
                || prop.ValueKind == JsonValueKind.Null)
            {
                return (true, false, null);
            }

            if (prop.ValueKind != JsonValueKind.String)
            {
                return (false, true, null);
            }

            var value = prop.GetString();
            return string.IsNullOrWhiteSpace(value)
                ? (false, true, null)
                : (true, true, value);
        }
        catch (JsonException)
        {
            return (false, true, null);
        }
    }

    private static StreamToken? ValidateHlsToken(StreamTokenCodec tokenCodec, string token, TimeProvider clock)
    {
        var validation = tokenCodec.Validate(token, clock.GetUtcNow().ToUnixTimeSeconds());
        return validation.IsValid && validation.Token is { IsHls: true } claims ? claims : null;
    }

    private static bool IsAccountAuthorizedForToken(StreamAccount? account, StreamToken claims) =>
        account is not null
        && account.Enabled
        && string.Equals(account.BackendId, claims.BackendId, StringComparison.Ordinal)
        && account.RevocationEpoch == claims.RevocationEpoch;

    private static bool HasSameEnforcementLimits(StreamAccount initial, StreamAccount confirmed) =>
        string.Equals(initial.GroupId, confirmed.GroupId, StringComparison.Ordinal)
        && initial.GroupLimit == confirmed.GroupLimit
        && initial.StreamLimit == confirmed.StreamLimit;

    private static async Task<IResult> GetLogoAsync(
        string backendId,
        int logoId,
        HttpContext context,
        [FromServices] IBackendRegistry backendRegistry,
        [FromServices] ILogoCache logoCache,
        [FromServices] IOptions<ChannelCatalogOptions> catalogOptions,
        CancellationToken cancellationToken)
    {
        if (logoId <= 0)
        {
            return Results.NotFound();
        }

        var backend = backendRegistry.Find(backendId);
        if (backend is null)
        {
            return Results.NotFound();
        }

        var result = await logoCache.GetLogoAsync(backend, logoId, cancellationToken);
        switch (result.Status)
        {
            case LogoFetchStatus.Found when result.Content is not null && result.ContentType is not null:
                context.Response.Headers.CacheControl = $"public, max-age={catalogOptions.Value.LogoMaxAgeSeconds}";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.Bytes(result.Content, result.ContentType);

            case LogoFetchStatus.NotFound:
                context.Response.Headers.CacheControl = "no-store";
                return Results.NotFound();

            default:
                context.Response.Headers.CacheControl = "no-store";
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.BackendUnavailable);
        }
    }

    internal static async Task<LiveTvUser?> ResolveLiveTvUserAsync(
        HttpContext context,
        IUserStore store,
        CancellationToken cancellationToken)
    {
        if (context.Items.TryGetValue(SiloAuthDefaults.LiveTvUserItemKey, out var cached)
            && cached is LiveTvUser cachedUser)
        {
            return cachedUser;
        }

        var siloUserId = context.User.FindFirst(SiloClaims.UserId)?.Value;
        var user = siloUserId is null
            ? null
            : await store.FindAsync(siloUserId, cancellationToken);

        return user is { Enabled: true } ? user : null;
    }

    internal static bool MatchesIfNoneMatch(StringValues headerValues, string currentETag)
    {
        foreach (var rawHeader in headerValues)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            foreach (var rawTag in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawTag == "*")
                {
                    return true;
                }

                var tag = rawTag;
                if (tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
                {
                    tag = tag[2..].TrimStart();
                }

                if (tag.Length >= 2 && tag[0] == '"' && tag[^1] == '"')
                {
                    tag = tag[1..^1];
                }

                if (string.Equals(tag, currentETag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The pause length offered on one backend: 0 unless its entry says it holds the history (<c>livePause</c>).</summary>
    private static int LivePauseSecondsFor(GatewayOptions options, IBackendRegistry backends, string backendId) =>
        backends.Find(backendId) is { LivePause: true } ? options.LivePauseSeconds : 0;

    private static async Task<IResult> BackfillAndRespondAsync(
        HttpContext context,
        IUserStore store,
        LiveTvUser user,
        int livePauseSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(user.Username) && store is IUserUsernameBackfill backfill)
        {
            var siloUsername = context.User.FindFirst(SiloClaims.Username)?.Value;
            if (!string.IsNullOrWhiteSpace(siloUsername))
            {
                await backfill.BackfillUsernameAsync(user.SiloUserId, siloUsername, cancellationToken);
                user = user with { Username = siloUsername.Trim() };
                context.Items[SiloAuthDefaults.LiveTvUserItemKey] = user;
            }
        }

        return Me(user, livePauseSeconds);
    }

    private static IResult Me(LiveTvUser user, int livePauseSeconds)
    {
        var groupStreamLimit = user.GroupId is not null ? user.GroupLimit : null;
        var effectiveStreamLimit = groupStreamLimit is int groupLimit
            ? Math.Min(user.StreamLimit, groupLimit)
            : user.StreamLimit;
        var livePauseEnabled = livePauseSeconds > 0;
        return Results.Ok(new MeResponse(
            user.Enabled,
            user.BackendId,
            effectiveStreamLimit,
            livePauseEnabled ? GatewayFeatures.AllWithLivePause : GatewayFeatures.All,
            groupStreamLimit,
            livePauseEnabled ? livePauseSeconds : null));
    }
}

public sealed record HealthResponse(string Status, int GuideParseErrors = 0);

public sealed record GatewayInfoResponse(
    string Version,
    IReadOnlyList<string> Features,
    string SourceUrl,
    string? LanBaseUrl,
    string StreamBaseUrl);

public sealed record MeResponse(
    bool Enabled,
    string BackendId,
    int StreamLimit,
    IReadOnlyList<string> Features,
    int? GroupStreamLimit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? LivePauseSeconds = null);

public sealed record SearchProgrammeHitDto(
    int ChannelId,
    GuideProgrammeDto Programme);

public sealed record SearchResponse(
    IReadOnlyList<ChannelDto> Channels,
    IReadOnlyList<SearchProgrammeHitDto> Programmes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Stale = false);

public sealed record StreamIssuanceResponse(
    string Url,
    DateTimeOffset ExpiresAt,
    string Variant = StreamVariants.Source);

internal static class GatewayFeatures
{
    public const string ChannelsGroupLayout = "channels.groupLayout";
    public const string LivePause = "live.pause";
    public const string DvrPadding = "dvr.padding";
    public const string DvrStop = "dvr.stop";

    /// <summary>
    /// Capabilities the gateway currently implements. Later task batches append to this
    /// list as auth, channels, guide, sports, streams and DVR endpoints land.
    /// </summary>
    public static readonly string[] All = ["channels", "guide", "search", "sync", "streams", "sports", SportsTeamChannels, SportsTeams, "dvr", "dvr_aac", DvrPadding, DvrStop, "stream_variants", "stream_hls", ChannelsGroupLayout];

    // Feature flag constants. Only add to All when each track is complete.
    public const string SportsTeamChannels = "sports.teamChannels";
    public const string SportsTeams = "sports.teams";

    /// <summary>
    /// <see cref="All"/> plus the development-only fixture flag, so a client can tell a captured
    /// dataset from live data.
    /// </summary>
    public static readonly string[] AllWithFixtureMode = [.. All, SportsFixtureMode.FeatureName];

    /// <summary>For a caller whose backend can hold a pause. Only <c>/me</c> knows the backend.</summary>
    public static readonly string[] AllWithLivePause = [.. All, LivePause];
}

internal static class GatewayVersion
{
    public static string Value { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var informational = typeof(GatewayVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(informational))
        {
            return "0.0.0";
        }

        var metadataStart = informational.IndexOf('+', StringComparison.Ordinal);
        return metadataStart < 0 ? informational : informational[..metadataStart];
    }
}
