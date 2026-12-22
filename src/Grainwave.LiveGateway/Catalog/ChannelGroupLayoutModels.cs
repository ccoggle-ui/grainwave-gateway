// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Per-backend viewer-facing channel group layout document.
/// </summary>
public sealed record ChannelGroupLayoutDocument(
    IReadOnlyList<ChannelGroupOverride> Groups,
    IReadOnlyList<MergedChannelGroup> MergedGroups,
    IReadOnlyList<ChannelGroupNameRule> NameRules)
{
    public static readonly ChannelGroupLayoutDocument Empty = new([], [], []);

    [JsonIgnore]
    public bool IsEmpty => Groups.Count == 0 && MergedGroups.Count == 0 && NameRules.Count == 0;
}

/// <summary>
/// Per-Dispatcharr-group display, ordering, merge, and sports-only overrides.
/// </summary>
public sealed record ChannelGroupOverride(
    int GroupId,
    string? DisplayName = null,
    int? Position = null,
    int? MergeTargetId = null,
    bool SportsOnly = false);

/// <summary>
/// Synthetic merged group with a server-allocated, never-reused negative identifier.
/// </summary>
public sealed record MergedChannelGroup(
    int? Id,
    string Name,
    int? Position = null,
    bool SportsOnly = false);

public static class ChannelGroupNameRuleMatchTypes
{
    public const string Prefix = "prefix";
    public const string Exact = "exact";
}

/// <summary>
/// Dynamic rule that routes raw Dispatcharr groups matching <see cref="Pattern"/> to
/// <see cref="MergeTargetId"/> without requiring an admin edit when new groups appear.
/// </summary>
public sealed record ChannelGroupNameRule(
    string Match,
    string Pattern,
    int MergeTargetId);

/// <summary>
/// Persisted per-backend channel group layout with monotonic revision and strong ETag.
/// </summary>
public sealed record StoredChannelGroupLayout(
    string BackendId,
    ChannelGroupLayoutDocument Document,
    long Revision,
    string ETag,
    string? UpdatedAt);

public enum ChannelGroupLayoutPutStatus
{
    Succeeded,
    Conflict,
    ValidationFailed,
}

public sealed record ChannelGroupLayoutPutResult(
    ChannelGroupLayoutPutStatus Status,
    StoredChannelGroupLayout? Layout = null,
    IReadOnlyList<string>? Errors = null,
    long? CurrentRevision = null,
    string? CurrentETag = null)
{
    public static ChannelGroupLayoutPutResult Succeeded(StoredChannelGroupLayout layout) =>
        new(ChannelGroupLayoutPutStatus.Succeeded, Layout: layout);

    public static ChannelGroupLayoutPutResult Conflict(long currentRevision, string currentETag) =>
        new(
            ChannelGroupLayoutPutStatus.Conflict,
            CurrentRevision: currentRevision,
            CurrentETag: currentETag);

    public static ChannelGroupLayoutPutResult ValidationFailed(IReadOnlyList<string> errors) =>
        new(ChannelGroupLayoutPutStatus.ValidationFailed, Errors: errors);
}

/// <summary>
/// Live raw Dispatcharr group summary exposed to the admin layout editor.
/// </summary>
public sealed record RawChannelGroupSummary(
    int Id,
    string Name,
    int Order,
    int ChannelCount);

/// <summary>
/// Combined stored layout and live raw groups for the admin group-layout editor.
/// </summary>
public sealed record ChannelGroupLayoutEditorState(
    StoredChannelGroupLayout Layout,
    IReadOnlyList<RawChannelGroupSummary> RawGroups,
    bool CatalogAvailable,
    bool CatalogStale);

/// <summary>
/// Persistence contract for per-backend channel group layouts and synthetic negative group IDs.
/// </summary>
public interface IChannelGroupLayoutStore
{
    Task<StoredChannelGroupLayout> GetLayoutAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Fast in-memory read used by <see cref="IChannelLayoutProjection"/> on viewer-facing
    /// catalog requests; kept in sync with committed writes and preloaded on store init.
    /// </summary>
    StoredChannelGroupLayout GetLayoutSnapshot(string backendId);

    Task<ChannelGroupLayoutPutResult> PutLayoutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        long expectedRevision,
        IReadOnlySet<int>? knownRawGroupIds = null,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default);

    Task<ChannelGroupLayoutPutResult> PutLayoutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? knownRawGroupIds = null,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// High-level admin service for reading, validating, and updating per-backend channel group layouts.
/// </summary>
public interface IChannelGroupLayoutService
{
    Task<StoredChannelGroupLayout> GetAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<ChannelGroupLayoutEditorState> GetEditorStateAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    IReadOnlyList<RawChannelGroupSummary> ListLiveRawGroups(string backendId);

    Task<ChannelGroupLayoutPutResult> PutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        long expectedRevision,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default);

    Task<ChannelGroupLayoutPutResult> PutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        IfMatchCondition ifMatch,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default);
}
