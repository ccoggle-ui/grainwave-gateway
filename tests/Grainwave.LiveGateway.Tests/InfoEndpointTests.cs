// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Text.Json;
using Grainwave.LiveGateway.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Scaffold contract for task 11: the public listener serves health, info and the
/// AGPL source offer under the configured path base, and refuses to start without a
/// Silo base URL.
/// </summary>
public sealed class InfoEndpointTests
{
    private const string SiloBaseUrl = "http://127.0.0.1:8095";
    private const string SourceUrl = "https://example.test/grainwave-source";

    [Fact]
    public async Task Info_ReturnsTheDocumentedShape()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SOURCE_URL"] = SourceUrl,
            ["GRAINWAVE_LAN_BASE_URL"] = "http://192.0.2.10:8996",
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("version").GetString()));
        Assert.Equal(JsonValueKind.Array, root.GetProperty("features").ValueKind);
        Assert.Equal(SourceUrl, root.GetProperty("sourceUrl").GetString());
        Assert.Equal("http://192.0.2.10:8996", root.GetProperty("lanBaseUrl").GetString());
        Assert.Equal("http://localhost/livetv", root.GetProperty("streamBaseUrl").GetString());
    }

    [Fact]
    public async Task Info_UsesTheConfiguredStreamBaseUrlWhenSet()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_STREAM_BASE_URL"] = "https://stream.example.test",
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/livetv/api/v1/info");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(
            "https://stream.example.test",
            document.RootElement.GetProperty("streamBaseUrl").GetString());
    }

    [Fact]
    public async Task Info_IsNotServedWithoutThePathBase()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/v1/info");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Info_HonoursAConfiguredPathBase()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_PATH_BASE"] = "/live-tv",
        });
        using var client = factory.CreateClient();

        using var onBase = await client.GetAsync("/live-tv/api/v1/info");
        using var onDefaultBase = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, onBase.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, onDefaultBase.StatusCode);
    }

    [Fact]
    public async Task Health_ReturnsOkUnderThePathBase()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/livetv/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", document.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Health_IsNotServedWithoutThePathBase()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Source_RedirectsToTheConfiguredSourceUrl()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SOURCE_URL"] = SourceUrl,
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        using var response = await client.GetAsync("/livetv/source");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(SourceUrl, response.Headers.Location?.ToString());
    }

    [Fact]
    public void Startup_WithoutSiloBaseUrl_FailsOptionsValidation()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = string.Empty,
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindOptionsValidationException(exception);
        Assert.NotNull(validation);
        Assert.Contains("GRAINWAVE_SILO_BASE_URL", validation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_WithANonAbsoluteSiloBaseUrl_FailsOptionsValidation()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "not-a-url",
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindOptionsValidationException(exception);
        Assert.NotNull(validation);
        Assert.Contains("GRAINWAVE_SILO_BASE_URL", validation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_WithAnAdminAndPublicListenerOnTheSamePort_FailsOptionsValidation()
    {
        using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["GRAINWAVE_PUBLIC_URLS"] = "http://0.0.0.0:8997",
            ["GRAINWAVE_ADMIN_URLS"] = "http://127.0.0.1:8997",
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        var validation = FindOptionsValidationException(exception);
        Assert.NotNull(validation);
        Assert.Contains("GRAINWAVE_ADMIN_URLS", validation.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdminPortIdentification_UsesTheConfiguredAdminListeners()
    {
        var options = GatewayOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRAINWAVE_ADMIN_URLS"] = "http://127.0.0.1:18997",
                ["GRAINWAVE_PUBLIC_URLS"] = "http://0.0.0.0:18996",
            })
            .Build());

        Assert.True(options.IsAdminPort(18997));
        Assert.False(options.IsAdminPort(18996));
        Assert.False(options.IsAdminPort(0));
    }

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
        });
    }

    private static OptionsValidationException? FindOptionsValidationException(Exception? exception)
    {
        switch (exception)
        {
            case null:
                return null;
            case OptionsValidationException validation:
                return validation;
            case AggregateException aggregate:
                return aggregate.InnerExceptions
                    .Select(FindOptionsValidationException)
                    .FirstOrDefault(found => found is not null);
            default:
                return FindOptionsValidationException(exception.InnerException);
        }
    }
}
