// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Dvr;

public enum DvrOperationStatus
{
    Ok,
    Created,
    InvalidRequest,
    NotFound,
    Forbidden,
    LimitReached,
    Conflict,
    CatalogUnavailable,
    BackendUnavailable,
}

public sealed record DvrResult<T>(DvrOperationStatus Status, T? Value)
{
    public static DvrResult<T> Ok(T value) => new(DvrOperationStatus.Ok, value);
    public static DvrResult<T> Created(T value) => new(DvrOperationStatus.Created, value);
    public static DvrResult<T> Fail(DvrOperationStatus status) => new(status, default);
}

/// <summary>
/// Coordinates per-user DVR recording listing, creation, deletion, and play-token issuance.
/// All Dispatcharr calls use the backend admin API key; ownership, the 50-recording cap,
/// and own-overlap detection are enforced per <c>silo_user_id</c>.
/// <para>
/// Dispatcharr's background recording capture stays uncounted against stream and group
/// limits on purpose; only client playback relays consume stream slots.
/// </para>
/// </summary>
public sealed class DvrService(
    IRecordingOwnerStore ownerStore,
    IDispatcharrClient dispatcharrClient,
    IBackendRegistry backendRegistry,
    IChannelCatalog catalog,
    IGuideIndex guideIndex,
    IStreamAccountDirectory accounts,
    RecordingTokenCodec tokenCodec,
    IOptions<DvrOptions> options,
    TimeProvider clock,
    ILogger<DvrService> logger,
    ActiveStreamRegistry? activeStreams = null)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new(StringComparer.Ordinal);

    public async Task<DvrResult<IReadOnlyList<RecordingDto>>> ListAsync(
        LiveTvUser user,
        CancellationToken cancellationToken)
    {
        var backend = backendRegistry.Find(user.BackendId);
        if (backend is null)
        {
            return DvrResult<IReadOnlyList<RecordingDto>>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        var ownedRows = await ownerStore.ListUserRecordingsAsync(user.SiloUserId, user.BackendId, cancellationToken);
        if (ownedRows.Count == 0)
        {
            return DvrResult<IReadOnlyList<RecordingDto>>.Ok([]);
        }

        IReadOnlyList<DispatcharrRecording> backendRecordings;
        try
        {
            backendRecordings = await dispatcharrClient.ListRecordingsAsync(backend, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Failed to list Dispatcharr recordings for backend {BackendId}: {ErrorType}",
                backend.Id,
                ex.GetType().Name);
            return DvrResult<IReadOnlyList<RecordingDto>>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        var ownedById = ownedRows.ToDictionary(static r => r.DispatcharrRecordingId);
        var catalogSnapshot = catalog.GetSnapshot(user.BackendId);
        var now = clock.GetUtcNow();

        var dtos = new List<RecordingDto>(ownedRows.Count);
        foreach (var rec in backendRecordings)
        {
            if (!ownedById.TryGetValue(rec.Id, out var owner))
            {
                continue;
            }

            dtos.Add(ToDto(owner.RecordingKey, rec, catalogSnapshot, now));
        }

        dtos.Sort(static (left, right) => right.Start.CompareTo(left.Start));
        return DvrResult<IReadOnlyList<RecordingDto>>.Ok(dtos);
    }

    public async Task<DvrResult<RecordingDto>> CreateAsync(
        LiveTvUser user,
        CreateRecordingRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ChannelId <= 0)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.InvalidRequest);
        }

        var backend = backendRegistry.Find(user.BackendId);
        if (backend is null)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        var catalogSnapshot = await catalog.GetSnapshotAsync(user.BackendId, cancellationToken);
        if (catalogSnapshot is null)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.CatalogUnavailable);
        }

        if (!catalogSnapshot.TryGetChannel(request.ChannelId, out _))
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
        }

        var now = clock.GetUtcNow();
        var windowResult = await TryResolveWindowAsync(user.BackendId, request, now, cancellationToken);
        if (windowResult.Status != DvrOperationStatus.Ok || windowResult.Value is not { } window)
        {
            return DvrResult<RecordingDto>.Fail(windowResult.Status);
        }

        var effectiveStart = window.Start < now ? now : window.Start;
        var effectiveEnd = window.End;
        if (effectiveEnd <= now
            || effectiveEnd <= effectiveStart
            || (effectiveEnd - effectiveStart) > options.Value.MaxRecordingDuration)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.InvalidRequest);
        }

        var userLock = _userLocks.GetOrAdd(user.SiloUserId, static _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var ownedRows = await ownerStore.ListUserRecordingsAsync(user.SiloUserId, user.BackendId, cancellationToken);

            IReadOnlyList<DispatcharrRecording> backendRecordings;
            try
            {
                backendRecordings = await dispatcharrClient.ListRecordingsAsync(backend, cancellationToken);
            }
            catch (DispatcharrClientException ex)
            {
                logger.LogWarning(
                    "Failed to list recordings before create for backend {BackendId}: {ErrorType}",
                    backend.Id,
                    ex.GetType().Name);
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
            }

            var ownedIds = ownedRows.Select(static r => r.DispatcharrRecordingId).ToHashSet();
            var userRecordings = new List<DispatcharrRecording>(ownedIds.Count);
            foreach (var rec in backendRecordings)
            {
                if (ownedIds.Contains(rec.Id))
                {
                    userRecordings.Add(rec);
                }
            }

            if (userRecordings.Count >= options.Value.MaxRecordingsPerUser)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.LimitReached);
            }

            foreach (var existing in userRecordings)
            {
                var existingStatus = ClassifyStatus(existing, now);
                if (existingStatus is not (RecordingStatuses.Scheduled or RecordingStatuses.InProgress))
                {
                    continue;
                }

                if (existing.StartTime < effectiveEnd && effectiveStart < existing.EndTime)
                {
                    return DvrResult<RecordingDto>.Fail(DvrOperationStatus.Conflict);
                }
            }

            DispatcharrRecording created;
            try
            {
                created = await dispatcharrClient.CreateRecordingAsync(
                    backend,
                    new DispatcharrCreateRecordingRequest(
                        request.ChannelId,
                        effectiveStart,
                        effectiveEnd,
                        window.Title,
                        window.SubTitle,
                        window.Description),
                    cancellationToken);
            }
            catch (DispatcharrClientException ex)
            {
                logger.LogWarning(
                    "Dispatcharr recording create failed on backend {BackendId}: HTTP {StatusCode}",
                    backend.Id,
                    ex.StatusCode);
                return ex.StatusCode == System.Net.HttpStatusCode.BadRequest
                    ? DvrResult<RecordingDto>.Fail(DvrOperationStatus.InvalidRequest)
                    : DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
            }

            var recordingKey = SqliteStore.FormatRecordingKey(backend.Id, created.Id);
            try
            {
                await ownerStore.AddRecordingOwnerAsync(recordingKey, backend.Id, user.SiloUserId, cancellationToken);
            }
            catch
            {
                try
                {
                    await dispatcharrClient.DeleteRecordingAsync(backend, created.Id, CancellationToken.None);
                }
                catch
                {
                    // Best-effort cleanup so an owner-insert failure does not leave an orphan.
                }

                throw;
            }

            return DvrResult<RecordingDto>.Created(ToDto(recordingKey, created, catalogSnapshot, now));
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<DvrOperationStatus> DeleteAsync(
        LiveTvUser user,
        string recordingId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(recordingId))
        {
            return DvrOperationStatus.NotFound;
        }

        var owner = await ownerStore.FindUserRecordingAsync(
            recordingId.Trim(),
            user.SiloUserId,
            user.BackendId,
            cancellationToken);
        if (owner is null)
        {
            return DvrOperationStatus.NotFound;
        }

        var backend = backendRegistry.Find(user.BackendId);
        if (backend is null)
        {
            return DvrOperationStatus.BackendUnavailable;
        }

        try
        {
            await dispatcharrClient.DeleteRecordingAsync(backend, owner.DispatcharrRecordingId, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Dispatcharr recording delete failed on backend {BackendId} for recording {RecordingId}: {ErrorType}",
                backend.Id,
                owner.DispatcharrRecordingId,
                ex.GetType().Name);
            return DvrOperationStatus.BackendUnavailable;
        }

        await ownerStore.DeleteRecordingOwnerAsync(owner.RecordingKey, user.SiloUserId, user.BackendId, cancellationToken);
        activeStreams?.CancelRecording(user.SiloUserId, owner.DispatcharrRecordingId);
        return DvrOperationStatus.Ok;
    }

    public async Task<DvrResult<RecordingPlayResponse>> IssuePlayTokenAsync(
        LiveTvUser user,
        string recordingId,
        string streamBase,
        string? variant,
        CancellationToken cancellationToken)
    {
        // Unlike a live stream there is no backend profile to fall back from, so an unknown
        // variant is refused instead of being answered with the source.
        var resolvedVariant = string.IsNullOrEmpty(variant) ? StreamVariants.Source : variant;
        if (resolvedVariant is not (StreamVariants.Source or StreamVariants.Aac))
        {
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.InvalidRequest);
        }

        if (string.IsNullOrWhiteSpace(recordingId))
        {
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.NotFound);
        }

        var owner = await ownerStore.FindUserRecordingAsync(
            recordingId.Trim(),
            user.SiloUserId,
            user.BackendId,
            cancellationToken);
        if (owner is null)
        {
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.NotFound);
        }

        var account = await accounts.FindAsync(user.SiloUserId, cancellationToken);
        if (account is null || !account.Enabled)
        {
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.Forbidden);
        }

        var backend = backendRegistry.Find(user.BackendId);
        if (backend is null)
        {
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        DispatcharrRecording? recording;
        try
        {
            recording = await dispatcharrClient.GetRecordingAsync(backend, owner.DispatcharrRecordingId, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Dispatcharr recording lookup failed on backend {BackendId} for recording {RecordingId}: {ErrorType}",
                backend.Id,
                owner.DispatcharrRecordingId,
                ex.GetType().Name);
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        if (recording is null)
        {
            return DvrResult<RecordingPlayResponse>.Fail(DvrOperationStatus.NotFound);
        }

        var now = clock.GetUtcNow();
        var expiresAt = now.AddSeconds(RecordingTokenCodec.LifetimeSeconds);
        var token = tokenCodec.Issue(new RecordingToken(
            account.SiloUserId,
            account.BackendId,
            owner.DispatcharrRecordingId,
            account.RevocationEpoch,
            expiresAt.ToUnixTimeSeconds()));

        var status = ClassifyStatus(recording, now);
        var useHls = status == RecordingStatuses.InProgress || (recording.IsHls && !recording.HasFile);
        var useAac = resolvedVariant == StreamVariants.Aac;
        var recordingBase = $"{streamBase.TrimEnd('/')}/rec/{token}{(useAac ? "/aac" : string.Empty)}";
        var url = useHls ? $"{recordingBase}/index.m3u8" : recordingBase;
        var kind = useHls
            ? RecordingPlaybackKinds.Hls
            : useAac ? RecordingPlaybackKinds.Fmp4 : RecordingPlaybackKinds.File;

        return DvrResult<RecordingPlayResponse>.Ok(
            new RecordingPlayResponse(url, token, kind, expiresAt, resolvedVariant));
    }

    private async Task<DvrResult<ResolvedRecordingWindow>> TryResolveWindowAsync(
        string backendId,
        CreateRecordingRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? explicitStart = null;
        DateTimeOffset? explicitEnd = null;

        if (!string.IsNullOrWhiteSpace(request.Start))
        {
            if (!GatewayEndpoints.TryParseIsoUtc(request.Start, out var parsedStart))
            {
                return DvrResult<ResolvedRecordingWindow>.Fail(DvrOperationStatus.InvalidRequest);
            }

            explicitStart = parsedStart.ToUniversalTime();
        }

        if (!string.IsNullOrWhiteSpace(request.End))
        {
            if (!GatewayEndpoints.TryParseIsoUtc(request.End, out var parsedEnd))
            {
                return DvrResult<ResolvedRecordingWindow>.Fail(DvrOperationStatus.InvalidRequest);
            }

            explicitEnd = parsedEnd.ToUniversalTime();
        }

        if (!string.IsNullOrWhiteSpace(request.ProgrammeId))
        {
            var guideSnapshot = await guideIndex.GetSnapshotAsync(backendId, cancellationToken);
            if (guideSnapshot is null)
            {
                return DvrResult<ResolvedRecordingWindow>.Fail(DvrOperationStatus.NotFound);
            }

            var programmes = guideSnapshot.GetChannelProgrammes(
                request.ChannelId,
                now.AddHours(-6),
                now.AddDays(7));
            var matched = programmes.FirstOrDefault(
                p => string.Equals(p.Id, request.ProgrammeId.Trim(), StringComparison.Ordinal));
            if (matched is null)
            {
                return DvrResult<ResolvedRecordingWindow>.Fail(DvrOperationStatus.NotFound);
            }

            var title = !string.IsNullOrWhiteSpace(request.Title) ? request.Title.Trim() : matched.Title;
            return DvrResult<ResolvedRecordingWindow>.Ok(new ResolvedRecordingWindow(
                explicitStart ?? matched.Start.ToUniversalTime(),
                explicitEnd ?? matched.End.ToUniversalTime(),
                title,
                matched.SubTitle,
                matched.Description));
        }

        if (!explicitStart.HasValue || !explicitEnd.HasValue)
        {
            return DvrResult<ResolvedRecordingWindow>.Fail(DvrOperationStatus.InvalidRequest);
        }

        var manualTitle = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        return DvrResult<ResolvedRecordingWindow>.Ok(new ResolvedRecordingWindow(
            explicitStart.Value,
            explicitEnd.Value,
            manualTitle,
            SubTitle: null,
            Description: null));
    }

    internal static RecordingDto ToDto(
        string recordingKey,
        DispatcharrRecording recording,
        ChannelCatalogSnapshot? catalogSnapshot,
        DateTimeOffset now)
    {
        string? channelName = null;
        if (catalogSnapshot is not null && catalogSnapshot.TryGetChannel(recording.ChannelId, out var channel) && channel is not null)
        {
            channelName = channel.Name;
        }

        var status = ClassifyStatus(recording, now);
        var playable = status is RecordingStatuses.InProgress or RecordingStatuses.Completed
            || (status == RecordingStatuses.Stopped && (recording.HasFile || recording.IsHls));

        return new RecordingDto(
            recordingKey,
            recording.ChannelId,
            channelName,
            recording.StartTime,
            recording.EndTime,
            status,
            recording.Title,
            recording.SubTitle,
            recording.Description,
            playable);
    }

    internal static string ClassifyStatus(DispatcharrRecording recording, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(recording.Status))
        {
            switch (recording.Status.Trim().ToLowerInvariant())
            {
                case "recording" or "in_progress":
                    return RecordingStatuses.InProgress;
                case "completed":
                    return RecordingStatuses.Completed;
                case "stopped":
                    return RecordingStatuses.Stopped;
                case "failed" or "interrupted":
                    return RecordingStatuses.Failed;
                case "scheduled" or "pending":
                    return RecordingStatuses.Scheduled;
            }
        }

        if (recording.IsHls && !recording.HasFile)
        {
            return RecordingStatuses.InProgress;
        }

        if (recording.HasFile)
        {
            return RecordingStatuses.Completed;
        }

        if (recording.StartTime <= now && recording.EndTime > now)
        {
            return RecordingStatuses.InProgress;
        }

        return recording.EndTime <= now
            ? RecordingStatuses.Completed
            : RecordingStatuses.Scheduled;
    }

    private sealed record ResolvedRecordingWindow(
        DateTimeOffset Start,
        DateTimeOffset End,
        string? Title,
        string? SubTitle,
        string? Description);
}
