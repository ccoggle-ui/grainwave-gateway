// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Providers;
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
    NotActive,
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
    IUserStore userStore,
    IStreamAccountDirectory accounts,
    UserAdminLockProvider userLocks,
    IProviderChannelResolver providerResolver,
    RecordingTokenCodec tokenCodec,
    IOptions<DvrOptions> options,
    TimeProvider clock,
    ILogger<DvrService> logger,
    ActiveStreamRegistry? activeStreams = null,
    IGatewayStore? gatewayStore = null) : IProviderListRecordingCheck
{
    private const int MaxPaddingMinutes = 60;
    internal static readonly TimeSpan CancelLeadTime = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MissingCopyCancelLeadTime = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan MinPatchLeadTime = TimeSpan.FromSeconds(30);

    // A list change must leave the reconciler time for a failed move and another try.
    internal static readonly TimeSpan ListChangeLeadTime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan MissingCopyLeadTime = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan RetryLeadTime = TimeSpan.FromMinutes(15);
    internal const string ProviderCancelAuditActor = "system";
    internal const string ProviderCancelAuditAction = "recording.provider_cancelled";

    private readonly ConcurrentDictionary<string, byte> _loggedInProgressMismatches = new(StringComparer.Ordinal);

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

            dtos.Add(ToDto(owner, rec, catalogSnapshot, now));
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

        var padStartMinutes = request.PadStartMinutes ?? 0;
        var padEndMinutes = request.PadEndMinutes ?? 0;
        if (padStartMinutes < 0 || padStartMinutes > MaxPaddingMinutes
            || padEndMinutes < 0 || padEndMinutes > MaxPaddingMinutes)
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

        var initialNow = clock.GetUtcNow();
        var windowResult = await TryResolveWindowAsync(user.BackendId, request, initialNow, cancellationToken);
        if (windowResult.Status != DvrOperationStatus.Ok || windowResult.Value is not { } window)
        {
            return DvrResult<RecordingDto>.Fail(windowResult.Status);
        }

        var programmeStart = FloorToSecond(window.Start);
        var programmeEnd = FloorToSecond(window.End);
        var preLockNow = FloorToSecond(initialNow);
        if (!IsValidWindow(
                programmeStart,
                programmeEnd,
                padStartMinutes,
                padEndMinutes,
                preLockNow,
                options.Value.MaxRecordingDuration))
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.InvalidRequest);
        }

        await using var userLock = await userLocks.AcquireAsync(user.SiloUserId, cancellationToken);

        // Re-read the user under the shared admin lock so a concurrent provider list or
        // backend change cannot slip between auth resolution and recording creation.
        var currentUser = await userStore.FindAsync(user.SiloUserId, cancellationToken);
        if (currentUser is null || !currentUser.Enabled)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.Forbidden);
        }

        var currentBackend = backend;
        var currentCatalogSnapshot = catalogSnapshot;
        var currentWindow = window;
        var currentProgrammeStart = programmeStart;
        var currentProgrammeEnd = programmeEnd;

        if (!string.Equals(currentUser.BackendId, user.BackendId, StringComparison.Ordinal))
        {
            currentBackend = backendRegistry.Find(currentUser.BackendId);
            if (currentBackend is null)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
            }

            currentCatalogSnapshot = await catalog.GetSnapshotAsync(currentUser.BackendId, cancellationToken);
            if (currentCatalogSnapshot is null)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.CatalogUnavailable);
            }

            if (!currentCatalogSnapshot.TryGetChannel(request.ChannelId, out _))
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
            }

            if (!string.IsNullOrWhiteSpace(request.ProgrammeId))
            {
                var reWindowResult = await TryResolveWindowAsync(
                    currentUser.BackendId,
                    request,
                    clock.GetUtcNow(),
                    cancellationToken);
                if (reWindowResult.Status != DvrOperationStatus.Ok || reWindowResult.Value is not { } reWindow)
                {
                    return DvrResult<RecordingDto>.Fail(reWindowResult.Status);
                }

                currentWindow = reWindow;
                currentProgrammeStart = FloorToSecond(reWindow.Start);
                currentProgrammeEnd = FloorToSecond(reWindow.End);
            }
        }

        var now = FloorToSecond(clock.GetUtcNow());
        if (!IsValidWindow(
                currentProgrammeStart,
                currentProgrammeEnd,
                padStartMinutes,
                padEndMinutes,
                now,
                options.Value.MaxRecordingDuration))
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.InvalidRequest);
        }

        var upstreamChannelId = request.ChannelId;
        if (currentUser.EffectiveProviderList is { } effectiveList)
        {
            var resolution = await providerResolver.ResolveFreshAsync(
                currentBackend.Id,
                effectiveList,
                request.ChannelId,
                cancellationToken);
            if (resolution.Status == ProviderResolutionStatus.TemporarilyUnavailable)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
            }

            if (resolution.Status != ProviderResolutionStatus.Allowed
                || resolution.UpstreamChannelId is not { } resolvedChannelId
                || resolvedChannelId <= 0)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
            }

            upstreamChannelId = resolvedChannelId;
        }

        var ownedRows = await ownerStore.ListUserRecordingsAsync(
            currentUser.SiloUserId,
            currentBackend.Id,
            cancellationToken);

        IReadOnlyList<DispatcharrRecording> backendRecordings;
        try
        {
            backendRecordings = await dispatcharrClient.ListRecordingsAsync(currentBackend, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Failed to list recordings before create for backend {BackendId}: {ErrorType}",
                currentBackend.Id,
                ex.GetType().Name);
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        var ownedById = ownedRows.ToDictionary(static r => r.DispatcharrRecordingId);
        var userRecordings = new List<DispatcharrRecording>(ownedById.Count);
        foreach (var rec in backendRecordings)
        {
            if (ownedById.ContainsKey(rec.Id))
            {
                userRecordings.Add(rec);
            }
        }

        if (userRecordings.Count >= options.Value.MaxRecordingsPerUser)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.LimitReached);
        }

        var neighbours = new List<ExistingRecordingWindow>();
        foreach (var existing in userRecordings)
        {
            var existingStatus = ClassifyStatus(existing, now);
            if (existingStatus is not (RecordingStatuses.Scheduled or RecordingStatuses.InProgress))
            {
                continue;
            }

            var existingOwner = ownedById[existing.Id];
            var existingRecordStart = FloorToSecond(existing.StartTime);
            var existingRecordEnd = CeilToSecond(existing.EndTime);
            neighbours.Add(new ExistingRecordingWindow(
                existing.Id,
                ResolveSourceChannelId(existingOwner, existing),
                existingOwner.ProgrammeStart ?? existing.StartTime,
                existingOwner.ProgrammeEnd ?? existing.EndTime,
                existingRecordStart,
                existingRecordEnd,
                RecordingSchedulePlanner.IsMovable(existingStatus, existingRecordStart, now)));
        }

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(
                request.ChannelId,
                currentProgrammeStart,
                currentProgrammeEnd,
                padStartMinutes,
                padEndMinutes),
            neighbours,
            now);
        if (plan.IsConflict)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.Conflict);
        }

        DispatcharrRecording created;
        try
        {
            created = await dispatcharrClient.CreateRecordingAsync(
                currentBackend,
                new DispatcharrCreateRecordingRequest(
                    upstreamChannelId,
                    plan.RecordStart,
                    plan.RecordEnd,
                    currentWindow.Title,
                    currentWindow.SubTitle,
                    currentWindow.Description),
                cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Dispatcharr recording create failed on backend {BackendId}: HTTP {StatusCode}",
                currentBackend.Id,
                ex.StatusCode);
            return ex.StatusCode == System.Net.HttpStatusCode.BadRequest
                ? DvrResult<RecordingDto>.Fail(DvrOperationStatus.InvalidRequest)
                : DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        var recordingKey = SqliteStore.FormatRecordingKey(currentBackend.Id, created.Id);
        try
        {
            await ownerStore.AddRecordingOwnerAsync(
                recordingKey,
                currentBackend.Id,
                currentUser.SiloUserId,
                currentProgrammeStart,
                currentProgrammeEnd,
                padStartMinutes,
                padEndMinutes,
                request.ChannelId,
                cancellationToken);
        }
        catch
        {
            try
            {
                await dispatcharrClient.DeleteRecordingAsync(currentBackend, created.Id, CancellationToken.None);
            }
            catch (Exception cleanupEx)
            {
                // Best-effort cleanup so an owner-insert failure does not leave an orphan.
                logger.LogWarning(
                    "Failed to clean up orphaned recording {RecordingId} on backend {BackendId} after owner save failure: {ErrorType}",
                    created.Id,
                    currentBackend.Id,
                    cleanupEx.GetType().Name);
            }

            throw;
        }

        foreach (var move in plan.NeighbourMoves)
        {
            using var moveCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await dispatcharrClient.UpdateRecordingTimesAsync(
                    currentBackend,
                    move.DispatcharrRecordingId,
                    move.NewRecordStart,
                    move.NewRecordEnd,
                    moveCts.Token);
            }
            catch (Exception ex)
            {
                // Create already succeeded; a brief overlap is better than losing the new recording.
                logger.LogWarning(
                    "Failed to adjust neighbouring recording {RecordingId} on backend {BackendId}: {ErrorType}",
                    move.DispatcharrRecordingId,
                    currentBackend.Id,
                    ex.GetType().Name);
            }
        }

        var createdOwner = new RecordingOwnerRecord(
            recordingKey,
            currentBackend.Id,
            created.Id,
            currentUser.SiloUserId,
            currentProgrammeStart,
            currentProgrammeEnd,
            padStartMinutes,
            padEndMinutes,
            request.ChannelId);
        var responseNow = clock.GetUtcNow();
        if (plan.RecordStart <= now && responseNow < created.StartTime)
        {
            responseNow = created.StartTime;
        }

        return DvrResult<RecordingDto>.Created(ToDto(createdOwner, created, currentCatalogSnapshot, responseNow, plan.Notice));
    }

    public async Task<DvrResult<RecordingDto>> StopAsync(
        LiveTvUser user,
        string recordingId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(recordingId))
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
        }

        var owner = await ownerStore.FindUserRecordingAsync(
            recordingId.Trim(),
            user.SiloUserId,
            user.BackendId,
            cancellationToken);
        if (owner is null)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
        }

        var backend = backendRegistry.Find(user.BackendId);
        if (backend is null)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        DispatcharrRecording? recording;
        try
        {
            recording = await dispatcharrClient.GetRecordingAsync(backend, owner.DispatcharrRecordingId, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Dispatcharr recording lookup failed before stop on backend {BackendId} for recording {RecordingId}: {ErrorType}",
                backend.Id,
                owner.DispatcharrRecordingId,
                ex.GetType().Name);
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        if (recording is null)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
        }

        var catalogSnapshot = catalog.GetSnapshot(user.BackendId);
        var now = clock.GetUtcNow();
        var status = ClassifyStatus(recording, now);
        if (status == RecordingStatuses.Stopped)
        {
            return DvrResult<RecordingDto>.Ok(ToDto(owner, recording, catalogSnapshot, now));
        }

        if (status != RecordingStatuses.InProgress)
        {
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotActive);
        }

        try
        {
            await dispatcharrClient.StopRecordingAsync(backend, owner.DispatcharrRecordingId, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            if (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotActive);
            }

            if (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return DvrResult<RecordingDto>.Fail(DvrOperationStatus.NotFound);
            }

            logger.LogWarning(
                "Dispatcharr recording stop failed on backend {BackendId} for recording {RecordingId}: {ErrorType}",
                backend.Id,
                owner.DispatcharrRecordingId,
                ex.GetType().Name);
            return DvrResult<RecordingDto>.Fail(DvrOperationStatus.BackendUnavailable);
        }

        DispatcharrRecording? refreshed = null;
        try
        {
            refreshed = await dispatcharrClient.GetRecordingAsync(backend, owner.DispatcharrRecordingId, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            logger.LogWarning(
                "Dispatcharr recording refresh after stop failed on backend {BackendId} for recording {RecordingId}: {ErrorType}",
                backend.Id,
                owner.DispatcharrRecordingId,
                ex.GetType().Name);
        }

        var stoppedNow = clock.GetUtcNow();
        var updated = refreshed ?? recording with { Status = RecordingStatuses.Stopped, StoppedAt = stoppedNow };
        return DvrResult<RecordingDto>.Ok(ToDto(owner, updated, catalogSnapshot, stoppedNow));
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

        await using var userLock = await userLocks.AcquireAsync(user.SiloUserId, cancellationToken);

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

    /// <inheritdoc />
    public async Task<ProviderListRecordingCheckResult> FindConflictingRecordingsForProviderListAsync(
        string siloUserId,
        string backendId,
        ProviderList? proposedEffectiveList,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        if (proposedEffectiveList is null)
        {
            return ProviderListRecordingCheckResult.Ok([]);
        }

        var ownedRows = await ownerStore.ListUserRecordingsAsync(siloUserId, backendId, cancellationToken);
        if (ownedRows.Count == 0)
        {
            return ProviderListRecordingCheckResult.Ok([]);
        }

        var backend = backendRegistry.Find(backendId);
        if (backend is null)
        {
            return ProviderListRecordingCheckResult.Unavailable;
        }

        IReadOnlyList<DispatcharrRecording> backendRecordings;
        try
        {
            backendRecordings = await dispatcharrClient.ListRecordingsAsync(backend, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsTransientBackendFailure(ex))
        {
            logger.LogWarning(
                "Failed to list Dispatcharr recordings for provider-list check on backend {BackendId}: {ErrorType}",
                backend.Id,
                ex.GetType().Name);
            return ProviderListRecordingCheckResult.Unavailable;
        }

        var ownedById = ownedRows.ToDictionary(static r => r.DispatcharrRecordingId);
        var now = clock.GetUtcNow();
        var catalogSnapshot = catalog.GetSnapshot(backend.Id);
        var resolutionsBySource = new Dictionary<int, ProviderChannelResolution>();
        var conflicts = new List<ConflictingRecordingSummary>();

        foreach (var rec in backendRecordings)
        {
            if (!ownedById.TryGetValue(rec.Id, out var owner))
            {
                continue;
            }

            var status = ClassifyStatus(rec, now);
            if (status is not (RecordingStatuses.Scheduled or RecordingStatuses.InProgress))
            {
                continue;
            }

            var sourceChannelId = ResolveSourceChannelId(owner, rec);
            if (!resolutionsBySource.TryGetValue(sourceChannelId, out var resolution))
            {
                resolution = await providerResolver.ResolveFreshAsync(
                    backend.Id,
                    proposedEffectiveList,
                    sourceChannelId,
                    cancellationToken);
                resolutionsBySource[sourceChannelId] = resolution;
            }

            if (resolution.Status == ProviderResolutionStatus.TemporarilyUnavailable)
            {
                return ProviderListRecordingCheckResult.Unavailable;
            }

            var staysWhereItIs = status == RecordingStatuses.InProgress || rec.StartTime - now < ListChangeLeadTime;
            var canFollow = staysWhereItIs
                ? resolution.IsAllowed && resolution.UpstreamChannelId == rec.ChannelId
                : resolution.IsAllowed
                    || (resolution.CopyMissing && rec.StartTime - now > MissingCopyLeadTime);
            if (!canFollow)
            {
                string? channelName = null;
                if (catalogSnapshot is not null
                    && catalogSnapshot.TryGetChannel(sourceChannelId, out var channel)
                    && channel is not null)
                {
                    channelName = channel.Name;
                }

                conflicts.Add(new ConflictingRecordingSummary(
                    owner.RecordingKey,
                    rec.Title,
                    sourceChannelId,
                    owner.ProgrammeStart ?? rec.StartTime,
                    status,
                    channelName));
            }
        }

        conflicts.Sort(static (left, right) =>
        {
            var startCompare = left.StartTime.CompareTo(right.StartTime);
            return startCompare != 0
                ? startCompare
                : StringComparer.Ordinal.Compare(left.Id, right.Id);
        });

        return ProviderListRecordingCheckResult.Ok(conflicts);
    }

    /// <summary>
    /// Keeps scheduled recordings owned by limited users on <paramref name="backendId"/>
    /// pointed at an upstream channel allowed by each owner's effective provider list.
    /// Moves mismatched recordings to their resolved channel (copy or source). Cancels those
    /// without an allowed stream within 5 minutes of their actual start, and those whose copy is
    /// still missing, or that can no longer be moved (&lt;30s), only right before it and only when
    /// their present channel has a stream the list leaves out. A recording that runs, or that is
    /// left on a channel that still fits, is logged once.
    /// </summary>
    public async Task<LimitedRecordingReconcileResult> ReconcileLimitedRecordingsAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        var backend = backendRegistry.Find(backendId);
        if (backend is null)
        {
            return LimitedRecordingReconcileResult.Empty;
        }

        var ownedRows = await ownerStore.ListLimitedUserRecordingsForBackendAsync(backend.Id, cancellationToken);
        if (ownedRows.Count == 0)
        {
            PruneLoggedInProgressMismatches(backend.Id, activeKeys: null);
            return LimitedRecordingReconcileResult.Empty;
        }

        // List the backend's recordings once without holding any per-user lock.
        IReadOnlyList<DispatcharrRecording> backendRecordings;
        try
        {
            backendRecordings = await dispatcharrClient.ListRecordingsAsync(backend, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsTransientBackendFailure(ex))
        {
            logger.LogWarning(
                "Failed to list Dispatcharr recordings during provider reconciliation on backend {BackendId}: {ErrorType}",
                backend.Id,
                ex.GetType().Name);
            var failedAt = clock.GetUtcNow();
            return LimitedRecordingReconcileResult.Empty with
            {
                RetrySoon = ownedRows.Any(row => MayStartSoon(row.Owner, failedAt)),
            };
        }

        var ownedById = new Dictionary<int, LimitedUserRecordingOwner>(ownedRows.Count);
        foreach (var row in ownedRows)
        {
            ownedById[row.Owner.DispatcharrRecordingId] = row;
        }

        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<ReconcileCandidate>();
        var moved = 0;
        var cancelled = 0;
        var deferred = 0;
        var inProgressMismatched = 0;
        var failed = 0;
        var retrySoon = false;

        // The next to start goes first, because a user's lock can take a while.
        foreach (var rec in backendRecordings.OrderBy(static rec => rec.StartTime))
        {
            if (!ownedById.TryGetValue(rec.Id, out var limitedOwner))
            {
                continue;
            }

            var now = clock.GetUtcNow();
            var status = ClassifyStatus(rec, now);
            if (status is not (RecordingStatuses.Scheduled or RecordingStatuses.InProgress))
            {
                continue;
            }

            activeKeys.Add(limitedOwner.Owner.RecordingKey);
            var timeUntilStart = rec.StartTime - now;
            var hasStarted = HasStarted(status, timeUntilStart);

            try
            {
                var sourceChannelId = ResolveSourceChannelId(limitedOwner.Owner, rec);

                // The index can be minutes old, too old for a recording that is about to start.
                var resolution = !hasStarted && timeUntilStart <= CancelLeadTime
                    ? await providerResolver.ResolveFreshAsync(
                        backend.Id,
                        limitedOwner.EffectiveProviderList,
                        sourceChannelId,
                        cancellationToken)
                    : await providerResolver.ResolveFromSnapshotAsync(
                        backend.Id,
                        limitedOwner.EffectiveProviderList,
                        sourceChannelId,
                        cancellationToken);

                if (resolution.Status == ProviderResolutionStatus.TemporarilyUnavailable)
                {
                    retrySoon |= StartsSoon(rec);
                    continue;
                }

                if (resolution.Status == ProviderResolutionStatus.Allowed
                    && resolution.UpstreamChannelId == rec.ChannelId)
                {
                    _loggedInProgressMismatches.TryRemove(limitedOwner.Owner.RecordingKey, out _);
                    continue;
                }

                if (hasStarted && _loggedInProgressMismatches.ContainsKey(limitedOwner.Owner.RecordingKey))
                {
                    inProgressMismatched++;
                    continue;
                }

                if (!hasStarted
                    && resolution.Status == ProviderResolutionStatus.Denied
                    && timeUntilStart > CancelLeadTime)
                {
                    deferred++;
                    retrySoon |= resolution.CopyMissing && StartsSoon(rec);
                    continue;
                }

                candidates.Add(new ReconcileCandidate(limitedOwner, rec));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                retrySoon |= StartsSoon(rec);
                logger.LogWarning(
                    "Failed to evaluate recording {RecordingKey} on backend {BackendId} during provider reconciliation: {ErrorType}",
                    limitedOwner.Owner.RecordingKey,
                    backend.Id,
                    ex.GetType().Name);
            }
        }

        PruneLoggedInProgressMismatches(backend.Id, activeKeys);

        if (candidates.Count == 0)
        {
            return new LimitedRecordingReconcileResult(moved, cancelled, deferred, inProgressMismatched, failed)
            {
                RetrySoon = retrySoon,
            };
        }

        var catalogSnapshot = catalog.GetSnapshot(backend.Id);
        foreach (var candidate in candidates)
        {
            try
            {
                var outcome = await ReconcileCandidateUnderLockAsync(
                    backend,
                    candidate,
                    catalogSnapshot,
                    cancellationToken);
                switch (outcome)
                {
                    case ReconcileItemOutcome.Moved:
                        moved++;
                        break;
                    case ReconcileItemOutcome.Cancelled:
                        cancelled++;
                        break;
                    case ReconcileItemOutcome.Deferred:
                        deferred++;
                        break;
                    case ReconcileItemOutcome.WaitingForCopy:
                        deferred++;
                        retrySoon |= StartsSoon(candidate.InitialRecording);
                        break;
                    case ReconcileItemOutcome.Unavailable:
                        retrySoon |= StartsSoon(candidate.InitialRecording);
                        break;
                    case ReconcileItemOutcome.InProgressMismatched:
                        inProgressMismatched++;
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                retrySoon |= StartsSoon(candidate.InitialRecording);
                logger.LogWarning(
                    "Failed to reconcile recording {RecordingKey} for user {SiloUserId} on backend {BackendId}: {ErrorType}",
                    candidate.LimitedOwner.Owner.RecordingKey,
                    candidate.LimitedOwner.Owner.SiloUserId,
                    backend.Id,
                    ex.GetType().Name);
            }
        }

        return new LimitedRecordingReconcileResult(moved, cancelled, deferred, inProgressMismatched, failed)
        {
            RetrySoon = retrySoon,
        };

        bool StartsSoon(DispatcharrRecording recording)
        {
            var timeUntilStart = recording.StartTime - clock.GetUtcNow();
            return timeUntilStart > TimeSpan.Zero && timeUntilStart <= RetryLeadTime;
        }
    }

    private static bool HasStarted(string status, TimeSpan timeUntilStart) =>
        status == RecordingStatuses.InProgress || timeUntilStart <= TimeSpan.Zero;

    /// <summary>
    /// What the owner row says while Dispatcharr's recordings cannot be read. Padding may have
    /// been trimmed, so the start can be a little later. Rows without programme times are too old to matter.
    /// </summary>
    private static bool MayStartSoon(RecordingOwnerRecord owner, DateTimeOffset now) =>
        owner.ProgrammeStart is { } programmeStart
        && programmeStart > now
        && programmeStart.AddMinutes(-(owner.PadStartMinutes ?? 0)) - now <= RetryLeadTime;

    private async Task<ReconcileItemOutcome> ReconcileCandidateUnderLockAsync(
        DispatcharrBackendConfig backend,
        ReconcileCandidate candidate,
        ChannelCatalogSnapshot? catalogSnapshot,
        CancellationToken cancellationToken)
    {
        var initialOwner = candidate.LimitedOwner.Owner;

        await using var userLock = await userLocks.AcquireAsync(initialOwner.SiloUserId, cancellationToken);

        var currentUser = await userStore.FindAsync(initialOwner.SiloUserId, cancellationToken);
        if (currentUser is null
            || !currentUser.Enabled
            || !string.Equals(currentUser.BackendId, backend.Id, StringComparison.Ordinal)
            || currentUser.EffectiveProviderList is not { } currentList)
        {
            _loggedInProgressMismatches.TryRemove(initialOwner.RecordingKey, out _);
            return ReconcileItemOutcome.Skipped;
        }

        var currentOwner = await ownerStore.FindUserRecordingAsync(
            initialOwner.RecordingKey,
            initialOwner.SiloUserId,
            backend.Id,
            cancellationToken);
        if (currentOwner is null)
        {
            _loggedInProgressMismatches.TryRemove(initialOwner.RecordingKey, out _);
            return ReconcileItemOutcome.Skipped;
        }

        var currentRec = await dispatcharrClient.GetRecordingAsync(
            backend,
            currentOwner.DispatcharrRecordingId,
            cancellationToken);
        if (currentRec is null)
        {
            _loggedInProgressMismatches.TryRemove(initialOwner.RecordingKey, out _);
            return ReconcileItemOutcome.Skipped;
        }

        // It may have been rescheduled since the list was read; from here on only the present state counts.
        var currentSourceChannelId = ResolveSourceChannelId(currentOwner, currentRec);
        var now = clock.GetUtcNow();
        var currentStatus = ClassifyStatus(currentRec, now);
        if (currentStatus is not (RecordingStatuses.Scheduled or RecordingStatuses.InProgress))
        {
            _loggedInProgressMismatches.TryRemove(initialOwner.RecordingKey, out _);
            return ReconcileItemOutcome.Skipped;
        }

        var fresh = await providerResolver.ResolveFreshAsync(
            backend.Id,
            currentList,
            currentSourceChannelId,
            cancellationToken);

        if (fresh.Status == ProviderResolutionStatus.TemporarilyUnavailable)
        {
            return ReconcileItemOutcome.Unavailable;
        }

        if (fresh.Status == ProviderResolutionStatus.Allowed
            && fresh.UpstreamChannelId == currentRec.ChannelId)
        {
            _loggedInProgressMismatches.TryRemove(initialOwner.RecordingKey, out _);
            return ReconcileItemOutcome.Skipped;
        }

        now = clock.GetUtcNow();
        currentStatus = ClassifyStatus(currentRec, now);
        if (currentStatus is not (RecordingStatuses.Scheduled or RecordingStatuses.InProgress))
        {
            _loggedInProgressMismatches.TryRemove(initialOwner.RecordingKey, out _);
            return ReconcileItemOutcome.Skipped;
        }

        var timeUntilStart = currentRec.StartTime - now;
        if (HasStarted(currentStatus, timeUntilStart))
        {
            LogInProgressMismatchOnce(backend.Id, currentOwner, currentRec, currentSourceChannelId, fresh);
            return ReconcileItemOutcome.InProgressMismatched;
        }

        if (fresh.Status == ProviderResolutionStatus.Allowed
            && fresh.UpstreamChannelId is { } targetChannelId
            && targetChannelId > 0
            && timeUntilStart >= MinPatchLeadTime)
        {
            // Legacy pre-010 rows have NULL source_channel_id; backfill it before moving off the
            // source channel so apps and later reconciliations never see a copy id as the source.
            if (currentOwner.SourceChannelId is null)
            {
                await ownerStore.SetRecordingSourceChannelIdIfNullAsync(
                    currentOwner.RecordingKey,
                    currentOwner.SiloUserId,
                    backend.Id,
                    currentSourceChannelId,
                    cancellationToken);
            }

            try
            {
                await dispatcharrClient.UpdateRecordingChannelAsync(
                    backend,
                    currentRec.Id,
                    targetChannelId,
                    currentRec.StartTime,
                    currentRec.EndTime,
                    cancellationToken);
            }
            catch (DispatcharrClientException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                _loggedInProgressMismatches.TryRemove(currentOwner.RecordingKey, out _);
                return ReconcileItemOutcome.Skipped;
            }

            _loggedInProgressMismatches.TryRemove(currentOwner.RecordingKey, out _);
            logger.LogInformation(
                "Moved scheduled recording {RecordingKey} for user {SiloUserId} on backend {BackendId} from channel {OldChannelId} to {NewChannelId} (source channel {SourceChannelId})",
                currentOwner.RecordingKey,
                currentOwner.SiloUserId,
                backend.Id,
                currentRec.ChannelId,
                targetChannelId,
                currentSourceChannelId);
            return ReconcileItemOutcome.Moved;
        }

        if (fresh.CopyMissing && timeUntilStart > MissingCopyCancelLeadTime)
        {
            return ReconcileItemOutcome.WaitingForCopy;
        }

        if (!fresh.IsAllowed && !fresh.CopyMissing && timeUntilStart > CancelLeadTime)
        {
            return ReconcileItemOutcome.Deferred;
        }

        // There is a better channel, but not in time. The present one, such as an older copy, will
        // do if all of its streams are allowed.
        if ((fresh.IsAllowed || fresh.CopyMissing)
            && !await HasDisallowedStreamAsync(backend, currentList, currentRec.ChannelId, cancellationToken))
        {
            LogInProgressMismatchOnce(backend.Id, currentOwner, currentRec, currentSourceChannelId, fresh);
            return ReconcileItemOutcome.InProgressMismatched;
        }

        // Deleting is safe up to the start: Dispatcharr's recording task ends at once when its row
        // is gone. A move is not, because a task already on its way keeps the old channel.
        // From here on a shutdown must not leave the recording gone but still owned, without an audit entry.
        cancellationToken.ThrowIfCancellationRequested();
        var deleted = await dispatcharrClient.DeleteRecordingAsync(backend, currentRec.Id, CancellationToken.None);
        await ownerStore.DeleteRecordingOwnerAsync(
            currentOwner.RecordingKey,
            currentOwner.SiloUserId,
            backend.Id,
            CancellationToken.None);
        activeStreams?.CancelRecording(currentOwner.SiloUserId, currentOwner.DispatcharrRecordingId);
        _loggedInProgressMismatches.TryRemove(currentOwner.RecordingKey, out _);

        if (!deleted)
        {
            return ReconcileItemOutcome.Skipped;
        }

        string? channelName = null;
        if (catalogSnapshot is not null
            && catalogSnapshot.TryGetChannel(currentSourceChannelId, out var channel)
            && channel is not null)
        {
            channelName = channel.Name;
        }

        var auditTarget = FormatProviderCancelAuditTarget(
            currentOwner.RecordingKey,
            currentUser,
            currentRec.Title,
            currentSourceChannelId,
            channelName);

        if (gatewayStore is not null)
        {
            try
            {
                await gatewayStore.RecordAuditAsync(
                    ProviderCancelAuditActor,
                    ProviderCancelAuditAction,
                    auditTarget,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    "Failed to record audit entry for provider-cancelled recording {RecordingKey} on backend {BackendId}: {ErrorType}",
                    currentOwner.RecordingKey,
                    backend.Id,
                    ex.GetType().Name);
            }
        }

        logger.LogWarning(
            "Cancelled scheduled recording {RecordingKey} for user {SiloUserId} on backend {BackendId} on channel {UpstreamChannelId} (source channel {SourceChannelId}, title {Title}, reason: provider_denied)",
            currentOwner.RecordingKey,
            currentOwner.SiloUserId,
            backend.Id,
            currentRec.ChannelId,
            currentSourceChannelId,
            currentRec.Title ?? "(untitled)");
        return ReconcileItemOutcome.Cancelled;
    }

    private async Task<bool> HasDisallowedStreamAsync(
        DispatcharrBackendConfig backend,
        ProviderList effectiveList,
        int channelId,
        CancellationToken cancellationToken)
    {
        var channel = await dispatcharrClient.GetChannelWithStreamsAsync(backend, channelId, cancellationToken);
        return channel is null
            // Teamarr can still change the streams of its channels during the recording.
            || ProviderChannelResolver.IsTeamarrChannelNumber(channel.EffectiveChannelNumber)
            || ProviderChannelResolver.HasDisallowedStream(
                effectiveList,
                backend.Providers,
                new ChannelStreamsEntry(
                    channel.Id,
                    channel.EffectiveChannelNumber,
                    [.. channel.Streams.Select(static stream => new ChannelStreamRef(stream.Id, stream.M3uAccountId))]));
    }

    private void LogInProgressMismatchOnce(
        string backendId,
        RecordingOwnerRecord owner,
        DispatcharrRecording recording,
        int sourceChannelId,
        ProviderChannelResolution resolution)
    {
        if (!_loggedInProgressMismatches.TryAdd(owner.RecordingKey, 0))
        {
            return;
        }

        var reason = resolution.Status == ProviderResolutionStatus.Denied
            ? "provider_denied"
            : string.Create(
                CultureInfo.InvariantCulture,
                $"expected_channel_{resolution.UpstreamChannelId}");

        logger.LogWarning(
            "Leaving in-progress or imminent recording {RecordingKey} for user {SiloUserId} on backend {BackendId} untouched on channel {UpstreamChannelId} (source channel {SourceChannelId}, title {Title}, reason: {Reason})",
            owner.RecordingKey,
            owner.SiloUserId,
            backendId,
            recording.ChannelId,
            sourceChannelId,
            recording.Title ?? "(untitled)",
            reason);
    }

    private void PruneLoggedInProgressMismatches(string backendId, HashSet<string>? activeKeys)
    {
        var prefix = backendId + ":";
        foreach (var key in _loggedInProgressMismatches.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal)
                && (activeKeys is null || !activeKeys.Contains(key)))
            {
                _loggedInProgressMismatches.TryRemove(key, out _);
            }
        }
    }

    private static string FormatProviderCancelAuditTarget(
        string recordingKey,
        LiveTvUser user,
        string? title,
        int sourceChannelId,
        string? channelName)
    {
        var userLabel = string.IsNullOrWhiteSpace(user.Username)
            ? user.SiloUserId
            : $"{SanitizeAuditFragment(user.Username)} ({user.SiloUserId})";
        var titleLabel = string.IsNullOrWhiteSpace(title)
            ? "(untitled)"
            : SanitizeAuditFragment(title);
        var channelLabel = string.IsNullOrWhiteSpace(channelName)
            ? sourceChannelId.ToString(CultureInfo.InvariantCulture)
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{sourceChannelId} ({SanitizeAuditFragment(channelName)})");

        return $"{recordingKey} (user={userLabel}, title={titleLabel}, channel={channelLabel}, reason=provider_denied)";
    }

    private static string SanitizeAuditFragment(string value) =>
        value.Trim().ReplaceLineEndings(" ");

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
        RecordingOwnerRecord owner,
        DispatcharrRecording recording,
        ChannelCatalogSnapshot? catalogSnapshot,
        DateTimeOffset now,
        string? notice = null)
    {
        var sourceChannelId = ResolveSourceChannelId(owner, recording);
        string? channelName = null;
        if (catalogSnapshot is not null && catalogSnapshot.TryGetChannel(sourceChannelId, out var channel) && channel is not null)
        {
            channelName = channel.Name;
        }

        var status = ClassifyStatus(recording, now);
        var playable = status is RecordingStatuses.InProgress or RecordingStatuses.Completed
            || (status == RecordingStatuses.Stopped && (recording.HasFile || recording.IsHls));

        var start = owner.ProgrammeStart ?? recording.StartTime;
        var end = owner.ProgrammeEnd ?? recording.EndTime;
        var recordStart = recording.StartTime;
        var recordEnd = status == RecordingStatuses.Stopped
            && recording.StoppedAt is { } stoppedAt
            && stoppedAt < recording.EndTime
            ? stoppedAt
            : recording.EndTime;
        if (status == RecordingStatuses.Stopped && recordEnd < recordStart)
        {
            recordEnd = recordStart;
        }

        return new RecordingDto(
            owner.RecordingKey,
            sourceChannelId,
            channelName,
            start,
            end,
            status,
            recording.Title,
            recording.SubTitle,
            recording.Description,
            playable,
            recordStart,
            recordEnd,
            notice);
    }

    internal static int ResolveSourceChannelId(RecordingOwnerRecord owner, DispatcharrRecording recording) =>
        owner.SourceChannelId is > 0 ? owner.SourceChannelId.Value : recording.ChannelId;

    private static bool IsTransientBackendFailure(Exception ex) =>
        ex is DispatcharrClientException
            or HttpRequestException
            or IOException
            or JsonException
            or NotSupportedException
            or TaskCanceledException
            or TimeoutException;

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

    private static bool IsValidWindow(
        DateTimeOffset programmeStart,
        DateTimeOffset programmeEnd,
        int padStartMinutes,
        int padEndMinutes,
        DateTimeOffset now,
        TimeSpan maxDuration)
    {
        var effectiveProgrammeStart = programmeStart < now ? now : programmeStart;
        if (programmeEnd <= now || programmeEnd <= effectiveProgrammeStart)
        {
            return false;
        }

        var rawPaddedStart = programmeStart.AddMinutes(-padStartMinutes);
        var paddedStart = rawPaddedStart < now ? now : rawPaddedStart;
        var paddedEnd = programmeEnd.AddMinutes(padEndMinutes);
        return paddedEnd > paddedStart && (paddedEnd - paddedStart) <= maxDuration;
    }

    private static DateTimeOffset FloorToSecond(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var remainder = utc.Ticks % TimeSpan.TicksPerSecond;
        return remainder == 0 ? utc : new DateTimeOffset(utc.Ticks - remainder, TimeSpan.Zero);
    }

    private static DateTimeOffset CeilToSecond(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var remainder = utc.Ticks % TimeSpan.TicksPerSecond;
        return remainder == 0 ? utc : new DateTimeOffset(utc.Ticks + (TimeSpan.TicksPerSecond - remainder), TimeSpan.Zero);
    }

    private sealed record ResolvedRecordingWindow(
        DateTimeOffset Start,
        DateTimeOffset End,
        string? Title,
        string? SubTitle,
        string? Description);

    private sealed record ReconcileCandidate(
        LimitedUserRecordingOwner LimitedOwner,
        DispatcharrRecording InitialRecording);

    private enum ReconcileItemOutcome
    {
        Skipped,
        Moved,
        Cancelled,
        Deferred,
        WaitingForCopy,
        Unavailable,
        InProgressMismatched,
    }
}
