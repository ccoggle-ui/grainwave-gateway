// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Providers;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Provisioning;

/// <summary>
/// Idempotent least-privilege Dispatcharr per-user provisioner (<c>grainwave_&lt;siloUserId&gt;</c>,
/// <c>user_level = 1</c>, <c>dvr_access = "none"</c>). Never grants admin privileges and never
/// mutates non-<c>grainwave_</c> accounts.
/// </summary>
public sealed partial class DispatcharrProvisioner : IDispatcharrProvisioner
{
    internal const string UsernamePrefix = "grainwave_";
    internal const int StandardUserLevel = 1;
    internal const int AdminUserLevel = 10;
    internal const int PasswordLength = 32;
    internal const int XcPasswordLength = 24;
    internal const string SafeCredentialAlphabet =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._@-";

    private readonly IDispatcharrClient _client;
    private readonly ILogger<DispatcharrProvisioner> _logger;
    private readonly IProviderProfileService? _providerProfiles;

    public DispatcharrProvisioner(
        IDispatcharrClient client,
        ILogger<DispatcharrProvisioner> logger,
        IProviderProfileService? providerProfiles = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _providerProfiles = providerProfiles;
    }

    public async Task<DispatcharrProvisionedAccount> EnsureUserAsync(
        DispatcharrEnsureUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(backend);

        var remoteWriteAttempted = false;
        try
        {
            return await EnsureUserCoreAsync(
                user,
                backend,
                onBeforeRemoteWrite: () => remoteWriteAttempted = true,
                cancellationToken);
        }
        catch (Exception ex) when (ex is DispatcharrClientException or ProviderProfileUnavailableException)
        {
            throw new ProvisionerUnavailableException(
                ex.Message,
                ex,
                remoteWriteAttempted: remoteWriteAttempted);
        }
    }

    private async Task<DispatcharrProvisionedAccount> EnsureUserCoreAsync(
        DispatcharrEnsureUserRequest user,
        DispatcharrBackendConfig backend,
        Action onBeforeRemoteWrite,
        CancellationToken cancellationToken)
    {
        string expectedUsername;
        try
        {
            expectedUsername = BuildGrainwaveUsername(user.SiloUserId);
            EnsureSafeStoredUsername(user.ExistingDispatcharrUsername, expectedUsername);
        }
        catch (ProvisionerUnavailableException ex) when (ex.RemoteWriteAttempted)
        {
            throw new ProvisionerUnavailableException(
                ex.Message,
                ex.InnerException,
                ex.PartialDispatcharrUserId,
                ex.PartialDispatcharrUsername,
                remoteWriteAttempted: false);
        }

        var targetProfileId = await ResolveTargetProfileIdAsync(user, backend, cancellationToken);

        var existingRemote = await _client.GetUserByUsernameAsync(backend, expectedUsername, cancellationToken);
        if (user.KeepCredentials
            && !(user.HasExistingCredentials && existingRemote is not null && HasRemoteCredentials(existingRemote)))
        {
            throw new ProvisionerUnavailableException(
                $"Dispatcharr account '{expectedUsername}' on backend '{backend.Id}' is missing or has no credentials.",
                remoteWriteAttempted: false);
        }

        if (existingRemote is null)
        {
            var password = GenerateSafeSecret(PasswordLength);
            var xcPassword = GenerateSafeSecret(XcPasswordLength);

            onBeforeRemoteWrite();
            var created = await _client.CreateUserAsync(
                backend,
                new DispatcharrCreateUserRequest(
                    expectedUsername,
                    password,
                    StandardUserLevel,
                    [targetProfileId],
                    user.StreamLimit,
                    xcPassword,
                    DvrAccess: "none"),
                cancellationToken);

            EnsureGrainwaveNonAdmin(created, expectedUsername);
            var createdUserId = RequirePositiveUserId(created, backend);

            string apiKey;
            try
            {
                apiKey = await _client.GenerateApiKeyAsync(
                    backend,
                    createdUserId,
                    expectedUsername,
                    password,
                    cancellationToken);
            }
            catch (DispatcharrClientException ex)
            {
                var cleared = ex.StatusCode is not null
                    && await TryClearXcPasswordAsync(backend, createdUserId);
                if (!cleared)
                {
                    throw new ProvisionerUnavailableException(
                        ex.Message,
                        ex,
                        createdUserId,
                        created.Username);
                }

                throw;
            }

            _logger.LogInformation(
                "Provisioned Dispatcharr user {DispatcharrUsername} (id={DispatcharrUserId}) on backend {BackendId}",
                created.Username,
                createdUserId,
                backend.Id);

            return new DispatcharrProvisionedAccount(
                createdUserId,
                created.Username,
                apiKey,
                xcPassword);
        }

        int existingRemoteId;
        try
        {
            EnsureGrainwaveNonAdmin(existingRemote, expectedUsername);
            existingRemoteId = RequirePositiveUserId(existingRemote, backend);
        }
        catch (ProvisionerUnavailableException ex) when (ex.RemoteWriteAttempted)
        {
            throw new ProvisionerUnavailableException(
                ex.Message,
                ex.InnerException,
                ex.PartialDispatcharrUserId,
                ex.PartialDispatcharrUsername,
                remoteWriteAttempted: false);
        }

        if (user.HasExistingCredentials && HasRemoteCredentials(existingRemote))
        {
            if (NeedsMetadataSync(existingRemote, targetProfileId, user.StreamLimit))
            {
                onBeforeRemoteWrite();
                var synced = await _client.UpdateUserAsync(
                    backend,
                    existingRemoteId,
                    new DispatcharrUpdateUserRequest(
                        UserLevel: StandardUserLevel,
                        ChannelProfiles: [targetProfileId],
                        StreamLimit: user.StreamLimit,
                        CustomProperties: new Dictionary<string, object?>
                        {
                            ["dvr_access"] = "none",
                        }),
                    cancellationToken);

                EnsureGrainwaveNonAdmin(synced, expectedUsername);
                var syncedUserId = RequirePositiveUserId(synced, backend);

                _logger.LogInformation(
                    "Synchronized Dispatcharr metadata for {DispatcharrUsername} (id={DispatcharrUserId}) on backend {BackendId}",
                    synced.Username,
                    syncedUserId,
                    backend.Id);

                return new DispatcharrProvisionedAccount(
                    syncedUserId,
                    synced.Username,
                    ApiKey: null,
                    XcPassword: null);
            }

            return new DispatcharrProvisionedAccount(
                existingRemoteId,
                existingRemote.Username,
                ApiKey: null,
                XcPassword: null);
        }

        // Re-enable (or adoption of an existing grainwave_ user when SQLite lacks secrets):
        // update via PATCH (no create POST) with a fresh xc_password and generate a fresh API key.
        var rotatedXcPassword = GenerateSafeSecret(XcPasswordLength);
        onBeforeRemoteWrite();
        var updated = await _client.UpdateUserAsync(
            backend,
            existingRemoteId,
            new DispatcharrUpdateUserRequest(
                UserLevel: StandardUserLevel,
                ChannelProfiles: [targetProfileId],
                StreamLimit: user.StreamLimit,
                CustomProperties: new Dictionary<string, object?>
                {
                    ["xc_password"] = rotatedXcPassword,
                    ["dvr_access"] = "none",
                }),
            cancellationToken);

        EnsureGrainwaveNonAdmin(updated, expectedUsername);
        var updatedUserId = RequirePositiveUserId(updated, backend);

        string rotatedApiKey;
        try
        {
            rotatedApiKey = await _client.GenerateApiKeyAsync(
                backend,
                updatedUserId,
                cancellationToken: cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            var cleared = ex.StatusCode is not null
                && await TryClearXcPasswordAsync(backend, updatedUserId);
            if (!cleared)
            {
                throw new ProvisionerUnavailableException(
                    ex.Message,
                    ex,
                    updatedUserId,
                    updated.Username);
            }

            throw;
        }

        _logger.LogInformation(
            "Rotated credentials for Dispatcharr user {DispatcharrUsername} (id={DispatcharrUserId}) on backend {BackendId}",
            updated.Username,
            updatedUserId,
            backend.Id);

        return new DispatcharrProvisionedAccount(
            updatedUserId,
            updated.Username,
            rotatedApiKey,
            rotatedXcPassword);
    }

    public async Task DisableUserAsync(
        DispatcharrDisableUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(backend);

        var remoteWriteAttempted = false;
        try
        {
            await DisableUserCoreAsync(
                user,
                backend,
                onBeforeRemoteWrite: () => remoteWriteAttempted = true,
                cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            throw new ProvisionerUnavailableException(
                ex.Message,
                ex,
                remoteWriteAttempted: remoteWriteAttempted);
        }
    }

    private async Task DisableUserCoreAsync(
        DispatcharrDisableUserRequest user,
        DispatcharrBackendConfig backend,
        Action onBeforeRemoteWrite,
        CancellationToken cancellationToken)
    {
        string expectedUsername;
        try
        {
            expectedUsername = BuildGrainwaveUsername(user.SiloUserId);
            EnsureSafeStoredUsername(user.DispatcharrUsername, expectedUsername);

            if (user.DispatcharrUserId is int knownUserId && knownUserId <= 0)
            {
                throw new ProvisionerUnavailableException(
                    $"Refusing to disable invalid Dispatcharr user id {knownUserId} on backend '{backend.Id}'.",
                    remoteWriteAttempted: false);
            }
        }
        catch (ProvisionerUnavailableException ex) when (ex.RemoteWriteAttempted)
        {
            throw new ProvisionerUnavailableException(
                ex.Message,
                ex.InnerException,
                ex.PartialDispatcharrUserId,
                ex.PartialDispatcharrUsername,
                remoteWriteAttempted: false);
        }

        var targetUserId = await ResolveDisableTargetUserIdAsync(
            user.DispatcharrUserId,
            expectedUsername,
            backend,
            cancellationToken);

        if (targetUserId is null)
        {
            return;
        }

        await RevokeAndClearRemoteUserAsync(
            backend,
            targetUserId.Value,
            expectedUsername,
            allowUsernameFallbackOnNotFound: true,
            onBeforeRemoteWrite,
            cancellationToken);
    }

    private async Task<int?> ResolveDisableTargetUserIdAsync(
        int? knownUserId,
        string expectedUsername,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken)
    {
        // Always resolve via safe username lookup first so stale IDs cannot target
        // another or privileged account and duplicate usernames fail closed.
        var byUsername = await _client.GetUserByUsernameAsync(backend, expectedUsername, cancellationToken);
        if (byUsername is not null)
        {
            int resolvedId;
            try
            {
                EnsureGrainwaveNonAdmin(byUsername, expectedUsername);
                resolvedId = RequirePositiveUserId(byUsername, backend);
            }
            catch (ProvisionerUnavailableException ex) when (ex.RemoteWriteAttempted)
            {
                throw new ProvisionerUnavailableException(
                    ex.Message,
                    ex.InnerException,
                    ex.PartialDispatcharrUserId,
                    ex.PartialDispatcharrUsername,
                    remoteWriteAttempted: false);
            }

            if (knownUserId is int savedId && savedId != resolvedId)
            {
                _logger.LogWarning(
                    "Stored Dispatcharr user id {StoredDispatcharrUserId} on backend {BackendId} did not match verified {DispatcharrUsername} id {ResolvedDispatcharrUserId}; using verified username lookup",
                    savedId,
                    backend.Id,
                    expectedUsername,
                    resolvedId);
            }

            return resolvedId;
        }

        if (knownUserId is int candidateId)
        {
            var byId = await _client.GetUserByIdAsync(backend, candidateId, cancellationToken);
            if (byId is not null)
            {
                try
                {
                    EnsureGrainwaveNonAdmin(byId, expectedUsername);
                    return RequirePositiveUserId(byId, backend);
                }
                catch (ProvisionerUnavailableException ex) when (ex.RemoteWriteAttempted)
                {
                    throw new ProvisionerUnavailableException(
                        ex.Message,
                        ex.InnerException,
                        ex.PartialDispatcharrUserId,
                        ex.PartialDispatcharrUsername,
                        remoteWriteAttempted: false);
                }
            }
        }

        _logger.LogInformation(
            "Dispatcharr user {DispatcharrUsername} already absent during disable on backend {BackendId}",
            expectedUsername,
            backend.Id);
        return null;
    }

    private async Task RevokeAndClearRemoteUserAsync(
        DispatcharrBackendConfig backend,
        int targetUserId,
        string expectedUsername,
        bool allowUsernameFallbackOnNotFound,
        Action onBeforeRemoteWrite,
        CancellationToken cancellationToken)
    {
        onBeforeRemoteWrite();
        DispatcharrClientException? revokeFailure = null;
        try
        {
            await _client.RevokeApiKeyAsync(backend, targetUserId, cancellationToken);
        }
        catch (DispatcharrClientException ex) when (ex.StatusCode is not null)
        {
            revokeFailure = ex;
        }

        try
        {
            var updated = await _client.UpdateUserAsync(
                backend,
                targetUserId,
                new DispatcharrUpdateUserRequest(
                    CustomProperties: new Dictionary<string, object?>
                    {
                        ["xc_password"] = null,
                        ["dvr_access"] = "none",
                    }),
                cancellationToken);

            EnsureGrainwaveNonAdmin(updated, expectedUsername);
        }
        catch (DispatcharrClientException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound && revokeFailure is null)
        {
            if (allowUsernameFallbackOnNotFound)
            {
                var fallbackRemote = await _client.GetUserByUsernameAsync(backend, expectedUsername, cancellationToken);
                if (fallbackRemote is not null)
                {
                    EnsureGrainwaveNonAdmin(fallbackRemote, expectedUsername);
                    var resolvedId = RequirePositiveUserId(fallbackRemote, backend);
                    if (resolvedId != targetUserId)
                    {
                        await RevokeAndClearRemoteUserAsync(
                            backend,
                            resolvedId,
                            expectedUsername,
                            allowUsernameFallbackOnNotFound: false,
                            onBeforeRemoteWrite,
                            cancellationToken);
                        return;
                    }
                }
            }

            _logger.LogInformation(
                "Dispatcharr user {DispatcharrUserId} already absent during disable on backend {BackendId}",
                targetUserId,
                backend.Id);
            return;
        }
        catch when (revokeFailure is not null)
        {
            throw revokeFailure;
        }

        if (revokeFailure is not null)
        {
            throw revokeFailure;
        }

        _logger.LogInformation(
            "Disabled Dispatcharr user id={DispatcharrUserId} on backend {BackendId}",
            targetUserId,
            backend.Id);
    }

    internal static bool TryBuildGrainwaveUsername(string siloUserId, out string username)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            username = string.Empty;
            return false;
        }

        var candidate = $"{UsernamePrefix}{siloUserId}";
        if (!SafeCredentialRegex().IsMatch(candidate))
        {
            username = string.Empty;
            return false;
        }

        username = candidate;
        return true;
    }

    internal static string BuildGrainwaveUsername(string siloUserId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        if (!TryBuildGrainwaveUsername(siloUserId, out var candidate))
        {
            throw new ProvisionerUnavailableException(
                "Silo user id contains characters unsupported by Dispatcharr credential rules.");
        }

        return candidate;
    }

    internal static string GenerateSafeSecret(int length) =>
        RandomNumberGenerator.GetString(SafeCredentialAlphabet, length);

    private async Task<bool> TryClearXcPasswordAsync(DispatcharrBackendConfig backend, int dispatcharrUserId)
    {
        try
        {
            await _client.UpdateUserAsync(
                backend,
                dispatcharrUserId,
                new DispatcharrUpdateUserRequest(
                    CustomProperties: new Dictionary<string, object?>
                    {
                        ["xc_password"] = null,
                        ["dvr_access"] = "none",
                    }),
                CancellationToken.None);
            return true;
        }
        catch (DispatcharrClientException ex)
        {
            _logger.LogWarning(
                "Failed to clear xc_password after partial provisioning failure for Dispatcharr user {DispatcharrUserId} on backend {BackendId}: {StatusCode}",
                dispatcharrUserId,
                backend.Id,
                ex.StatusCode);
            return false;
        }
    }

    private static bool HasRemoteCredentials(DispatcharrUser remote) =>
        !string.IsNullOrWhiteSpace(remote.ApiKey)
        && !string.IsNullOrWhiteSpace(remote.CustomProperties?.XcPassword);

    private static void EnsureSafeStoredUsername(string? storedUsername, string expectedUsername)
    {
        if (storedUsername is null)
        {
            return;
        }

        EnsureGrainwaveOwnership(storedUsername, expectedUsername);
    }

    private static void EnsureGrainwaveNonAdmin(DispatcharrUser user, string expectedUsername)
    {
        EnsureGrainwaveOwnership(user.Username, expectedUsername);

        if (user.UserLevel >= AdminUserLevel || user.IsStaff || user.IsSuperuser)
        {
            throw new ProvisionerUnavailableException(
                $"Refusing to operate on Dispatcharr account '{user.Username}' because it holds privileged flags.");
        }
    }

    private static int RequirePositiveUserId(DispatcharrUser user, DispatcharrBackendConfig backend)
    {
        if (user.Id <= 0)
        {
            throw new ProvisionerUnavailableException(
                $"Dispatcharr backend '{backend.Id}' returned an invalid user id {user.Id}.");
        }

        return user.Id;
    }

    private static void EnsureGrainwaveOwnership(string? actualUsername, string expectedUsername)
    {
        if (string.IsNullOrEmpty(actualUsername)
            || !actualUsername.StartsWith(UsernamePrefix, StringComparison.Ordinal)
            || !string.Equals(actualUsername, expectedUsername, StringComparison.Ordinal))
        {
            throw new ProvisionerUnavailableException(
                $"Refusing to mutate non-matching or non-grainwave Dispatcharr account '{actualUsername}'.");
        }
    }

    private async Task<int> ResolveTargetProfileIdAsync(
        DispatcharrEnsureUserRequest user,
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken)
    {
        if (user.EffectiveProviderList is null)
        {
            return backend.ChannelProfileId;
        }

        if (backend.Providers is not { Count: > 0 })
        {
            throw new ProvisionerUnavailableException(
                $"Dispatcharr backend '{backend.Id}' does not configure providers for a limited user.",
                remoteWriteAttempted: false);
        }

        if (_providerProfiles is null)
        {
            throw new ProvisionerUnavailableException(
                $"Provider profile service is not configured for backend '{backend.Id}'.",
                remoteWriteAttempted: false);
        }

        var profileId = await _providerProfiles.EnsureProfileAsync(
            backend,
            user.EffectiveProviderList,
            cancellationToken);

        if (profileId <= 0)
        {
            throw new ProvisionerUnavailableException(
                $"Provider profile service returned an invalid profile id {profileId} for backend '{backend.Id}'.",
                remoteWriteAttempted: false);
        }

        return profileId;
    }

    private static bool NeedsMetadataSync(
        DispatcharrUser remote,
        int desiredProfileId,
        int desiredStreamLimit)
    {
        if (remote.UserLevel != StandardUserLevel || remote.StreamLimit != desiredStreamLimit)
        {
            return true;
        }

        if (remote.CustomProperties?.DvrAccess != "none")
        {
            return true;
        }

        var profiles = remote.ChannelProfiles;
        return profiles is null
               || profiles.Count != 1
               || profiles[0] != desiredProfileId;
    }

    [GeneratedRegex("^[A-Za-z0-9._@-]+$")]
    private static partial Regex SafeCredentialRegex();
}
