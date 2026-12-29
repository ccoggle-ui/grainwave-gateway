// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

public sealed partial class ProviderCopySyncServiceTests
{
    /// <summary>The real copy sync, resolver and recording reconciler as the gateway wires them, without any index refresh.</summary>
    [Fact]
    public async Task ScheduledRecording_FollowsItsCopy_WithoutWaitingForAnIndexRefresh()
    {
        var clock = new SyncClock(BaseUtc);
        var dispatcharr = new FakeDispatcharr(clock, new WriteLog());
        dispatcharr.AddSource(102, 11, (2001, 2), (2002, 4));
        var index = new FakeStreamIndex();
        index.Set(dispatcharr.ToSnapshot());
        using var factory = CreateGateway(clock, dispatcharr, index);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "u1", "user-u1", Backend.Id, 2, 100, "grainwave_u1", "api-key", "xc-password", "admin"));
        await store.SetUserProviderListAsync(new SetUserProviderListCommand("u1", Bluefire, "admin"));

        var start = BaseUtc.AddMinutes(3);
        dispatcharr.Recordings.Add(new DispatcharrRecording(
            1, 102, start, start.AddHours(1), null, "scheduled", "Match", null, null, HasFile: false, IsHls: false));
        await factory.Services.GetRequiredService<IRecordingOwnerStore>().AddRecordingOwnerAsync(
            $"{Backend.Id}:1", Backend.Id, "u1", start, start.AddHours(1), 0, 0, sourceChannelId: 102);
        var sync = factory.Services.GetRequiredService<ProviderCopySyncService>();
        var reconciler = factory.Services.GetRequiredService<ProviderRecordingReconcileService>();

        async Task<int> SyncAsync()
        {
            sync.RequestSync(Backend.Id);
            await sync.WaitUntilIdleAsync(Backend.Id).WaitAsync(TimeSpan.FromSeconds(10));
            await reconciler.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return Assert.Single(dispatcharr.Recordings).ChannelId;
        }

        // The copy is created: off the source, which has a stream of another provider.
        var first = await SyncAsync();
        Assert.Equal([2002], dispatcharr.Channels[first].StreamIds);

        // Someone edits the copy: on to its replacement.
        dispatcharr.Channels[first] = dispatcharr.Channels[first] with { StreamIds = [2002, 2001] };
        var second = await SyncAsync();
        Assert.NotEqual(first, second);
        Assert.Equal([2002], dispatcharr.Channels[second].StreamIds);
        Assert.Equal(start, dispatcharr.Recordings[0].StartTime);
    }

    private WebApplicationFactory<Program> CreateGateway(SyncClock clock, FakeDispatcharr dispatcharr, FakeStreamIndex index)
    {
        Directory.CreateDirectory(_tempDir);
        var keyFile = Path.Combine(_tempDir, "admin.key");
        File.WriteAllText(keyFile, "synthetic-admin-key\n");
        var backendsFile = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(
            backendsFile,
            JsonSerializer.Serialize(new[] { Backend with { AdminApiKeyFile = keyFile } }, JsonSerializerOptions.Web));

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:18080",
                ["GRAINWAVE_DATA_DIR"] = Path.Combine(_tempDir, "gateway"),
                ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
                ["GRAINWAVE_SIGNING_KEY_FILE"] = Path.Combine(_tempDir, "stream-signing.key"),
            }));
            builder.ConfigureServices(services =>
            {
                // Everything that polls goes; the two services under test come back.
                foreach (var hosted in services
                    .Where(d => d.ServiceType == typeof(IHostedService)
                        && d.ImplementationType != typeof(SqliteStoreInitializationHostedService))
                    .ToArray())
                {
                    services.Remove(hosted);
                }

                services.AddHostedService(provider => provider.GetRequiredService<ProviderCopySyncService>());
                services.AddHostedService(provider => provider.GetRequiredService<ProviderRecordingReconcileService>());
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                services.Replace(ServiceDescriptor.Singleton<IDispatcharrClient>(dispatcharr));
                services.Replace(ServiceDescriptor.Singleton<IChannelStreamIndex>(index));
            });
        });
    }
}
