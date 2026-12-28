// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Logging;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Grainwave.Sports;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddOptions<GatewayOptions>()
    .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();

builder.Services.AddGatewayAuthentication();
builder.Services.AddGatewayStorage();
builder.Services.AddDispatcharrProvisioning();
builder.Services.AddGatewayCatalog();
builder.Services.AddGatewayProviders();
builder.Services.AddGatewayGuide();
builder.Services.AddGatewayStreams();
builder.Services.AddGatewayDvr();

// The sports engine (ESPN schedules and live scores), the game index over the Dispatcharr guide
// and optional Teamarr, then the endpoint dependencies: the follows adapter, the schedule cache,
// the catalog refresher and the development-only captured-fixture sources.
builder.Services.AddGrainwaveSports();
builder.Services.AddGatewaySports();
builder.Services.AddGatewaySportsEndpoints();

// Every registered provider is wrapped so no log line can carry a Silo token, from
// the gateway or from the framework.
builder.Services.AddSingleton<TokenRedactionEnricher>();
builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(provider =>
    new TokenRedactingLoggerFactory(
        provider.GetServices<ILoggerProvider>(),
        provider.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
        provider.GetRequiredService<TokenRedactionEnricher>())));

builder.WebHost.ConfigureKestrel((context, kestrel) =>
{
    var options = GatewayOptions.FromConfiguration(context.Configuration);
    KestrelListeners.Apply(kestrel, options);
});

// The tunnel hops to the public listener over plain HTTP, so the scheme the client used
// only survives in X-Forwarded-Proto. Trusted sources are limited to the private network.
builder.Services.Configure<ForwardedHeadersOptions>(ForwardedHeadersSetup.Configure);

var app = builder.Build();

// First, before anything reads Request.Scheme or Request.Host: the info document and the
// issued stream URLs are both built from them, and a public client needs https there.
app.UseForwardedHeaders();

// The listener gate rewrites the path, so it must run before endpoint routing is
// selected. Calling UseRouting explicitly keeps the gate ahead of the automatic routing
// middleware that WebApplication would otherwise insert first.
app.UseMiddleware<PublicPathBaseMiddleware>();

// Public-listener CORS runs after the path-base gate and before routing, failed-auth
// metering and authorization, so preflights are answered without route matching or
// touching the limiter and no admin-listener header is emitted.
app.UseMiddleware<PublicCorsMiddleware>();
app.UseRouting();

// Counts failed authentication responses before any online Silo call is made.
app.UseMiddleware<FailedAuthRateLimitMiddleware>();
app.UseAuthentication();
app.UseAuthorization();

app.MapGatewayEndpoints();
app.MapAdminEndpoints();

app.Run();

public partial class Program;
