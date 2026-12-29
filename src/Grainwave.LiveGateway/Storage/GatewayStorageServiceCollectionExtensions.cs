// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Storage;

/// <summary>
/// Registers the SQLite store, AES-256-GCM secret protection, backend config/health
/// tracking, and the fail-closed provisioning placeholder.
/// </summary>
public static class GatewayStorageServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayStorage(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DataKeyProvider>();
        services.AddSingleton<SecretProtector>();
        services.AddSingleton<SqliteStore>();
        services.AddSingleton<IGatewayStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<IUserSyncStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<IUserFollows>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<IRecordingOwnerStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<ISportsTeamStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<ISportsChannelOverridePersistence>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<IChannelGroupLayoutStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<IProviderCopyStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.AddSingleton<IUserProviderSyncStore>(provider => provider.GetRequiredService<SqliteStore>());
        services.Replace(ServiceDescriptor.Singleton<IUserStore>(
            provider => provider.GetRequiredService<SqliteStore>()));
        services.AddHostedService<SqliteStoreInitializationHostedService>();

        services.TryAddSingleton<IBackendRegistry, FileBackendRegistry>();
        services.TryAddSingleton<IBackendStatusTracker, BackendStatusTracker>();
        services.TryAddSingleton<IDispatcharrProvisioner, UnconfiguredDispatcharrProvisioner>();
        services.TryAddSingleton<UserAdminLockProvider>();
        services.Replace(ServiceDescriptor.Singleton<IAutoEnableService, AutoEnableService>());

        return services;
    }
}
