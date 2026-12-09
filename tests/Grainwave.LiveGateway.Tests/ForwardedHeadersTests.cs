// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Text.Json;
using Grainwave.LiveGateway.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 65 follow-up: the public listener is reached through the Cloudflare tunnel over plain
/// HTTP, so the scheme the client used only survives in X-Forwarded-Proto. Only a trusted proxy
/// on the private network may report it, only the scheme is honoured (never the host), a client
/// on the LAN keeps the scheme it sent, and a configured stream base URL still wins.
/// </summary>
public sealed class ForwardedHeadersTests
{
    private const string SiloBaseUrl = "http://127.0.0.1:8095";

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.17.0.2")]
    [InlineData("192.168.1.50")]
    [InlineData("::1")]
    public async Task Info_WithAForwardedProtoFromATrustedProxy_ReportsTheForwardedScheme(
        string remoteIp)
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = CreateClient(factory, remoteIp);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-Proto", "https");

        using var response = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://localhost/livetv", await ReadStreamBaseUrlAsync(response));
    }

    [Theory]
    [InlineData("203.0.113.10")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    public async Task Info_WithAForwardedProtoFromAnUntrustedAddress_KeepsTheSentScheme(
        string remoteIp)
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = CreateClient(factory, remoteIp);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-Proto", "https");

        using var response = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("http://localhost/livetv", await ReadStreamBaseUrlAsync(response));
    }

    [Fact]
    public async Task Info_WithoutAForwardedProtoHeader_KeepsTheSentSchemeAndHost()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = CreateClient(factory, "172.17.0.2");

        using var response = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("http://localhost/livetv", await ReadStreamBaseUrlAsync(response));
    }

    [Fact]
    public async Task Info_IgnoresAForwardedHostEvenFromATrustedProxy()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = CreateClient(factory, "172.17.0.2");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-Forwarded-Host",
            "attacker.example.test");

        using var response = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://localhost/livetv", await ReadStreamBaseUrlAsync(response));
    }

    [Fact]
    public async Task Info_ConfiguredStreamBaseUrlWinsOverAForwardedProto()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_STREAM_BASE_URL"] = "https://stream.example.test",
        });
        using var client = CreateClient(factory, "172.17.0.2");
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-Proto", "https");

        using var response = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://stream.example.test", await ReadStreamBaseUrlAsync(response));
    }

    [Fact]
    public void Configure_TrustsOnlyPrivateProxyNetworks()
    {
        var options = new ForwardedHeadersOptions();

        ForwardedHeadersSetup.Configure(options);

        Assert.Equal(ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
        Assert.Equal<int?>(1, options.ForwardLimit);
        Assert.Empty(options.KnownProxies);

        Assert.True(Trusted(options, "127.0.0.1"));
        Assert.True(Trusted(options, "10.1.2.3"));
        Assert.True(Trusted(options, "172.16.0.1"));
        Assert.True(Trusted(options, "172.31.255.254"));
        Assert.True(Trusted(options, "192.168.1.50"));
        Assert.True(Trusted(options, "::1"));

        Assert.False(Trusted(options, "172.15.255.255"));
        Assert.False(Trusted(options, "172.32.0.1"));
        Assert.False(Trusted(options, "192.169.0.1"));
        Assert.False(Trusted(options, "203.0.113.10"));
        Assert.False(Trusted(options, "::2"));
    }

    private static bool Trusted(ForwardedHeadersOptions options, string address) =>
        options.KnownIPNetworks.Any(network => network.Contains(IPAddress.Parse(address)));

    private static WebApplicationFactory<Program> CreateFactory(
        IReadOnlyDictionary<string, string?> overrides)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = SiloBaseUrl,
                };
                foreach (var (key, value) in overrides)
                {
                    settings[key] = value;
                }

                configuration.AddInMemoryCollection(settings);
            });

            builder.ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter, TestRemoteIpStartupFilter>());
        });
    }

    private static HttpClient CreateClient(
        WebApplicationFactory<Program> factory,
        string remoteIp)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", remoteIp);
        return client;
    }

    private static async Task<string?> ReadStreamBaseUrlAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("streamBaseUrl").GetString();
    }

    /// <summary>
    /// The in-memory test server reports no peer address, so the tests name one explicitly.
    /// </summary>
    private sealed class TestRemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (context, forward) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var header)
                        && IPAddress.TryParse(header.ToString(), out var address))
                    {
                        context.Connection.RemoteIpAddress = address;
                    }

                    await forward();
                });

                next(app);
            };
    }
}
