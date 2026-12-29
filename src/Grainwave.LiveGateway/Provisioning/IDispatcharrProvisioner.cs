// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;

namespace Grainwave.LiveGateway.Provisioning;

/// <summary>
/// A named upstream provider within a backend, grouping one or more Dispatcharr M3U account ids.
/// </summary>
public sealed record DispatcharrProviderConfig(
    string Id,
    string Name,
    IReadOnlyList<int> M3uAccountIds);

/// <summary>
/// A Dispatcharr backend configured from <c>GRAINWAVE_BACKENDS_FILE</c>. Never stored in
/// or edited through SQLite.
/// </summary>
public sealed record DispatcharrBackendConfig(
    string Id,
    string Name,
    string BaseUrl,
    string AdminApiKeyFile,
    int ChannelProfileId,
    IReadOnlyDictionary<string, int>? OutputProfiles = null,
    bool LivePause = false,
    IReadOnlyList<DispatcharrProviderConfig>? Providers = null);

/// <param name="KeepCredentials">
/// Fail before any write to the user when the account is missing or has lost its credentials,
/// instead of creating or rotating them. For callers that are not prepared to store new ones.
/// </param>
public sealed record DispatcharrEnsureUserRequest(
    string SiloUserId,
    string Username,
    int StreamLimit,
    int? ExistingDispatcharrUserId,
    string? ExistingDispatcharrUsername,
    bool HasExistingCredentials,
    ProviderList? EffectiveProviderList = null,
    bool KeepCredentials = false);

public sealed record DispatcharrProvisionedAccount(
    int DispatcharrUserId,
    string DispatcharrUsername,
    string? ApiKey,
    string? XcPassword);

public sealed record DispatcharrDisableUserRequest(
    string SiloUserId,
    int? DispatcharrUserId,
    string? DispatcharrUsername);

/// <summary>
/// Per-user Dispatcharr provisioning contract implemented by task 14. Task 13 registers
/// a fail-closed placeholder and fakes it in <c>AdminApiTests</c>.
/// </summary>
public interface IDispatcharrProvisioner
{
    Task<DispatcharrProvisionedAccount> EnsureUserAsync(
        DispatcharrEnsureUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default);

    Task DisableUserAsync(
        DispatcharrDisableUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default);
}

public sealed class ProvisionerNotConfiguredException()
    : InvalidOperationException("Dispatcharr provisioning is not configured in this gateway build.");

public sealed class ProvisionerUnavailableException(
    string message,
    Exception? innerException = null,
    int? partialDispatcharrUserId = null,
    string? partialDispatcharrUsername = null,
    bool remoteWriteAttempted = true)
    : Exception(message, innerException)
{
    public int? PartialDispatcharrUserId { get; } = partialDispatcharrUserId;

    public string? PartialDispatcharrUsername { get; } = partialDispatcharrUsername;

    public bool RemoteWriteAttempted { get; } = remoteWriteAttempted;
}

/// <summary>
/// Fail-closed placeholder until task 14 wires the live Dispatcharr client and provisioner.
/// </summary>
public sealed class UnconfiguredDispatcharrProvisioner : IDispatcharrProvisioner
{
    public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
        DispatcharrEnsureUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default) =>
        throw new ProvisionerNotConfiguredException();

    public Task DisableUserAsync(
        DispatcharrDisableUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default) =>
        throw new ProvisionerNotConfiguredException();
}
