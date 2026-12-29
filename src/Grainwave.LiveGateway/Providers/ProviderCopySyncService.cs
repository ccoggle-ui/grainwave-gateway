// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Creates, repairs, retires and deletes hidden copy channels, and keeps each list's channel
/// profile in step with them. One run per backend at a time.
/// <para>
/// Writes are ordered so that a stop at any point leaves something the next run can finish. A
/// new copy is created, enabled in the profiles, and only then made active, so nobody is sent to
/// a channel Dispatcharr would refuse; until its row exists, its name marker identifies it. An
/// old copy is retired first, then taken out of the profiles, and its row outlives its channel.
/// </para>
/// </summary>
public sealed class ProviderCopySyncService : BackgroundService, IProviderCopySync
{
    private readonly IChannelStreamIndex _streamIndex;
    private readonly IDispatcharrClient _client;
    private readonly IProviderCopyStore _copyStore;
    private readonly IProviderProfileService _profiles;
    private readonly ActiveStreamRegistry? _activeStreams;
    private readonly ProviderCopySyncOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProviderCopySyncService> _logger;
    private readonly FrozenDictionary<string, BackendState> _backends;

    private ITimer? _timer;
    private int _subscribed;

    public event EventHandler<ProviderListProfileChangedEventArgs>? ListProfileChanged;

    public event EventHandler<ProviderCopiesChangedEventArgs>? CopiesChanged;

    public ProviderCopySyncService(
        IBackendRegistry backendRegistry,
        IChannelStreamIndex streamIndex,
        IDispatcharrClient client,
        IProviderCopyStore copyStore,
        IProviderProfileService profiles,
        IOptions<ProviderCopySyncOptions> options,
        TimeProvider clock,
        ILogger<ProviderCopySyncService> logger,
        ActiveStreamRegistry? activeStreams = null)
    {
        ArgumentNullException.ThrowIfNull(backendRegistry);
        ArgumentNullException.ThrowIfNull(options);
        _streamIndex = streamIndex ?? throw new ArgumentNullException(nameof(streamIndex));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _copyStore = copyStore ?? throw new ArgumentNullException(nameof(copyStore));
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _activeStreams = activeStreams;
        _options = options.Value;

        // Backends without providers stay in: they may still have copies from an older configuration.
        _backends = backendRegistry.GetAll().ToFrozenDictionary(
            static backend => backend.Id,
            static backend => new BackendState(backend),
            StringComparer.Ordinal);
    }

    public void RequestSync(string backendId)
    {
        if (!string.IsNullOrWhiteSpace(backendId) && _backends.TryGetValue(backendId, out var state))
        {
            RequestRun(state);
        }
    }

    public ProviderCopySyncStatus? GetStatus(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return null;
        }

        lock (state.Gate)
        {
            return new ProviderCopySyncStatus(
                state.Backend.Id,
                state.RunRequested || state.Running || state.BackoffUntil is not null,
                state.LastRunAt,
                state.LastError,
                state.BackoffUntil,
                state.ListStatus);
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            _streamIndex.RefreshCompleted += OnRefreshCompleted;
            _timer = _clock.CreateTimer(
                _ =>
                {
                    foreach (var state in _backends.Values)
                    {
                        RequestRun(state);
                    }
                },
                state: null,
                _options.TimerInterval,
                _options.TimerInterval);
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 0) != 0)
        {
            _streamIndex.RefreshCompleted -= OnRefreshCompleted;
            _timer?.Dispose();
        }

        await base.StopAsync(cancellationToken);

        foreach (var state in _backends.Values)
        {
            lock (state.Gate)
            {
                state.BackoffTimer?.Dispose();
                state.BackoffTimer = null;
            }
        }
    }

    /// <summary>Completes when no run is going on or due on <paramref name="backendId"/>.</summary>
    internal Task WaitUntilIdleAsync(string backendId, CancellationToken cancellationToken = default)
    {
        var state = _backends[backendId];
        lock (state.Gate)
        {
            if (!state.Running && (!state.RunRequested || state.BackoffUntil is not null))
            {
                return Task.CompletedTask;
            }

            state.IdleWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return state.IdleWaiter.Task.WaitAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.WhenAll(_backends.Values.Select(state => RunBackendLoopAsync(state, stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RunBackendLoopAsync(BackendState state, CancellationToken stoppingToken)
    {
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();

            TaskCompletionSource? waiter = null;
            TaskCompletionSource? idleToNotify = null;
            lock (state.Gate)
            {
                state.Running = state.RunRequested && state.BackoffUntil is null;
                if (state.Running)
                {
                    state.RunRequested = false;
                }
                else
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    state.Waiter = waiter;
                    idleToNotify = state.IdleWaiter;
                    state.IdleWaiter = null;
                }
            }

            idleToNotify?.TrySetResult();
            if (waiter is not null)
            {
                await waiter.Task.WaitAsync(stoppingToken);
                continue;
            }

            await RunBackendAsync(state, stoppingToken);
        }
    }

    internal Task RunBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
        RunBackendAsync(_backends[backendId], cancellationToken);

    private async Task RunBackendAsync(BackendState state, CancellationToken cancellationToken)
    {
        var run = new SyncRun();
        try
        {
            await SyncBackendAsync(state, run, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordFailure(state, run, "sync", ex);
        }

        if (run.HasChanges)
        {
            _logger.LogInformation(
                "Provider copy sync on backend {BackendId}: created={Created}, reactivated={Reactivated}, recorded={Recorded}, retired={Retired}, forgotten={Forgotten}, deleted={Deleted}, profileAdded={ProfileAdded}, profileRemoved={ProfileRemoved}",
                state.Backend.Id,
                run.Created,
                run.Reactivated,
                run.Recorded,
                run.Retired,
                run.Forgotten,
                run.Deleted,
                run.ProfileAdded,
                run.ProfileRemoved);
        }

        ReportCopyChanges(state, run);
        FinishRun(state, run);
    }

    private async Task SyncBackendAsync(BackendState state, SyncRun run, CancellationToken cancellationToken)
    {
        var backend = state.Backend;

        // Only runs that get as far as judging the copies count towards retirement, so the
        // chain of accepted runs is broken here and picked up again further down.
        var previousAcceptedRunAt = state.LastAcceptedRunAt;
        state.LastAcceptedRunAt = null;
        if (Interlocked.Exchange(ref state.RefreshFailed, 0) != 0)
        {
            state.SmallRefreshes = 0;
        }

        var lists = await _copyStore.ListEffectiveProviderListsAsync(backend.Id, cancellationToken);
        var copies = new CopyTable(await _copyStore.ListProviderCopiesAsync(backend.Id, cancellationToken));
        if (lists.Count == 0 && copies.Count == 0 && !state.CleanupPending)
        {
            SetListStatus(state, SyncPlan.Empty, copies);
            return;
        }

        state.CleanupPending = true;
        ChannelStreamIndexSnapshot? snapshot = null;
        var sizeAccepted = true;
        if (lists.Count > 0)
        {
            snapshot = GetUsableSnapshot(backend.Id);
            if (snapshot is null)
            {
                run.Error = "channel index: missing, stale or empty";
                return;
            }

            sizeAccepted = AcceptSnapshotSize(state, snapshot);
            ForgetSkippedAfterRefresh(state, snapshot);
        }
        else
        {
            state.AcceptedChannelCount = null;
        }

        var plan = CreatePlan(backend, lists, snapshot);
        SetListStatus(state, plan, copies);

        CopyChannels? channels = null;
        if (copies.Count > 0 || SelectMissing(state, plan, copies, attempted: null, limit: 1).Count > 0)
        {
            var hidden = await _client.ListHiddenChannelsAsync(backend, cancellationToken);
            var groups = await _client.GetCategoriesAsync(backend, cancellationToken);
            channels = new CopyChannels(hidden, FindCopyGroupId(groups));

            await RepairRecordedCopiesAsync(state, run, copies, channels, cancellationToken);

            // Creating the replacements can take minutes; recordings must not wait for that.
            ReportCopyChanges(state, run);
            if (run.Stopped)
            {
                return;
            }

            await RecordLeftoversAsync(state, run, copies, channels, cancellationToken);
        }

        if (sizeAccepted)
        {
            await RetireUnwantedAsync(state, run, snapshot, copies, plan, previousAcceptedRunAt, cancellationToken);
        }

        foreach (var list in plan.Lists)
        {
            await SyncProfileAsync(state, run, list, cancellationToken);
            if (run.Stopped)
            {
                return;
            }
        }

        if (channels is not null)
        {
            await CreateMissingAsync(state, run, copies, channels, cancellationToken);
            if (run.Stopped)
            {
                return;
            }

            if (sizeAccepted)
            {
                await DeleteRetiredAsync(state, run, snapshot, copies, channels, cancellationToken);
                if (run.Stopped)
                {
                    return;
                }
            }
        }

        await EmptyUnusedProfilesAsync(state, run, copies, cancellationToken);
    }

    /// <summary>
    /// Checks every recorded copy against its channel. A copy that no longer has exactly the
    /// streams of its key is retired before anything else, so it cannot be handed out. One that is
    /// missing from the hidden list is looked up first: if it is there and hidden after all, the
    /// list is incomplete and the run ends before it takes more copies for gone.
    /// </summary>
    private async Task RepairRecordedCopiesAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        CopyChannels channels,
        CancellationToken cancellationToken)
    {
        var backendId = state.Backend.Id;
        var changed = new List<ProviderCopyRecord>();
        var missing = new List<ProviderCopyRecord>();
        foreach (var row in copies.Rows)
        {
            if (!channels.TryGetHidden(row.CopyChannelId, out var channel))
            {
                missing.Add(row);
            }
            else if (!ProviderStreamKey.IsReplacedCopy(row.StreamKey) && !HasExactStreams(channel, row.StreamKey))
            {
                changed.Add(row);
            }
        }

        foreach (var row in changed)
        {
            channels.TryGetHidden(row.CopyChannelId, out var channel);
            await RetireUnusableAsync(state, run, copies, row, channel.StreamIds, cancellationToken);
        }

        // The hidden list also leaves out channels someone made visible, so ask for each one.
        var gone = new HashSet<int>();
        foreach (var row in missing)
        {
            var details = await _client.GetChannelDetailsAsync(state.Backend, row.CopyChannelId, cancellationToken);
            if (details is { HiddenFromOutput: not false })
            {
                StopForIncompleteList(state, run, row.CopyChannelId);
                return;
            }

            if (details is null)
            {
                gone.Add(row.CopyChannelId);
            }

            await RetireUnusableAsync(state, run, copies, row, details?.StreamIds ?? [], cancellationToken);
        }

        state.HiddenListIncomplete = false;
        foreach (var row in changed.Concat(missing))
        {
            var isHidden = channels.TryGetHidden(row.CopyChannelId, out var channel);
            if (gone.Contains(row.CopyChannelId))
            {
                await _copyStore.DeleteProviderCopyAsync(backendId, row.CopyChannelId, cancellationToken);
                copies.Remove(row.CopyChannelId);
                run.Forgotten++;
                continue;
            }

            if (ProviderStreamKey.IsReplacedCopy(row.StreamKey))
            {
                continue;
            }

            // The row must go on tracking the old channel, which may have recordings, but its key
            // is needed for a new copy. The row therefore moves to the key of the streams the
            // channel has now, or to one of its own.
            var newKey = GetFreeKey(copies, row.SourceChannelId, row.CopyChannelId, isHidden ? channel : null);
            if (await _copyStore.RekeyRetiredProviderCopyAsync(backendId, row.CopyChannelId, newKey, cancellationToken))
            {
                copies.Rekey(row.CopyChannelId, newKey);
            }

            _logger.LogWarning(
                "Copy channel {CopyChannelId} of channel {ChannelId} on backend {BackendId} was changed in Dispatcharr ({Problem}); it is retired and will be replaced if it is still needed",
                row.CopyChannelId,
                row.SourceChannelId,
                backendId,
                isHidden ? "other streams" : "not hidden");
        }
    }

    /// <summary>
    /// Retires a copy that is not what its key says. Whoever watches it is stopped if it got a
    /// stream the key does not have, which may be from a provider their list leaves out.
    /// </summary>
    private async Task RetireUnusableAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        ProviderCopyRecord row,
        IReadOnlyList<int> streamIds,
        CancellationToken cancellationToken)
    {
        if (IsActive(row))
        {
            await RetireAsync(state, run, copies, row, cancellationToken);
        }

        if (ProviderStreamKey.IsReplacedCopy(row.StreamKey) || !HasOtherStreams(streamIds, row.StreamKey))
        {
            return;
        }

        var stopped = _activeStreams?.CancelUpstreamChannel(state.Backend.Id, row.CopyChannelId) ?? 0;
        if (stopped > 0)
        {
            _logger.LogInformation(
                "Stopped {StreamCount} streams on copy channel {CopyChannelId} on backend {BackendId} because it got other streams",
                stopped,
                row.CopyChannelId,
                state.Backend.Id);
        }
    }

    /// <summary>Ends the run and backs off. Logged once until a complete list was read again.</summary>
    private void StopForIncompleteList(BackendState state, SyncRun run, int copyChannelId)
    {
        run.Error = "hidden channels: incomplete list";
        run.Stopped = true;
        run.StopLogged = true;
        if (state.HiddenListIncomplete)
        {
            return;
        }

        state.HiddenListIncomplete = true;
        _logger.LogWarning(
            "Dispatcharr backend {BackendId} left copy channel {CopyChannelId} out of its hidden channels although it exists; copies stay as they are until the list is complete",
            state.Backend.Id,
            copyChannelId);
    }

    /// <summary>
    /// Records hidden channels that carry our marker in our group but have no row: a run ended
    /// between creating and activating them. They are recorded as retired under the streams they
    /// really have; <see cref="CreateMissingAsync"/> then reactivates the ones that are wanted.
    /// </summary>
    private async Task RecordLeftoversAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        CopyChannels channels,
        CancellationToken cancellationToken)
    {
        foreach (var channel in channels.Hidden)
        {
            if (!copies.Contains(channel.Id) && channels.IsCopyChannel(channel, out var sourceChannelId))
            {
                await RecordRetiredAsync(state, run, copies, sourceChannelId, channel, cancellationToken);
            }
        }
    }

    private async Task RecordRetiredAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        int sourceChannelId,
        DispatcharrHiddenChannel channel,
        CancellationToken cancellationToken)
    {
        var backendId = state.Backend.Id;
        var key = GetFreeKey(copies, sourceChannelId, channel.Id, channel.HiddenFromOutput ? channel : null);
        var result = await _copyStore.InsertRetiredProviderCopyAsync(
            backendId,
            sourceChannelId,
            key,
            channel.Id,
            cancellationToken);
        if (result != InsertRetiredProviderCopyResult.Inserted)
        {
            LogOncePerChannel(state, channel.Id, "could not be recorded");
            return;
        }

        copies.Set(new ProviderCopyRecord(
            backendId,
            sourceChannelId,
            key,
            channel.Id,
            ProviderCopyStates.Retired,
            _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
        run.Recorded++;
    }

    private async Task RetireUnwantedAsync(
        BackendState state,
        SyncRun run,
        ChannelStreamIndexSnapshot? snapshot,
        CopyTable copies,
        SyncPlan plan,
        DateTimeOffset? previousAcceptedRunAt,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var elapsed = previousAcceptedRunAt is { } previous && now > previous ? now - previous : TimeSpan.Zero;
        state.LastAcceptedRunAt = now;

        var unwantedFor = new Dictionary<int, TimeSpan>();
        List<ProviderCopyRecord>? due = null;
        foreach (var row in copies.Rows)
        {
            if (!IsActive(row) || plan.Wanted.Contains(KeyOf(row)))
            {
                continue;
            }

            var total = state.UnwantedFor.TryGetValue(row.CopyChannelId, out var before)
                ? before + elapsed
                : TimeSpan.Zero;
            unwantedFor[row.CopyChannelId] = total;
            if (total >= _options.RetireAfter)
            {
                due ??= [];
                due.Add(row);
            }
        }

        state.UnwantedFor = unwantedFor;
        if (due is null || await ReadPlanAsync(state.Backend, snapshot, cancellationToken) is not { } latest)
        {
            return;
        }

        foreach (var row in due)
        {
            if (!latest.Wanted.Contains(KeyOf(row)))
            {
                await RetireAsync(state, run, copies, row, cancellationToken);
                unwantedFor.Remove(row.CopyChannelId);
            }
        }
    }

    private async Task RetireAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        ProviderCopyRecord row,
        CancellationToken cancellationToken)
    {
        await _copyStore.RetireProviderCopyAsync(state.Backend.Id, row.CopyChannelId, cancellationToken);
        copies.Set(row with
        {
            State = ProviderCopyStates.Retired,
            UpdatedAt = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
        });
        run.Retired++;
    }

    private async Task SyncProfileAsync(
        BackendState state,
        SyncRun run,
        ListPlan list,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _profiles.SyncMembershipAsync(state.Backend, list.List, cancellationToken);
            run.ProfileAdded += result.Added;
            run.ProfileRemoved += result.Removed;
            run.ProfileFailures = 0;
            ObserveProfile(state, list, result.ProfileId, result.Created);
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            RecordFailure(state, run, "profile sync", ex);
            CountProfileFailure(run);
        }
    }

    /// <summary>
    /// Creates or reactivates the copies that are missing, a batch at a time. Lists and streams
    /// are read again before each batch because the first batch for a large list can be minutes
    /// older than the last.
    /// </summary>
    private async Task CreateMissingAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        CopyChannels channels,
        CancellationToken cancellationToken)
    {
        // Every key gets one try per run. A creation that failed here may still have happened in
        // Dispatcharr, and only the next read of the hidden channels can tell.
        var attempted = new HashSet<CopyKey>();
        while (!run.Stopped)
        {
            var snapshot = GetUsableSnapshot(state.Backend.Id);
            if (snapshot is null
                || await ReadPlanAsync(state.Backend, snapshot, cancellationToken) is not { } plan)
            {
                return;
            }

            ForgetSkippedAfterRefresh(state, snapshot);
            SetListStatus(state, plan, copies);
            var batch = SelectMissing(state, plan, copies, attempted, _options.CreateBatchSize);
            if (batch.Count == 0)
            {
                return;
            }

            var ready = new List<ReadyCopy>(batch.Count);
            foreach (var wanted in batch)
            {
                attempted.Add(KeyOf(wanted));
                if (copies.TryGet(KeyOf(wanted), out var retired))
                {
                    if (channels.TryGetHidden(retired.CopyChannelId, out var intact)
                        && HasExactStreams(intact, wanted.StreamKey))
                    {
                        ready.Add(new ReadyCopy(wanted, retired.CopyChannelId, IsNew: false));
                    }

                    continue;
                }

                if (await CreateCopyChannelAsync(state, run, copies, channels, wanted, cancellationToken)
                    is { } channelId)
                {
                    ready.Add(new ReadyCopy(wanted, channelId, IsNew: true));
                }

                if (run.Stopped)
                {
                    break;
                }
            }

            if (ready.Count > 0)
            {
                await ActivateAsync(state, run, copies, plan, snapshot, ready, cancellationToken);
            }
        }
    }

    private async Task<int?> CreateCopyChannelAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        CopyChannels channels,
        WantedProviderCopy wanted,
        CancellationToken cancellationToken)
    {
        var groupReady = false;
        try
        {
            channels.GroupId ??= await EnsureCopyGroupAsync(state.Backend, cancellationToken);
            groupReady = true;

            var source = await _client.GetChannelDetailsAsync(state.Backend, wanted.SourceChannelId, cancellationToken);
            if (source is null)
            {
                state.Skipped.Add(KeyOf(wanted));
                return null;
            }

            await PaceCreationAsync(state, cancellationToken);
            var created = await _client.CreateHiddenChannelAsync(
                state.Backend,
                new DispatcharrCreateHiddenChannelRequest(
                    ProviderCopyChannelName.Format(source.EffectiveName, wanted.SourceChannelId, wanted.StreamKey),
                    source.EffectiveLogoId is > 0 ? source.EffectiveLogoId : null,
                    source.EffectiveStreamProfileId is > 0 ? source.EffectiveStreamProfileId : null,
                    channels.GroupId.Value,
                    wanted.OrderedStreamIds),
                cancellationToken);

            run.CreateFailures = 0;
            if (created.HiddenFromOutput && HasExactStreams(created, wanted.StreamKey))
            {
                run.Rejections = 0;
                channels.Add(created);
                return created.Id;
            }

            // Not what was asked for: never hand it out, but keep track of it so it is deleted.
            _logger.LogWarning(
                "Dispatcharr backend {BackendId} created copy channel {CopyChannelId} of channel {ChannelId} with other settings than requested; it will not be used",
                state.Backend.Id,
                created.Id,
                wanted.SourceChannelId);
            await RecordRetiredAsync(state, run, copies, wanted.SourceChannelId, created, cancellationToken);
            CountRejection(state, run, wanted);
        }
        catch (DispatcharrClientException ex) when (groupReady && ex.StatusCode == HttpStatusCode.BadRequest)
        {
            // Usually a stream that was deleted after the index was read.
            _logger.LogWarning(
                "Dispatcharr backend {BackendId} rejected a copy of channel {ChannelId}; trying again after the next refresh",
                state.Backend.Id,
                wanted.SourceChannelId);
            CountRejection(state, run, wanted);
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            RecordFailure(state, run, "copy creation", ex);
            run.CreateFailures++;
            run.Stopped |= run.CreateFailures >= _options.MaxConsecutiveFailures;
        }

        return null;
    }

    /// <summary>
    /// Enables the copies in the profile of every list that wants them and only then makes their
    /// rows active. A copy one of the profiles did not take stays inactive until the next run.
    /// </summary>
    private async Task ActivateAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        SyncPlan plan,
        ChannelStreamIndexSnapshot snapshot,
        List<ReadyCopy> ready,
        CancellationToken cancellationToken)
    {
        var refused = new HashSet<int>();
        var failed = false;
        foreach (var list in plan.Lists)
        {
            var channelIds = ready
                .Where(copy => list.Keys.Contains(KeyOf(copy.Wanted)))
                .Select(static copy => copy.ChannelId)
                .ToArray();
            if (channelIds.Length == 0)
            {
                continue;
            }

            try
            {
                var result = await _profiles.EnableCopiesAsync(state.Backend, list.List, channelIds, cancellationToken);
                refused.UnionWith(channelIds.Where(id => !result.EnabledChannelIds.Contains(id)));
                ObserveProfile(state, list, result.ProfileId, result.Created);
            }
            catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
            {
                RecordFailure(state, run, "profile update", ex);
                refused.UnionWith(channelIds);
                failed = true;
            }
        }

        if (failed)
        {
            CountProfileFailure(run);
        }
        else
        {
            run.ProfileFailures = 0;
        }

        var activated = new HashSet<CopyKey>();
        foreach (var copy in ready)
        {
            if (refused.Contains(copy.ChannelId))
            {
                continue;
            }

            copies.Set(await _copyStore.UpsertActiveProviderCopyAsync(
                state.Backend.Id,
                copy.Wanted.SourceChannelId,
                copy.Wanted.StreamKey,
                copy.ChannelId,
                cancellationToken));
            activated.Add(KeyOf(copy.Wanted));
            if (copy.IsNew)
            {
                run.Created++;
            }
            else
            {
                run.Reactivated++;
            }
        }

        // A profile sync for an admin save may have read the active copies before these were
        // among them and taken them out again, or filled the profile of a new list without them.
        // The lists are read after the rows were written, so this finds and corrects both.
        if (activated.Count == 0
            || await ReadPlanAsync(state.Backend, snapshot, cancellationToken) is not { } latest)
        {
            return;
        }

        SetListStatus(state, latest, copies);
        foreach (var list in latest.Lists)
        {
            if (list.Keys.Overlaps(activated))
            {
                await SyncProfileAsync(state, run, list, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Deletes copies that have been retired long enough. The resolver stopped handing them out
    /// when they were retired, so no new recording or stream can appear between the checks here
    /// and the deletion.
    /// </summary>
    private async Task DeleteRetiredAsync(
        BackendState state,
        SyncRun run,
        ChannelStreamIndexSnapshot? snapshot,
        CopyTable copies,
        CopyChannels channels,
        CancellationToken cancellationToken)
    {
        var backend = state.Backend;
        var retiredBefore = _clock.GetUtcNow() - _options.DeleteAfter;
        if (_activeStreams is null
            || await ReadPlanAsync(backend, snapshot, cancellationToken) is not { } plan)
        {
            return;
        }

        var candidates = new List<(ProviderCopyRecord Row, DateTimeOffset RetiredAt)>();
        foreach (var row in copies.Rows)
        {
            if (IsActive(row)
                || plan.Wanted.Contains(KeyOf(row))
                || !DateTimeOffset.TryParse(row.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var retiredAt)
                || retiredAt > retiredBefore
                || !channels.TryGetHidden(row.CopyChannelId, out var channel))
            {
                continue;
            }

            if (!channels.IsCopyChannel(channel, out var sourceChannelId) || sourceChannelId != row.SourceChannelId)
            {
                LogOncePerChannel(state, row.CopyChannelId, "was renamed or moved to another group and is not deleted");
                continue;
            }

            candidates.Add((row, retiredAt));
        }

        if (candidates.Count == 0
            || await ReadRecordedChannelIdsAsync(state, run, cancellationToken) is not { } recorded)
        {
            return;
        }

        var failures = 0;
        var deletable = candidates
            .Where(candidate => !recorded.Contains(candidate.Row.CopyChannelId))
            .OrderBy(static candidate => candidate.RetiredAt)
            .Select(static candidate => candidate.Row.CopyChannelId)
            .Where(id => !_activeStreams.HasStreamOnUpstreamChannel(backend.Id, id))
            .Take(_options.MaxDeletesPerRun);
        foreach (var copyChannelId in deletable)
        {
            try
            {
                // False means it was already gone; the row goes either way.
                await _client.DeleteChannelAsync(backend, copyChannelId, cancellationToken);
                await _copyStore.DeleteProviderCopyAsync(backend.Id, copyChannelId, cancellationToken);
                copies.Remove(copyChannelId);
                run.Deleted++;
                failures = 0;
            }
            catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
            {
                RecordFailure(state, run, "copy deletion", ex);
                if (++failures >= _options.MaxConsecutiveFailures)
                {
                    run.Stopped = true;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// The channels any recording refers to, whatever its status or owner, or null when they
    /// cannot be read and every copy must be kept. One read covers all candidates of a run.
    /// </summary>
    private async Task<IReadOnlySet<int>?> ReadRecordedChannelIdsAsync(
        BackendState state,
        SyncRun run,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ListRecordedChannelIdsAsync(state.Backend, cancellationToken);
        }
        catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
        {
            RecordFailure(state, run, "recordings read", ex);
            return null;
        }
    }

    /// <summary>
    /// Empties list profiles nobody has used for a while. They are never deleted: Dispatcharr
    /// would leave any user still on one without a profile, which allows every channel.
    /// </summary>
    private async Task EmptyUnusedProfilesAsync(
        BackendState state,
        SyncRun run,
        CopyTable copies,
        CancellationToken cancellationToken)
    {
        var backend = state.Backend;
        var profiles = await _client.ListChannelProfilesAsync(backend, cancellationToken);
        var lists = await _copyStore.ListEffectiveProviderListsAsync(backend.Id, cancellationToken);
        var usedNames = GetProfileNames(lists);
        var now = _clock.GetUtcNow();

        var unusedSince = new Dictionary<int, DateTimeOffset>();
        foreach (var profile in profiles)
        {
            if (!ProviderProfileService.IsManagedProfileName(profile.Name)
                || usedNames.Contains(profile.Name)
                || profile.ChannelIds.Count == 0)
            {
                continue;
            }

            var since = state.ProfileUnusedSince.GetValueOrDefault(profile.Id, now);
            unusedSince[profile.Id] = since;
            if (now - since < _options.EmptyProfileAfter)
            {
                continue;
            }

            try
            {
                run.ProfileRemoved += await _profiles.EmptyProfileIfUnusedAsync(
                    backend,
                    profile.Id,
                    async token => !GetProfileNames(await _copyStore.ListEffectiveProviderListsAsync(backend.Id, token))
                        .Contains(profile.Name),
                    cancellationToken);
            }
            catch (Exception ex) when (!IsCancellation(ex, cancellationToken))
            {
                RecordFailure(state, run, "profile clean-up", ex);
            }
        }

        state.ProfileUnusedSince = unusedSince;
        if (lists.Count == 0 && copies.Count == 0 && unusedSince.Count == 0)
        {
            state.CleanupPending = false;
        }
    }

    private async Task<int> EnsureCopyGroupAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken)
    {
        try
        {
            var created = await _client.CreateChannelGroupAsync(
                backend,
                ProviderCopyChannelName.GroupName,
                cancellationToken);
            return created.Id;
        }
        catch (DispatcharrClientException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            // It may exist by now; group names are unique.
            var groups = await _client.GetCategoriesAsync(backend, cancellationToken);
            if (FindCopyGroupId(groups) is { } groupId)
            {
                return groupId;
            }

            throw;
        }
    }

    private async Task PaceCreationAsync(BackendState state, CancellationToken cancellationToken)
    {
        var wait = state.NextCreateAt - _clock.GetUtcNow();
        if (wait > TimeSpan.Zero)
        {
            // Capped so a clock that was set back cannot stop creation.
            await Task.Delay(
                wait < _options.MinCreateInterval ? wait : _options.MinCreateInterval,
                _clock,
                cancellationToken);
        }

        state.NextCreateAt = _clock.GetUtcNow() + _options.MinCreateInterval;
    }

    private ChannelStreamIndexSnapshot? GetUsableSnapshot(string backendId) =>
        _streamIndex.GetSnapshot(backendId) is { Stale: false, Channels.Count: > 0 } snapshot ? snapshot : null;

    /// <summary>
    /// Returns false while the channel list is less than half of the last accepted one, until
    /// enough refreshes in a row say the same.
    /// </summary>
    private bool AcceptSnapshotSize(BackendState state, ChannelStreamIndexSnapshot snapshot)
    {
        var count = snapshot.Channels.Count;
        if (state.AcceptedChannelCount is { } accepted && count * 2 < accepted)
        {
            if (state.SmallRefreshes == 0 || state.LastSmallRefreshAt != snapshot.RefreshedAtUtc)
            {
                state.SmallRefreshes++;
                state.LastSmallRefreshAt = snapshot.RefreshedAtUtc;
            }

            if (state.SmallRefreshes < _options.SmallSnapshotConfirmations)
            {
                _logger.LogWarning(
                    "Backend {BackendId} lists {ChannelCount} channels, down from {AcceptedCount}; not retiring or deleting copies yet",
                    state.Backend.Id,
                    count,
                    accepted);
                return false;
            }
        }

        state.AcceptedChannelCount = count;
        state.SmallRefreshes = 0;
        return true;
    }

    /// <summary>Reads the lists again. Null when lists are in use but there are no streams to judge them by.</summary>
    private async Task<SyncPlan?> ReadPlanAsync(
        DispatcharrBackendConfig backend,
        ChannelStreamIndexSnapshot? snapshot,
        CancellationToken cancellationToken)
    {
        var lists = await _copyStore.ListEffectiveProviderListsAsync(backend.Id, cancellationToken);
        return lists.Count > 0 && snapshot is null ? null : CreatePlan(backend, lists, snapshot);
    }

    private static SyncPlan CreatePlan(
        DispatcharrBackendConfig backend,
        IReadOnlyList<ProviderList> lists,
        ChannelStreamIndexSnapshot? snapshot)
    {
        var plans = new List<ListPlan>(lists.Count);
        var allKeys = new HashSet<CopyKey>();
        foreach (var list in lists)
        {
            if (list.AllowsNothing)
            {
                continue;
            }

            var wanted = ProviderChannelResolver.GetWantedCopies(backend.Providers, list, snapshot);
            var keys = wanted.Select(KeyOf).ToHashSet();
            allKeys.UnionWith(keys);
            plans.Add(new ListPlan(list, ProviderProfileService.FormatProfileName(list), wanted, keys));
        }

        return new SyncPlan(plans, allKeys);
    }

    /// <summary>
    /// Picks up to <paramref name="limit"/> wanted copies without an active row, from the lists
    /// with the fewest of them first so that most lists are complete soon.
    /// </summary>
    private static List<WantedProviderCopy> SelectMissing(
        BackendState state,
        SyncPlan plan,
        CopyTable copies,
        HashSet<CopyKey>? attempted,
        int limit)
    {
        var missingByList = plan.Lists
            .Select(list => list.Wanted
                .Where(wanted =>
                {
                    var key = KeyOf(wanted);
                    return !(copies.TryGet(key, out var row) && IsActive(row))
                        && attempted?.Contains(key) != true
                        && !state.Skipped.Contains(key);
                })
                .ToList())
            .OrderBy(static missing => missing.Count);

        var selected = new List<WantedProviderCopy>();
        var seen = new HashSet<CopyKey>();
        foreach (var missing in missingByList)
        {
            foreach (var wanted in missing)
            {
                if (selected.Count >= limit)
                {
                    return selected;
                }

                if (seen.Add(KeyOf(wanted)))
                {
                    selected.Add(wanted);
                }
            }
        }

        return selected;
    }

    private static void ForgetSkippedAfterRefresh(BackendState state, ChannelStreamIndexSnapshot snapshot)
    {
        if (state.SkippedRefreshAt != snapshot.RefreshedAtUtc)
        {
            state.SkippedRefreshAt = snapshot.RefreshedAtUtc;
            state.Skipped.Clear();
        }
    }

    private void CountRejection(BackendState state, SyncRun run, WantedProviderCopy wanted)
    {
        state.Skipped.Add(KeyOf(wanted));
        if (++run.Rejections >= _options.MaxConsecutiveRejections)
        {
            run.Error ??= "copy creation: channels rejected";
            run.Stopped = true;
        }
    }

    private void CountProfileFailure(SyncRun run)
    {
        run.ProfileFailures++;
        run.Stopped |= run.ProfileFailures >= _options.MaxConsecutiveFailures;
    }

    /// <summary>Logs and keeps the kind of failure only; messages can contain server addresses.</summary>
    private void RecordFailure(BackendState state, SyncRun run, string step, Exception ex)
    {
        var reason = ex is DispatcharrClientException { StatusCode: { } statusCode }
            ? $"HTTP {(int)statusCode}"
            : ex.GetType().Name;
        run.Error ??= $"{step}: {reason}";

        if (ex is DispatcharrClientException or ProviderProfileUnavailableException or HttpRequestException or IOException or JsonException)
        {
            _logger.LogWarning(
                "Provider copy sync step '{Step}' failed on backend {BackendId}: {Reason}",
                step,
                state.Backend.Id,
                reason);
        }
        else
        {
            _logger.LogError(
                ex,
                "Unexpected error in provider copy sync step '{Step}' on backend {BackendId}",
                step,
                state.Backend.Id);
        }
    }

    private void LogOncePerChannel(BackendState state, int channelId, string problem)
    {
        if (state.LoggedChannels.Add(channelId))
        {
            _logger.LogWarning(
                "Copy channel {CopyChannelId} on backend {BackendId} {Problem}",
                channelId,
                state.Backend.Id,
                problem);
        }
    }

    private void ObserveProfile(BackendState state, ListPlan list, int profileId, bool created)
    {
        int? previous = state.ProfileIds.TryGetValue(list.ProfileName, out var known) ? known : null;
        state.ProfileIds[list.ProfileName] = profileId;
        lock (state.Gate)
        {
            state.ListStatus = state.ListStatus
                .Select(status => status.List == list.List ? status with { ProfileId = profileId } : status)
                .ToArray();
        }

        if ((!created && (previous is null || previous == profileId)) || ListProfileChanged is not { } handler)
        {
            return;
        }

        var args = new ProviderListProfileChangedEventArgs(state.Backend.Id, list.List, previous, profileId);
        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<ProviderListProfileChangedEventArgs>)subscriber)(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "ProviderCopySyncService.ListProfileChanged subscriber threw for backend {BackendId}",
                    state.Backend.Id);
            }
        }
    }

    /// <summary>Tells the subscribers about copies activated or retired since the last report of this run.</summary>
    private void ReportCopyChanges(BackendState state, SyncRun run)
    {
        var changes = run.Created + run.Reactivated + run.Retired;
        if (changes == run.ReportedChanges)
        {
            return;
        }

        run.ReportedChanges = changes;
        if (CopiesChanged is not { } handler)
        {
            return;
        }

        var args = new ProviderCopiesChangedEventArgs(state.Backend.Id);
        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<ProviderCopiesChangedEventArgs>)subscriber)(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "ProviderCopySyncService.CopiesChanged subscriber threw for backend {BackendId}",
                    state.Backend.Id);
            }
        }
    }

    private static void SetListStatus(BackendState state, SyncPlan plan, CopyTable copies)
    {
        var lists = plan.Lists
            .Select(list => new ProviderCopyListStatus(
                list.List,
                state.ProfileIds.TryGetValue(list.ProfileName, out var profileId) ? profileId : null,
                list.Wanted.Count,
                list.Keys.Count(key => copies.TryGet(key, out var row) && IsActive(row))))
            .ToArray();
        lock (state.Gate)
        {
            state.ListStatus = lists;
        }
    }

    private void FinishRun(BackendState state, SyncRun run)
    {
        DateTimeOffset? retryAt;
        lock (state.Gate)
        {
            state.LastRunAt = _clock.GetUtcNow();
            state.LastError = run.Error;
            if (!run.Stopped)
            {
                if (run.Error is null)
                {
                    state.BackoffCount = 0;
                }

                return;
            }

            var delay = _options.BackoffDelays[Math.Min(state.BackoffCount, _options.BackoffDelays.Count - 1)];
            state.BackoffCount++;
            state.BackoffUntil = retryAt = state.LastRunAt + delay;
            state.BackoffTimer = _clock.CreateTimer(
                _ => EndBackoff(state),
                state: null,
                delay,
                Timeout.InfiniteTimeSpan);
        }

        if (run.StopLogged)
        {
            return;
        }

        _logger.LogWarning(
            "Provider copy sync on backend {BackendId} stopped after repeated failures; trying again at {RetryAt:O}",
            state.Backend.Id,
            retryAt);
    }

    private static void EndBackoff(BackendState state)
    {
        lock (state.Gate)
        {
            state.BackoffUntil = null;
            state.BackoffTimer?.Dispose();
            state.BackoffTimer = null;
        }

        RequestRun(state);
    }

    private static void RequestRun(BackendState state)
    {
        TaskCompletionSource? toWake = null;
        lock (state.Gate)
        {
            state.RunRequested = true;
            if (state.BackoffUntil is null)
            {
                toWake = state.Waiter;
                state.Waiter = null;
            }
        }

        toWake?.TrySetResult();
    }

    private void OnRefreshCompleted(object? sender, ChannelStreamIndexRefreshCompletedEventArgs args)
    {
        if (!_backends.TryGetValue(args.BackendId, out var state))
        {
            return;
        }

        if (args.Succeeded)
        {
            RequestRun(state);
        }
        else
        {
            Volatile.Write(ref state.RefreshFailed, 1);
        }
    }

    private static HashSet<string> GetProfileNames(IReadOnlyList<ProviderList> lists) =>
        lists.Where(static list => !list.AllowsNothing)
            .Select(ProviderProfileService.FormatProfileName)
            .ToHashSet(StringComparer.Ordinal);

    private static int? FindCopyGroupId(IReadOnlyList<DispatcharrCategory> groups) =>
        groups.FirstOrDefault(static group =>
            string.Equals(group.Name, ProviderCopyChannelName.GroupName, StringComparison.Ordinal))?.Id;

    /// <summary>
    /// The key of the streams <paramref name="channel"/> really has if no other row uses it,
    /// otherwise one that belongs to this copy channel alone.
    /// </summary>
    private static string GetFreeKey(
        CopyTable copies,
        int sourceChannelId,
        int copyChannelId,
        DispatcharrHiddenChannel? channel)
    {
        if (channel is { StreamIds.Count: > 0 })
        {
            var key = ProviderStreamKey.Format(channel.StreamIds);
            if (!copies.TryGet(new CopyKey(sourceChannelId, key), out _))
            {
                return key;
            }
        }

        return ProviderStreamKey.ForReplacedCopy(copyChannelId);
    }

    private static bool HasExactStreams(DispatcharrHiddenChannel channel, string streamKey) =>
        channel.StreamIds.Count > 0
        && string.Equals(ProviderStreamKey.Format(channel.StreamIds), streamKey, StringComparison.Ordinal);

    private static bool HasOtherStreams(IReadOnlyList<int> streamIds, string streamKey)
    {
        var expected = streamKey.Split(',');
        return streamIds.Any(id => !expected.Contains(id.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal));
    }

    private static bool IsActive(ProviderCopyRecord row) =>
        string.Equals(row.State, ProviderCopyStates.Active, StringComparison.Ordinal);

    private static bool IsCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && cancellationToken.IsCancellationRequested;

    private static CopyKey KeyOf(ProviderCopyRecord row) => new(row.SourceChannelId, row.StreamKey);

    private static CopyKey KeyOf(WantedProviderCopy wanted) => new(wanted.SourceChannelId, wanted.StreamKey);

    private readonly record struct CopyKey(int SourceChannelId, string StreamKey);

    private readonly record struct ReadyCopy(WantedProviderCopy Wanted, int ChannelId, bool IsNew);

    private sealed record ListPlan(
        ProviderList List,
        string ProfileName,
        IReadOnlyList<WantedProviderCopy> Wanted,
        HashSet<CopyKey> Keys);

    private sealed record SyncPlan(IReadOnlyList<ListPlan> Lists, HashSet<CopyKey> Wanted)
    {
        public static SyncPlan Empty { get; } = new([], []);
    }

    /// <summary>The run's view of <c>provider_copies</c>, updated along with every write.</summary>
    private sealed class CopyTable
    {
        private readonly Dictionary<int, ProviderCopyRecord> _byChannelId = [];
        private readonly Dictionary<CopyKey, ProviderCopyRecord> _byKey = [];

        public CopyTable(IReadOnlyList<ProviderCopyRecord> rows)
        {
            foreach (var row in rows)
            {
                Set(row);
            }
        }

        public int Count => _byChannelId.Count;

        public IReadOnlyCollection<ProviderCopyRecord> Rows => _byChannelId.Values;

        public bool Contains(int copyChannelId) => _byChannelId.ContainsKey(copyChannelId);

        public bool TryGet(CopyKey key, out ProviderCopyRecord row) => _byKey.TryGetValue(key, out row!);

        public void Set(ProviderCopyRecord row)
        {
            Remove(row.CopyChannelId);
            _byChannelId[row.CopyChannelId] = row;
            _byKey[KeyOf(row)] = row;
        }

        public void Rekey(int copyChannelId, string streamKey) =>
            Set(_byChannelId[copyChannelId] with { StreamKey = streamKey });

        public void Remove(int copyChannelId)
        {
            if (_byChannelId.Remove(copyChannelId, out var row))
            {
                _byKey.Remove(KeyOf(row));
            }
        }
    }

    /// <summary>The hidden channels read at the start of the run plus those it created.</summary>
    private sealed class CopyChannels
    {
        private readonly Dictionary<int, DispatcharrHiddenChannel> _hidden = [];

        public CopyChannels(IReadOnlyList<DispatcharrHiddenChannel> channels, int? groupId)
        {
            GroupId = groupId;
            foreach (var channel in channels)
            {
                if (channel.HiddenFromOutput)
                {
                    _hidden[channel.Id] = channel;
                }
            }
        }

        public int? GroupId { get; set; }

        public IReadOnlyCollection<DispatcharrHiddenChannel> Hidden => _hidden.Values;

        public bool TryGetHidden(int channelId, out DispatcharrHiddenChannel channel) =>
            _hidden.TryGetValue(channelId, out channel!);

        public void Add(DispatcharrHiddenChannel channel) => _hidden[channel.Id] = channel;

        /// <summary>Whether the channel is one of ours: hidden, in our group, and carrying our marker.</summary>
        public bool IsCopyChannel(DispatcharrHiddenChannel channel, out int sourceChannelId)
        {
            sourceChannelId = 0;
            return channel.HiddenFromOutput
                && GroupId is { } groupId
                && channel.ChannelGroupId == groupId
                && ProviderCopyChannelName.TryParseSourceChannelId(channel.Name, out sourceChannelId);
        }
    }

    private sealed class SyncRun
    {
        public int Created;
        public int Reactivated;
        public int Recorded;
        public int Retired;
        public int Forgotten;
        public int Deleted;
        public int ProfileAdded;
        public int ProfileRemoved;

        public int CreateFailures;
        public int Rejections;
        public int ProfileFailures;
        public string? Error;

        /// <summary>Copy changes the subscribers already know about.</summary>
        public int ReportedChanges;

        /// <summary>Too many failures in a row, or an incomplete channel list: end the run and back off.</summary>
        public bool Stopped;

        /// <summary>The reason for stopping has its own log entry.</summary>
        public bool StopLogged;

        public bool HasChanges =>
            (Created | Reactivated | Recorded | Retired | Forgotten | Deleted | ProfileAdded | ProfileRemoved) != 0;
    }

    private sealed class BackendState(DispatcharrBackendConfig backend)
    {
        public DispatcharrBackendConfig Backend { get; } = backend;

        // Set by index events, read by the next run.
        public int RefreshFailed;

        // Guarded by Gate. A run is requested from the start so that startup counts as a trigger.
        public readonly object Gate = new();
        public bool RunRequested = true;
        public bool Running;
        public TaskCompletionSource? Waiter;
        public TaskCompletionSource? IdleWaiter;
        public int BackoffCount;
        public DateTimeOffset? BackoffUntil;
        public ITimer? BackoffTimer;
        public DateTimeOffset? LastRunAt;
        public string? LastError;
        public IReadOnlyList<ProviderCopyListStatus> ListStatus = [];

        // Used only by the one run at a time. Lost on a restart, which only makes clean-up later.
        public bool CleanupPending;
        public bool HiddenListIncomplete;
        public int? AcceptedChannelCount;
        public int SmallRefreshes;
        public DateTimeOffset LastSmallRefreshAt;
        public DateTimeOffset? LastAcceptedRunAt;
        public DateTimeOffset NextCreateAt;
        public Dictionary<int, TimeSpan> UnwantedFor = [];
        public Dictionary<int, DateTimeOffset> ProfileUnusedSince = [];
        public DateTimeOffset SkippedRefreshAt;
        public readonly HashSet<CopyKey> Skipped = [];
        public readonly Dictionary<string, int> ProfileIds = new(StringComparer.Ordinal);
        public readonly HashSet<int> LoggedChannels = [];
    }
}
