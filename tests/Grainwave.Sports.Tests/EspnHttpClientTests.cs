// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Net.Http;
using System.Threading.Tasks;
using Grainwave.Sports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Grainwave.Sports.Tests;

/// <summary>
/// The DI contract the gateway relies on: a named <c>espn</c> client with the 8 s timeout and
/// gateway user agent, plus a resolvable schedule service.
/// </summary>
public sealed class EspnHttpClientTests
{
    [Fact]
    public void Configure_SetsEightSecondTimeoutAndGatewayUserAgent()
    {
        using var client = new HttpClient();
        EspnHttpClient.Configure(client);

        Assert.Equal(TimeSpan.FromSeconds(8), client.Timeout);
        var product = Assert.Single(client.DefaultRequestHeaders.UserAgent);
        Assert.Equal(EspnHttpClient.UserAgentProduct, product.Product?.Name);
        Assert.Equal(EspnHttpClient.Version, product.Product?.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+$", EspnHttpClient.Version);
    }

    [Fact]
    public void AddGrainwaveSports_RegistersNamedClientAndScheduleServiceAsSingletons()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGrainwaveSports(options => options.ScheduleDays = 3);

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient(EspnHttpClient.Name);

        Assert.Equal(TimeSpan.FromSeconds(8), client.Timeout);
        Assert.Equal(3, provider.GetRequiredService<SportsOptions>().ScheduleDays);
        Assert.Same(provider.GetRequiredService<LeagueScheduleService>(), provider.GetRequiredService<LeagueScheduleService>());
    }
}
