// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Storage;

/// <summary>
/// Initializes the SQLite store and data encryption key at startup after options validation
/// has succeeded.
/// </summary>
public sealed class SqliteStoreInitializationHostedService(IGatewayStore store) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        store.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
