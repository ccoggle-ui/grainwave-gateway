// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Logging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 12 contract: Silo tokens are validated online, cached within their TTL,
/// impersonation is refused, the allowlist and admin policies fail closed, failed
/// authentication is rate limited, and log output never carries a token.
/// </summary>
public sealed class SiloAuthHandlerTests
{
    private const string MePath = "/livetv/api/v1/me";
    private const string Token = "silo-access-token-abc123";

    private static readonly SiloAccount Alice = new("42", "alice", "user", null);
    private static readonly SiloAccount Admin = new("7", "root", "admin", null);

    [Fact]
    public async Task Me_WithoutCredential_Returns401AuthenticationRequired()
    {
        var api = new FakeSiloAccountApi();
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(SiloAuthFailureCodes.AuthenticationRequired, await ReadCodeAsync(response));
        Assert.Equal(0, api.Calls);
    }

    [Fact]
    public async Task Me_WithValidBearer_Returns200AndAllowlistShape()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal("main", root.GetProperty("backendId").GetString());
        Assert.Equal(6, root.GetProperty("streamLimit").GetInt32());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("features").ValueKind);
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public async Task Me_AcceptsXSiloTokenHeader()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SiloAuthDefaults.TokenHeader, Token);

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Token, api.LastToken);
    }

    [Fact]
    public async Task Me_IgnoresTokenInQueryString()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"{MePath}?token={Token}&access_token={Token}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, api.Calls);
    }

    [Fact]
    public async Task Me_RevokedToken_Returns401AndIsNegativelyCached()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Unauthorized() };
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var factory = CreateFactory(api, Allowlisted(Alice), clock: clock);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var first = await client.GetAsync(MePath);
        var callsAfterFirst = api.Calls;
        using var second = await client.GetAsync(MePath);
        var callsAfterSecond = api.Calls;
        clock.Advance(TimeSpan.FromSeconds(11));
        using var third = await client.GetAsync(MePath);
        var callsAfterThird = api.Calls;

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.InvalidCredential, await ReadCodeAsync(first));
        Assert.Equal(1, callsAfterFirst);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        Assert.Equal(1, callsAfterSecond);
        Assert.Equal(HttpStatusCode.Unauthorized, third.StatusCode);
        Assert.Equal(2, callsAfterThird);
    }

    [Fact]
    public async Task Me_SuccessCacheHit_DoesNotCallSiloAgain()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var factory = CreateFactory(api, Allowlisted(Alice), clock: clock);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var first = await client.GetAsync(MePath);
        clock.Advance(TimeSpan.FromSeconds(59));
        using var second = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public async Task Me_AuthIsNotServedFromCachePastSixtySeconds()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var factory = CreateFactory(api, Allowlisted(Alice), clock: clock);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var first = await client.GetAsync(MePath);
        clock.Advance(TimeSpan.FromSeconds(61));
        using var second = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task Me_ImpersonatedSession_Returns403()
    {
        var impersonated = Alice with
        {
            Impersonation = new SiloImpersonation("7", "root"),
        };
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(impersonated) };
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.ImpersonationNotAllowed, await ReadCodeAsync(response));
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public async Task Me_SiloUnavailable_Returns503AndIsNotCached()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Unavailable() };
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var first = await client.GetAsync(MePath);
        using var second = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.SiloUnavailable, await ReadCodeAsync(first));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task Me_SiloDownNeverFallsBackToACachedSuccess()
    {
        var available = true;
        var api = new FakeSiloAccountApi
        {
            Respond = _ => available ? SiloAccountResult.Valid(Alice) : SiloAccountResult.Unavailable(),
        };
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var factory = CreateFactory(api, Allowlisted(Alice), clock: clock);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var cached = await client.GetAsync(MePath);
        available = false;
        clock.Advance(TimeSpan.FromSeconds(61));
        using var afterOutage = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, afterOutage.StatusCode);
        Assert.Equal(2, api.Calls);
    }

    [Fact]
    public async Task Me_AuthenticatedButNotAllowlisted_Returns403LiveTvNotEnabled()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        using var factory = CreateFactory(api, new FakeUserStore());
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadCodeAsync(response));
    }

    [Fact]
    public async Task Me_DisabledAllowlistRow_Returns403LiveTvNotEnabled()
    {
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(Alice) };
        var store = new FakeUserStore { [Alice.Id] = LiveTv(Alice, enabled: false) };
        using var factory = CreateFactory(api, store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadCodeAsync(response));
    }

    [Fact]
    public async Task AdminPolicy_RequiresTheAdminListenerAndAnImpersonationFreeAdmin()
    {
        using var factory = CreateFactory(new FakeSiloAccountApi(), Allowlisted(Alice));
        var authorization = factory.Services.GetRequiredService<IAuthorizationService>();
        var context = new DefaultHttpContext { RequestServices = factory.Services };

        context.Connection.LocalPort = 8996;
        var onPublicPort = await authorization.AuthorizeAsync(Principal(SiloClaims.RoleAdmin), context, GatewayPolicies.SiloAdmin);
        Assert.False(onPublicPort.Succeeded);
        Assert.Equal(SiloAuthFailureCodes.AdminRequired, SiloAuthFailure.Get(context));

        context.Connection.LocalPort = 8997;
        var onAdminPort = await authorization.AuthorizeAsync(Principal(SiloClaims.RoleAdmin), context, GatewayPolicies.SiloAdmin);
        Assert.True(onAdminPort.Succeeded);

        var asUser = await authorization.AuthorizeAsync(Principal("user"), context, GatewayPolicies.SiloAdmin);
        Assert.False(asUser.Succeeded);
        Assert.Equal(SiloAuthFailureCodes.AdminRequired, SiloAuthFailure.Get(context));

        var impersonating = await authorization.AuthorizeAsync(
            Principal(SiloClaims.RoleAdmin, (SiloClaims.Impersonation, "active")),
            context,
            GatewayPolicies.SiloAdmin);
        Assert.False(impersonating.Succeeded);
        Assert.Equal(SiloAuthFailureCodes.ImpersonationNotAllowed, SiloAuthFailure.Get(context));
    }

    [Fact]
    public async Task Logs_RedactAuthorizationHeadersAndStreamTokens()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = CreateFactory(new FakeSiloAccountApi(), Allowlisted(Alice), loggerProvider: capture);
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("grainwave.test");

        logger.LogInformation("Authorization: Bearer {Token}", "bearer-secret-value");
        logger.LogInformation("X-Silo-Token: {Token}", "header-secret-value");
        logger.LogInformation("GET /stream/{Token}.ts -> 200", "stream-secret-value");
        logger.LogInformation(
            "Request starting GET http://localhost/livetv/api/v1/me?token={Token}",
            "query-secret-value");

        var joined = string.Join('\n', capture.Messages);
        Assert.DoesNotContain("bearer-secret-value", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("header-secret-value", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("stream-secret-value", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("query-secret-value", joined, StringComparison.Ordinal);
        Assert.Contains("[redacted]", joined, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactionEnricher_CoversHeadersBareBearersAndStreamSegments()
    {
        var enricher = new TokenRedactionEnricher();

        Assert.Equal("authorization: [redacted]", enricher.Enrich("authorization: Bearer abc.def-123"));
        Assert.Equal("X-Silo-Token: [redacted]", enricher.Enrich("X-Silo-Token: abc.def-123"));
        Assert.Equal("Bearer [redacted]", enricher.Enrich("Bearer abc.def-123"));
        Assert.Equal("GET /stream/[redacted] 200", enricher.Enrich("GET /stream/abc.def-123.ts 200"));
        Assert.Equal(
            "GET http://dispatcharr.lan:9191/live/[redacted]/[redacted]/[redacted] 200",
            enricher.Enrich("GET http://dispatcharr.lan:9191/live/grainwave_42/xc-secret/9001.ts 200"));
        Assert.Equal(
            "GET http://dispatcharr.lan:9191/live/[redacted]/[redacted]/[redacted]?output_profile=2 302",
            enricher.Enrich("GET http://dispatcharr.lan:9191/live/grainwave_42/xc-secret/9001.m3u8?output_profile=2 302"));
        Assert.Equal(
            "GET /livetv/api/v1/me?token=[redacted] 401",
            enricher.Enrich("GET /livetv/api/v1/me?token=abc.def-123 401"));
        Assert.Equal("plain message", enricher.Enrich("plain message"));
    }

    [Fact]
    public void RedactionEnricher_RedactsLiveUpstreamChannelSegmentInEscapedAndEncodedForms()
    {
        var enricher = new TokenRedactionEnricher();
        var inputs = new[]
        {
            "Sending HTTP request GET http://127.0.0.1:9191/live/grainwave_42/xc-pass-secret/9001.ts",
            "Sending HTTP request GET http://127.0.0.1:9191/live/grainwave_42/xc-pass-secret/9001.m3u8?output_profile=3",
            """{"url":"http://127.0.0.1:9191/live/grainwave_42/xc-pass-secret/9001.ts"}""",
            "GET http://127.0.0.1:9191%2Flive%2Fgrainwave_42%2Fxc-pass-secret%2F9001.ts",
        };

        foreach (var input in inputs)
        {
            var redacted = enricher.Enrich(input);
            Assert.DoesNotContain("grainwave_42", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("xc-pass-secret", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("9001", redacted, StringComparison.Ordinal);
            Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
            Assert.Equal(redacted, enricher.Enrich(redacted));
        }
    }

    [Fact]
    public void RedactionEnricher_RedactsJsonQuotedHeaderValues()
    {
        var enricher = new TokenRedactionEnricher();

        var compact = enricher.Enrich("""{"X-Silo-Token":"quoted-secret"}""");
        Assert.DoesNotContain("quoted-secret", compact, StringComparison.Ordinal);
        Assert.Contains("[redacted]", compact, StringComparison.Ordinal);

        var spaced = enricher.Enrich("""{"X-Silo-Token": "spaced-secret"}""");
        Assert.DoesNotContain("spaced-secret", spaced, StringComparison.Ordinal);

        var bearer = enricher.Enrich("""{"Authorization":"Bearer quoted-bearer"}""");
        Assert.DoesNotContain("quoted-bearer", bearer, StringComparison.Ordinal);
        Assert.Contains("[redacted]", bearer, StringComparison.Ordinal);
    }

    [Theory]
    // A header dictionary rendered as JSON, then embedded in a JSON string once, twice and
    // three more times. Each level is a realistic serialization form: a structured provider,
    // a request-dump log line, and a scope value built from either of them.
    [InlineData("""{"X-Silo-Token":"plain-json-secret"}""", "plain-json-secret")]
    [InlineData("""{\"X-Silo-Token\":\"single-escaped-secret\"}""", "single-escaped-secret")]
    [InlineData("""{\\\"X-Silo-Token\\\":\\\"double-escaped-secret\\\"}""", "double-escaped-secret")]
    [InlineData("""{\\\\\\\"X-Silo-Token\\\\\\\":\\\\\\\"four-level-secret\\\\\\\"}""", "four-level-secret")]
    [InlineData("""{\"X-Silo-Token\"=\"equals-escaped-secret\"}""", "equals-escaped-secret")]
    [InlineData("""{"Headers":"{\"X-Silo-Token\":\"nested-escaped-secret\"}"}""", "nested-escaped-secret")]
    [InlineData("""{\"X-Silo-Token\": \"escaped-spaced-secret\"}""", "escaped-spaced-secret")]
    [InlineData("""{\"X-Silo-Token\":\"secret with spaces\"}""", "secret with spaces")]
    [InlineData("""{\"Authorization\":\"Bearer escaped-bearer-secret\"}""", "escaped-bearer-secret")]
    [InlineData("""{\"authorization\":\"bearer escaped-lowercase-secret\"}""", "escaped-lowercase-secret")]
    [InlineData("""{\"X-Silo-Token\":\"truncated-escaped-secret""", "truncated-escaped-secret")]
    public void RedactionEnricher_RedactsEscapedJsonHeaderValues(string input, string secret)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactionEnricher_KeepsTheJsonShapeOfRedactedHeaders()
    {
        var enricher = new TokenRedactionEnricher();

        Assert.Equal(
            """{"X-Silo-Token":"[redacted]"}""",
            enricher.Enrich("""{"X-Silo-Token":"shape-secret"}"""));
        Assert.Equal(
            """{\"X-Silo-Token\":\"[redacted]\"}""",
            enricher.Enrich("""{\"X-Silo-Token\":\"escaped-shape-secret\"}"""));
        Assert.Equal(
            """{\\\"X-Silo-Token\\\":\\\"[redacted]\\\"}""",
            enricher.Enrich("""{\\\"X-Silo-Token\\\":\\\"double-shape-secret\\\"}"""));
        Assert.Equal(
            """{"Authorization":"[redacted]"}""",
            enricher.Enrich("""{"Authorization":"Bearer bearer-shape-secret"}"""));
        Assert.Equal(
            "X-Silo-Token: [redacted]",
            enricher.Enrich("X-Silo-Token: bare-shape-secret"));
        // A header dump with more than one member keeps the members that follow intact.
        Assert.Equal(
            """{"X-Silo-Token":"[redacted]","Accept":"application/json"}""",
            enricher.Enrich("""{"X-Silo-Token":"multi-member-secret","Accept":"application/json"}"""));
    }

    [Fact]
    public void RedactingLogger_RedactsEscapedJsonScopeValues()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["Headers"] = """{\"X-Silo-Token\":\"escaped-scope-secret\"}""",
                   ["Doubled"] = """{\\\"X-Silo-Token\\\":\\\"doubled-scope-secret\\\"}""",
                   ["Nested"] = """{"Headers":{"X-Silo-Token":"nested-json-scope-secret"}}""",
                   ["RequestId"] = "req-11",
               }))
        {
            logger.LogInformation("relay started");
        }

        var scope = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(
            Assert.Single(capture.ScopeStates));
        Assert.All(scope, pair => Assert.True(pair.Value is null or string));

        var json = JsonSerializer.Serialize(scope);
        foreach (var secret in new[]
                 {
                     "escaped-scope-secret",
                     "doubled-scope-secret",
                     "nested-json-scope-secret",
                 })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }

        Assert.Contains("req-11", json, StringComparison.Ordinal);
        Assert.Contains("[redacted]", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactingLogger_RedactsEscapedJsonInExceptionText()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        logger.LogError(
            new InvalidOperationException("""header dump {\"X-Silo-Token\":\"exception-escaped-secret\"}"""),
            "relay error");

        var text = string.Join('\n', capture.Messages);
        Assert.DoesNotContain("exception-escaped-secret", text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
        Assert.Null(Assert.Single(capture.Exceptions));
    }

    [Fact]
    public void JsonConsole_FormatterOutputCarriesNoTokenFromRedactedState()
    {
        // The console provider registered by AddJsonConsole is the real one; only its
        // TextWriter is the test's. The control pass runs the same provider without the
        // redacting wrapper, so the assertions below prove redaction rather than an inert
        // probe.
        var control = CaptureJsonConsole(
            """request dump {\"X-Silo-Token\":\"json-control-secret\"}""",
            """{\"X-Silo-Token\":\"json-control-scope-secret\"}""",
            redact: false);

        Assert.Contains("json-control-secret", control, StringComparison.Ordinal);
        Assert.Contains("json-control-scope-secret", control, StringComparison.Ordinal);

        var output = CaptureJsonConsole(
            """request dump {\"X-Silo-Token\":\"json-message-secret\"}""",
            """{\"X-Silo-Token\":\"json-scope-secret\"}""",
            redact: true);

        foreach (var secret in new[] { "json-message-secret", "json-scope-secret" })
        {
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        }

        Assert.Contains("[redacted]", output, StringComparison.Ordinal);

        using var document = FindJsonEntry(output, "grainwave.json");
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.Contains("[redacted]", document.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{\u0022X-Silo-Token\u0022:\u0022unicode-quote-secret\u0022}""", "unicode-quote-secret")]
    [InlineData("""{\u0022Authorization\u0022:\u0022Bearer unicode-bearer-secret\u0022}""", "unicode-bearer-secret")]
    [InlineData("""{\\u0022X-Silo-Token\\u0022:\\u0022double-unicode-secret\\u0022}""", "double-unicode-secret")]
    [InlineData("""{"Headers":"{\u0022X-Silo-Token\u0022:\u0022nested-unicode-secret\u0022}"}""", "nested-unicode-secret")]
    [InlineData("""{"\u0058-\u0053ilo-Token":"\u0075nicode-key-secret"}""", "unicode-key-secret")]
    [InlineData("""{"\u0058-\u0053ilo-Token":"\u0075nicode-key-secret"}""", "\\u0075nicode-key-secret")]
    [InlineData("""http://localhost/me?foo=1\u0026token\u003dunicode-query-secret\u0026bar=2""", "unicode-query-secret")]
    [InlineData("""{\u0022X-Silo-Token\u0022:\u0022truncated-unicode-secret""", "truncated-unicode-secret")]
    public void RedactionEnricher_RedactsUnicodeEscapedForms(string input, string secret)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"Name":"X-Silo-Token","Value":"nv-silo-secret"}""", "nv-silo-secret")]
    [InlineData("""{"Key":"Authorization","Value":"Bearer nv-bearer-secret"}""", "nv-bearer-secret")]
    [InlineData("""{"Key":"Authorization","Value":"Basic dXNlcjpwYXNz"}""", "dXNlcjpwYXNz")]
    [InlineData("""{"Value":"nv-reversed-secret","Key":"X-Silo-Token"}""", "nv-reversed-secret")]
    [InlineData("""{"name":"x-silo-token","values":["nv-arr-1","nv-arr-2"]}""", "nv-arr-1")]
    [InlineData("""{"name":"x-silo-token","values":["nv-arr-1","nv-arr-2"]}""", "nv-arr-2")]
    [InlineData("""{\u0022Name\u0022:\u0022X-Silo-Token\u0022,\u0022Value\u0022:\u0022nv-unicode-secret\u0022}""", "nv-unicode-secret")]
    [InlineData("""{\"Key\":\"X-Silo-Token\",\"Value\":\"nv-escaped-secret\"}""", "nv-escaped-secret")]
    public void RedactionEnricher_RedactsSeparateNameValueJsonFields(string input, string secret)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactionEnricher_PreservesBenignNameValueAndQueryFields()
    {
        var enricher = new TokenRedactionEnricher();

        var benignNv = """{"Name":"Accept","Value":"application/json"}""";
        Assert.Equal(benignNv, enricher.Enrich(benignNv));

        var query = """http://localhost/me?foo=1\u0026token=secret-value\u0026bar=2""";
        Assert.Equal(
            """http://localhost/me?foo=1\u0026token=[redacted]\u0026bar=2""",
            enricher.Enrich(query));
    }

    [Fact]
    public void RedactionEnricher_RedactsUnquotedValuesWithSpaces()
    {
        var enricher = new TokenRedactionEnricher();

        Assert.Equal("Authorization: [redacted]", enricher.Enrich("Authorization: Basic dXNlcjpwYXNz"));
        Assert.Equal("X-Silo-Token: [redacted]", enricher.Enrich("X-Silo-Token: secret with spaces"));
        Assert.Equal("Authorization: [redacted]", enricher.Enrich("Authorization: Bearer part1 part2"));

        var multilineHeaders = "Host: localhost\nAuthorization: Basic dXNlcjpwYXNz\nAccept: application/json";
        Assert.Equal(
            "Host: localhost\nAuthorization: [redacted]\nAccept: application/json",
            enricher.Enrich(multilineHeaders));
    }

    [Theory]
    [InlineData("{\"X-Silo-Token\":\"line1\nline2\"}", "line2")]
    [InlineData("{\\\"X-Silo-Token\\\":\\\"escaped-line1\r\nline2\\\"}", "line2")]
    [InlineData("{\\u0022X-Silo-Token\\u0022:\\u0022unicode-line1\nline2\\u0022}", "line2")]
    [InlineData("""{"Name":"X-Silo-Token","Value":"nv-line1\nnv-line2"}""", "nv-line2")]
    [InlineData("{\"Name\":\"X-Silo-Token\",\"Value\":\"raw-nv-line1\nraw-nv-line2\"}", "raw-nv-line2")]
    [InlineData("X-Silo-Token: part1\r\n  part2\r\nAccept: application/json", "part2")]
    public void RedactionEnricher_RedactsMultilineValues(string input, string leakedPart)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        Assert.DoesNotContain(leakedPart, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactionEnricher_FoldedHeaderStopsBeforeNextHeaderAndStackTrace()
    {
        var enricher = new TokenRedactionEnricher();

        var folded = "X-Silo-Token: part1\r\n  part2\r\nAccept: application/json";
        Assert.Equal("X-Silo-Token: [redacted]\r\nAccept: application/json", enricher.Enrich(folded));

        var exceptionText =
            "System.InvalidOperationException: X-Silo-Token: raw-secret\r\n   at Grainwave.LiveGateway.Program.Main()";
        var redactedException = enricher.Enrich(exceptionText);
        Assert.DoesNotContain("raw-secret", redactedException, StringComparison.Ordinal);
        Assert.Contains("at Grainwave.LiveGateway.Program.Main()", redactedException, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactionEnricher_HandlesPrettyMultilineNestedObjectsAndIsIdempotent()
    {
        var enricher = new TokenRedactionEnricher();

        var prettyMultilineNv = "{\n  \"Name\": \"X-Silo-Token\",\n  \"Value\": \"pretty-line1\npretty-line2\"\n}";
        var redactedPretty = enricher.Enrich(prettyMultilineNv);
        Assert.DoesNotContain("pretty-line1", redactedPretty, StringComparison.Ordinal);
        Assert.DoesNotContain("pretty-line2", redactedPretty, StringComparison.Ordinal);
        Assert.Equal(redactedPretty, enricher.Enrich(redactedPretty));

        var authHeaderObj = """{"Authorization":{"Scheme":"Bearer","Parameter":"nested-param-secret"}}""";
        var redactedAuthObj = enricher.Enrich(authHeaderObj);
        Assert.DoesNotContain("nested-param-secret", redactedAuthObj, StringComparison.Ordinal);
        Assert.Equal(redactedAuthObj, enricher.Enrich(redactedAuthObj));

        var multipleEmbedded =
            """first {"X-Silo-Token":"s1"} middle {"Name":"Authorization","Value":"Bearer s2"} end""";
        var redactedEmbedded = enricher.Enrich(multipleEmbedded);
        Assert.DoesNotContain("s1", redactedEmbedded, StringComparison.Ordinal);
        Assert.DoesNotContain("s2", redactedEmbedded, StringComparison.Ordinal);
        Assert.Contains("first ", redactedEmbedded, StringComparison.Ordinal);
        Assert.Contains(" middle ", redactedEmbedded, StringComparison.Ordinal);
        Assert.Contains(" end", redactedEmbedded, StringComparison.Ordinal);
        Assert.Equal(redactedEmbedded, enricher.Enrich(redactedEmbedded));
    }

    [Fact]
    public void JsonConsole_RedactsScopeKeysNameValuePairsUnicodeEscapesSpacesAndMultiline()
    {
        static void EmitLogs(ILogger logger)
        {
            using (logger.BeginScope(new Dictionary<string, object?>
                   {
                       ["X-Silo-Token"] = "scope-key-secret",
                       ["Authorization"] = "Basic c2NvcGUtYmFzaWM=",
                       ["Name"] = "X-Silo-Token",
                       ["Value"] = "scope-sibling-nv-secret",
                       ["Payload"] = new
                       {
                           Headers = """{"X-Silo-Token":"scope-describe-unicode-secret"}""",
                           Entry = new KeyValuePair<string, string>("X-Silo-Token", "scope-kvp-secret"),
                       },
                       ["RequestId"] = "req-42",
                   }))
            {
                logger.LogInformation("Authorization: Basic bXNnLWJhc2lj");
                logger.LogInformation("{Detail}", """{"Name":"X-Silo-Token","Value":"msg-nv-secret"}""");
                logger.LogInformation("{Detail}", """{\u0022X-Silo-Token\u0022:\u0022msg-unicode-secret\u0022}""");
                logger.LogInformation("{Detail}", "{\"X-Silo-Token\":\"msg-line1\nmsg-line2\"}");
            }
        }

        var secrets = new[]
        {
            "scope-key-secret",
            "c2NvcGUtYmFzaWM=",
            "scope-sibling-nv-secret",
            "scope-describe-unicode-secret",
            "scope-kvp-secret",
            "bXNnLWJhc2lj",
            "msg-nv-secret",
            "msg-unicode-secret",
            "msg-line1",
            "msg-line2",
        };

        var control = CaptureJsonConsole(EmitLogs, redact: false);
        foreach (var secret in secrets)
        {
            Assert.Contains(secret, control, StringComparison.Ordinal);
        }

        var output = CaptureJsonConsole(EmitLogs, redact: true);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        }

        Assert.Contains("req-42", output, StringComparison.Ordinal);
        Assert.Contains("[redacted]", output, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactingLogger_RedactsStructuredScopeValues()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["RequestPath"] = "/livetv/Stream/stream-scope-secret.ts",
                   ["RequestId"] = "req-1",
               }))
        {
            logger.LogInformation("relay started");
        }

        var text = string.Join('\n', capture.Messages);
        Assert.DoesNotContain("stream-scope-secret", text, StringComparison.Ordinal);
        Assert.Contains("RequestId=req-1", text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactingLogger_NestedAndNonStringScopeValuesBecomeRedactedStrings()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["RequestUri"] = new Uri("http://silo.test/stream/uri-scope-secret.ts"),
                   ["RequestPath"] = new PathString("/stream/path-scope-secret.ts"),
                   ["Headers"] = new Dictionary<string, object?>
                   {
                       ["Authorization"] = "Bearer nested-bearer-secret",
                       ["X-Silo-Token"] = "nested-header-secret",
                   },
                   ["Payload"] = new
                   {
                       Url = "/stream/anonymous-scope-secret.ts",
                       Header = "X-Silo-Token: anonymous-header-secret",
                   },
                   ["Raw"] = """{"X-Silo-Token":"quoted-scope-secret"}""",
                   ["RequestId"] = "req-7",
               }))
        {
            logger.LogInformation("relay started");
        }

        // A structured provider serializes whatever state it is handed, so every value
        // the wrapper forwards must be a plain string (or null) that is already redacted.
        var scope = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(
            Assert.Single(capture.ScopeStates));
        Assert.All(
            scope,
            pair => Assert.True(
                pair.Value is null or string,
                $"{pair.Key} was forwarded as {pair.Value?.GetType()}"));

        var json = JsonSerializer.Serialize(scope);
        foreach (var secret in new[]
                 {
                     "uri-scope-secret",
                     "path-scope-secret",
                     "nested-bearer-secret",
                     "nested-header-secret",
                     "anonymous-scope-secret",
                     "anonymous-header-secret",
                     "quoted-scope-secret",
                 })
        {
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        }

        Assert.Contains("req-7", json, StringComparison.Ordinal);
        Assert.Contains("[redacted]", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactingLogger_UnserializableScopeValueDoesNotThrowOrLeak()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["Explosive"] = new ThrowingScopeValue(),
               }))
        {
            logger.LogInformation("relay started");
        }

        var scope = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(
            Assert.Single(capture.ScopeStates));
        Assert.All(scope, pair => Assert.True(pair.Value is null or string));
    }

    [Fact]
    public void RedactingLogger_RedactsExceptionText()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        logger.LogError(
            new InvalidOperationException("relay failed for /stream/exception-secret-value.ts"),
            "relay error");

        var text = string.Join('\n', capture.Messages);
        Assert.DoesNotContain("exception-secret-value", text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
        Assert.Null(Assert.Single(capture.Exceptions));
    }

    [Fact]
    public void RedactingLogger_PreservesExceptionsWithoutACredential()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        logger.LogError(new InvalidOperationException("plain failure"), "relay error");

        var captured = Assert.Single(capture.Exceptions);
        Assert.IsType<InvalidOperationException>(captured);
        Assert.Equal("plain failure", captured!.Message);
    }

    [Theory]
    [InlineData("GET /Stream/abc.def-123.ts 200", "GET /Stream/[redacted] 200")]
    [InlineData("GET /STREAM/abc.def-123.ts 200", "GET /STREAM/[redacted] 200")]
    public void RedactionEnricher_RedactsStreamSegmentsInAnyCase(string input, string expected)
    {
        Assert.Equal(expected, new TokenRedactionEnricher().Enrich(input));
    }

    [Fact]
    public async Task Me_CachedImpersonation_StillReturns403ImpersonationNotAllowed()
    {
        var impersonated = Alice with
        {
            Impersonation = new SiloImpersonation("7", "root"),
        };
        var api = new FakeSiloAccountApi { Respond = _ => SiloAccountResult.Valid(impersonated) };
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var first = await client.GetAsync(MePath);
        using var second = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        Assert.Equal(
            SiloAuthFailureCodes.ImpersonationNotAllowed,
            await ReadCodeAsync(first));
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Equal(
            SiloAuthFailureCodes.ImpersonationNotAllowed,
            await ReadCodeAsync(second));
        Assert.Equal(1, api.Calls);
    }

    [Fact]
    public void FailedAuthLimiter_ParallelBurstAdmitsExactlyTheBudget()
    {
        var limiter = new FailedAuthLimiter(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        const string Client = "203.0.113.9";
        var admitted = 0;

        // Forty callers reserve at once. Admission is a single atomic step, so exactly the
        // budget succeeds no matter how the threads interleave.
        Parallel.For(0, 40, index =>
        {
            if (limiter.TryBegin(Client, out _))
            {
                Interlocked.Increment(ref admitted);
            }
        });

        Assert.Equal(SiloAuthDefaults.MaxFailedAuthPerMinute, admitted);
    }

    [Fact]
    public void FailedAuthLimiter_PruneDropsExpiredWindowsButKeepsTheCurrentOne()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var limiter = new FailedAuthLimiter(clock);
        const string Attacker = "203.0.113.11";

        for (var attempt = 0; attempt < SiloAuthDefaults.MaxFailedAuthPerMinute; attempt++)
        {
            Assert.True(limiter.TryBegin(Attacker, out _));
        }

        Assert.False(limiter.TryBegin(Attacker, out _));

        // More entries than the prune threshold, so the next reservation triggers a sweep.
        for (var i = 0; i < 5000; i++)
        {
            limiter.TryBegin($"expired-{i}", out _);
        }

        clock.Advance(TimeSpan.FromSeconds(61));
        for (var attempt = 0; attempt < SiloAuthDefaults.MaxFailedAuthPerMinute; attempt++)
        {
            Assert.True(limiter.TryBegin(Attacker, out _));
        }

        Assert.False(limiter.TryBegin(Attacker, out _));

        // A sweep in the new window must drop the expired windows only.
        for (var i = 0; i < 5000; i++)
        {
            limiter.TryBegin($"expired-later-{i}", out _);
        }

        Assert.False(limiter.TryBegin(Attacker, out _));
    }

    [Fact]
    public void FailedAuthLimiter_StaleReadingDoesNotResetANewerWindow()
    {
        // Simulates the interleaving where an attempt read the clock before the minute
        // rolled over and only reaches the window lock after another attempt opened the
        // newer window. The older reading must never move that window backward or clear
        // its spent budget.
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddMinutes(1));
        var limiter = new FailedAuthLimiter(clock);
        const string Client = "203.0.113.42";

        for (var attempt = 0; attempt < SiloAuthDefaults.MaxFailedAuthPerMinute; attempt++)
        {
            Assert.True(limiter.TryBegin(Client, out _));
        }

        Assert.False(limiter.TryBegin(Client, out _));

        // The delayed attempt still carries the previous minute's timestamp.
        clock.Rewind(TimeSpan.FromMinutes(1));

        Assert.False(limiter.TryBegin(Client, out var stale));
        Assert.Equal(1, stale.WindowId);

        // The newer window still holds its budget, so the next attempt is refused too.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(limiter.TryBegin(Client, out _));
    }

    [Fact]
    public async Task FailedAuthentication_ConcurrentBurstIsAnsweredWithinTheBudget()
    {
        var limiter = new FailedAuthLimiter(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredCount = 0;

        var middleware = new FailedAuthRateLimitMiddleware(
            async context =>
            {
                if (Interlocked.Increment(ref enteredCount) == SiloAuthDefaults.MaxFailedAuthPerMinute)
                {
                    entered.TrySetResult();
                }

                await release.Task;
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            },
            limiter);

        var burst = Enumerable.Range(0, 40)
            .Select(_ => Task.Run(async () =>
            {
                var context = NewHttpContext("203.0.113.10");
                await middleware.InvokeAsync(context);
                return context.Response.StatusCode;
            }))
            .ToArray();

        // Only budgeted attempts can reach the endpoint, so this wait has a guaranteed
        // counterpart; the other requests are answered 429 without entering.
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        var statuses = await Task.WhenAll(burst);

        Assert.Equal(
            SiloAuthDefaults.MaxFailedAuthPerMinute,
            statuses.Count(status => status == StatusCodes.Status401Unauthorized));
        Assert.Equal(10, statuses.Count(status => status == StatusCodes.Status429TooManyRequests));
    }

    [Fact]
    public async Task FailedAuthRateLimit_DoesNotSpendTheBudgetOnSuccessfulResponses()
    {
        var limiter = new FailedAuthLimiter(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var middleware = new FailedAuthRateLimitMiddleware(
            context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            limiter);

        for (var request = 0; request < 200; request++)
        {
            var context = NewHttpContext("198.51.100.7");
            await middleware.InvokeAsync(context);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        }

        var contextAfter = NewHttpContext("198.51.100.7");
        await middleware.InvokeAsync(contextAfter);
        Assert.Equal(StatusCodes.Status200OK, contextAfter.Response.StatusCode);
    }

    [Fact]
    public async Task SiloAccountApi_TreatsAMidBodyDisconnectAsUnavailable()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ThrowingStream()),
        });
        var api = new SiloAccountApi(new HttpClient(handler) { BaseAddress = new Uri("http://silo.test/") });

        var result = await api.GetAccountAsync(Token, CancellationToken.None);

        Assert.Equal(SiloAccountStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task Me_SiloDisconnectsMidBody_Returns503()
    {
        var realApi = new SiloAccountApi(
            new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingStream()),
            }))
            {
                BaseAddress = new Uri("http://silo.test/"),
            });
        using var factory = CreateFactory(
            new FakeSiloAccountApi(),
            Allowlisted(Alice),
            apiOverride: realApi);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);

        using var response = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.SiloUnavailable, await ReadCodeAsync(response));
    }

    [Fact]
    public async Task HealthAndInfo_AreNotDeniedWhenTheClientBudgetIsSpent()
    {
        using var factory = CreateFactory(new FakeSiloAccountApi(), Allowlisted(Alice));
        using var client = factory.CreateClient();

        for (var attempt = 0; attempt < SiloAuthDefaults.MaxFailedAuthPerMinute; attempt++)
        {
            using var unauthenticated = await client.GetAsync(MePath);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        }

        using var limited = await client.GetAsync(MePath);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        using var health = await client.GetAsync("/livetv/healthz");
        using var info = await client.GetAsync("/livetv/api/v1/info");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.OK, info.StatusCode);
    }

    [Fact]
    public async Task FailedAuthentication_IsLimitedToThirtyPerMinute()
    {
        var api = new FakeSiloAccountApi();
        using var factory = CreateFactory(api, Allowlisted(Alice));
        using var client = factory.CreateClient();

        for (var attempt = 1; attempt <= SiloAuthDefaults.MaxFailedAuthPerMinute; attempt++)
        {
            using var unauthenticated = await client.GetAsync(MePath);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        }

        using var limited = await client.GetAsync(MePath);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.RateLimited, await ReadCodeAsync(limited));
        Assert.NotNull(limited.Headers.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, SiloAccountStatus.Valid)]
    [InlineData(HttpStatusCode.Unauthorized, SiloAccountStatus.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, SiloAccountStatus.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError, SiloAccountStatus.Unavailable)]
    [InlineData(HttpStatusCode.BadGateway, SiloAccountStatus.Unavailable)]
    [InlineData(HttpStatusCode.NotFound, SiloAccountStatus.Unavailable)]
    public async Task SiloAccountApi_MapsStatusCodes(HttpStatusCode siloStatus, SiloAccountStatus expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(siloStatus)
        {
            Content = new StringContent(
                """{"id":"42","username":"alice","role":"user","permissions":[],"download_allowed":true}"""),
        });
        var api = new SiloAccountApi(new HttpClient(handler) { BaseAddress = new Uri("http://silo.test/") });

        var result = await api.GetAccountAsync(Token, CancellationToken.None);

        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public async Task SiloAccountApi_ParsesTheAccountAndSendsTheBearer()
    {
        HttpRequestMessage? observed = null;
        var handler = new StubHandler(request =>
        {
            observed = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"42","username":"alice","role":"user","impersonation":null}"""),
            };
        });
        var api = new SiloAccountApi(new HttpClient(handler) { BaseAddress = new Uri("http://silo.test/") });

        var result = await api.GetAccountAsync(Token, CancellationToken.None);

        Assert.Equal(SiloAccountStatus.Valid, result.Status);
        Assert.Equal("42", result.Account?.Id);
        Assert.Equal("alice", result.Account?.Username);
        Assert.Equal("user", result.Account?.Role);
        Assert.Null(result.Account?.Impersonation);
        Assert.NotNull(observed);
        Assert.Equal("/api/v2/account/me", observed.RequestUri?.AbsolutePath);
        Assert.Equal(Token, observed.Headers.Authorization?.Parameter);
        Assert.Equal("Bearer", observed.Headers.Authorization?.Scheme);
    }

    [Fact]
    public async Task SiloAccountApi_DetectsImpersonation()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {"id":"42","username":"alice","role":"user",
                 "impersonation":{"active":true,"impersonator_user_id":"7","impersonator_username":"root"}}
                """),
        });
        var api = new SiloAccountApi(new HttpClient(handler) { BaseAddress = new Uri("http://silo.test/") });

        var result = await api.GetAccountAsync(Token, CancellationToken.None);

        Assert.Equal(SiloAccountStatus.Valid, result.Status);
        Assert.NotNull(result.Account?.Impersonation);
        Assert.Equal("7", result.Account?.Impersonation?.ImpersonatorUserId);
        Assert.Equal("root", result.Account?.Impersonation?.ImpersonatorUsername);
    }

    [Fact]
    public async Task SiloAccountApi_TreatsATimeoutAsUnavailable()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException(
            "The request timed out.",
            new TimeoutException()));
        var api = new SiloAccountApi(new HttpClient(handler) { BaseAddress = new Uri("http://silo.test/") });

        var result = await api.GetAccountAsync(Token, CancellationToken.None);

        Assert.Equal(SiloAccountStatus.Unavailable, result.Status);
    }

    [Theory]
    [InlineData("""{"a":"\uD800"}""", null)]
    [InlineData("""{"a":"\uD800","X-Silo-Token":"surrogate-sibling-secret"}""", "surrogate-sibling-secret")]
    [InlineData("""{"a":"\uD800Bearer surrogate-inline-secret"}""", "surrogate-inline-secret")]
    [InlineData("""{"\uD800":"x","Authorization":"Bearer surrogate-key-sibling-secret"}""", "surrogate-key-sibling-secret")]
    [InlineData("""{"\uD800Bearer key-inline-secret":"x"}""", "key-inline-secret")]
    [InlineData("""{"X-Silo-Token":"\uD800sensitive-surrogate-secret"}""", "sensitive-surrogate-secret")]
    [InlineData("""{"Name":"X-Silo-Token","Value":"nv-surrogate-secret","Extra":"\uD800"}""", "nv-surrogate-secret")]
    [InlineData("""{"Headers":"{\"a\":\"\\uD800\",\"X-Silo-Token\":\"nested-surrogate-secret\"}"}""", "nested-surrogate-secret")]
    [InlineData("""{\"a\":\"\uD800\",\"X-Silo-Token\":\"escaped-surrogate-secret\"}""", "escaped-surrogate-secret")]
    [InlineData("""{"emoji":"\uD83D\uDE00","X-Silo-Token":"valid-pair-secret"}""", "valid-pair-secret")]
    public void RedactionEnricher_HandlesMalformedSurrogatesWithoutThrowingOrLeaking(string input, string? secret)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        if (secret is not null)
        {
            Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
            Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        }
        else
        {
            Assert.NotNull(redacted);
        }
    }

    [Fact]
    public void RedactionEnricher_HandlesLiteralUnpairedUtf16SurrogateCharsWithoutWriterThrow()
    {
        var enricher = new TokenRedactionEnricher();
        var rawSurrogateInput = "{\"a\":\"" + '\uD800' + "\",\"X-Silo-Token\":\"literal-surrogate-secret\"}";

        var redacted = enricher.Enrich(rawSurrogateInput);

        Assert.DoesNotContain("literal-surrogate-secret", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedSurrogatePath_DoesNotAbortRequestLoggingOrLeakTokens()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = CreateFactory(new FakeSiloAccountApi(), Allowlisted(Alice), loggerProvider: capture);
        using var client = factory.CreateClient();

        using var surrogateResponse = await client.GetAsync("/livetv/%7B%22a%22%3A%22%5CuD800%22%7D");
        Assert.Equal(HttpStatusCode.NotFound, surrogateResponse.StatusCode);

        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("grainwave.test");
        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["RequestPath"] = """/livetv/{"a":"\uD800","X-Silo-Token":"scope-surrogate-secret"}""",
               }))
        {
            logger.LogInformation("{RequestLine}", """GET /livetv/{"a":"\uD800","Authorization":"Bearer msg-surrogate-secret"}""");
        }

        var joined = string.Join('\n', capture.Messages);
        Assert.DoesNotContain("scope-surrogate-secret", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("msg-surrogate-secret", joined, StringComparison.Ordinal);
        Assert.Contains("[redacted]", joined, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(7000)]
    [InlineData(32768)]
    public void RedactionEnricher_BoundsWorkLinearlyOnAdversarialBrackets(int bracketCount)
    {
        var enricher = new TokenRedactionEnricher();
        var inputs = new[]
        {
            new string('[', bracketCount),
            new string('[', bracketCount) + new string(']', bracketCount),
            new string('[', bracketCount) + "\\]" + new string(']', bracketCount),
            string.Concat(Enumerable.Repeat("{\\\"", bracketCount / 3)) + new string('}', bracketCount / 3),
        };

        foreach (var input in inputs)
        {
            var result = enricher.EnrichWithWorkCount(input, out var scanSteps);
            Assert.Equal(input, result);
            // Bounded near-linear work: pre-pass + loop + bounded failed-scan budget (8 * N + floor).
            Assert.True(
                scanSteps <= (input.Length * 16) + 16384,
                $"Expected linear work bound for length {input.Length}, observed {scanSteps} steps.");
        }

        var withTrailingSecret = new string('[', bracketCount) + """{"X-Silo-Token":"trailing-bracket-secret"}]""";
        var redacted = enricher.EnrichWithWorkCount(withTrailingSecret, out var secretScanSteps);
        Assert.DoesNotContain("trailing-bracket-secret", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.True(
            secretScanSteps <= (withTrailingSecret.Length * 16) + 16384,
            $"Expected linear work bound with trailing JSON, observed {secretScanSteps} steps.");
    }

    [Fact]
    public void RedactingLogger_RedactsNameDescriptorWithStringValuesAndPreservesBenign()
    {
        var capture = new CapturingLoggerProvider();
        using var factory = new TokenRedactingLoggerFactory(
            [capture],
            new StaticOptionsMonitor<LoggerFilterOptions>(
                new LoggerFilterOptions { MinLevel = LogLevel.Trace }),
            new TokenRedactionEnricher());
        var logger = factory.CreateLogger("grainwave.test");

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["Name"] = new StringValues("X-Silo-Token"),
                   ["Value"] = new StringValues("sv-single-secret"),
               }))
        {
            logger.LogInformation("single stringvalues descriptor");
        }

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["HeaderName"] = new StringValues(["Accept", "Authorization"]),
                   ["Values"] = new StringValues("Bearer sv-multi-secret"),
               }))
        {
            logger.LogInformation("multi stringvalues descriptor");
        }

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["Payload"] = new
                   {
                       Name = new StringValues("X-Silo-Token"),
                       Value = new StringValues("sv-nested-object-secret"),
                   },
               }))
        {
            logger.LogInformation("nested stringvalues object");
        }

        using (logger.BeginScope(new Dictionary<string, object?>
               {
                   ["Name"] = new StringValues("Accept"),
                   ["Value"] = new StringValues("application/json"),
               }))
        {
            logger.LogInformation("benign stringvalues descriptor");
        }

        var joined = string.Join('\n', capture.Messages);
        Assert.DoesNotContain("sv-single-secret", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("sv-multi-secret", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("sv-nested-object-secret", joined, StringComparison.Ordinal);
        Assert.Contains("application/json", joined, StringComparison.Ordinal);
        Assert.Contains("[redacted]", joined, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/livetv/%7B%22%5CuD800%22%3A%22x%22%2C%22X-Silo-Token%22%3A%22probe-surr-key-tok%22%7D", "probe-surr-key-tok")]
    [InlineData("/livetv/%7B%22%5CuD800%22:%22x%22,%22X-Silo-Token%22:%22probe-surr-key-tok%22%7D", "probe-surr-key-tok")]
    [InlineData("/livetv/%7B%22X-Silo-Token%22%3A%22%70%72%6F%62%65%2D%65%6E%63%2D%74%6F%6B%22%7D", "probe-enc-tok")]
    [InlineData("/livetv/%7B%22X-Silo-Token%22%3A%22%70%72%6F%62%65%2D%65%6E%63%2D%74%6F%6B%22%7D", "%70%72%6F%62%65%2D%65%6E%63%2D%74%6F%6B")]
    [InlineData("/livetv/%7B%22Name%22%3A%22X-Silo-Token%22%2C%22Value%22%3A%22pct-nv-secret%22%7D", "pct-nv-secret")]
    [InlineData("/livetv/%7B%22Value%22%3A%22pct-nv-rev-secret%22%2C%22Key%22%3A%22Authorization%22%7D", "pct-nv-rev-secret")]
    [InlineData("/livetv/%7B%22Headers%22%3A%22%7B%5C%22X-Silo-Token%5C%22%3A%5C%22pct-nested-secret%5C%22%7D%22%7D", "pct-nested-secret")]
    [InlineData("/livetv/%7B%5Cu0022X-Silo-Token%5Cu0022%3A%5Cu0022pct-uni-secret%5Cu0022%7D", "pct-uni-secret")]
    [InlineData("/livetv/Authorization%3A%20Bearer%20pct-unquoted-bearer", "pct-unquoted-bearer")]
    [InlineData("/livetv/X-Silo-Token%3A%20pct%20spaced%20secret", "pct spaced secret")]
    [InlineData("/livetv/X-Silo-Token%3A%20pct%20spaced%20secret", "pct%20spaced%20secret")]
    [InlineData("/livetv/%22X-Silo-Token%22%3A%22pct-trunc-secret", "pct-trunc-secret")]
    [InlineData("/livetv/%257B%2522X-Silo-Token%2522%253A%2522pct-double-secret%2522%257D", "pct-double-secret")]
    [InlineData("/livetv/%7B%22a%22%3A%22%FF%FE%22%2C%22X-Silo-Token%22%3A%22pct-badutf8-secret%22%7D", "pct-badutf8-secret")]
    [InlineData("/livetv/%7B%22%ED%A0%80%22%3A%22x%22%2C%22X-Silo-Token%22%3A%22pct-cesu8-secret%22%7D", "pct-cesu8-secret")]
    [InlineData("""{"%7B%22X-Silo-Token%22%3A%22pct-propkey-secret%22%7D":"x"}""", "pct-propkey-secret")]
    [InlineData("""{"Headers":"%7B%22X-Silo-Token%22%3A%22pct-jsonval-secret%22%7D"}""", "pct-jsonval-secret")]
    public void RedactionEnricher_RedactsPercentEncodedStructuredHeaders(string input, string secret)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.Equal(redacted, new TokenRedactionEnricher().Enrich(redacted));
    }

    [Theory]
    [InlineData("GET /livetv/stream%2Fpct-stream-tok 404", "pct-stream-tok")]
    [InlineData("GET /livetv%2Fstream%2Fpct-both-slash-tok 404", "pct-both-slash-tok")]
    [InlineData("GET /livetv/stream%2fpct-lower-tok.ts 404", "pct-lower-tok")]
    [InlineData("GET /livetv/stream%5Cpct-backslash-tok 404", "pct-backslash-tok")]
    [InlineData("GET /livetv/%73tream%2Fpct-word-tok 404", "pct-word-tok")]
    [InlineData("GET /livetv/%73tream%2Fpct-space%20part2-tok 404", "part2-tok")]
    [InlineData("GET /livetv/stream/%70%63%74%2D%68%65%78%2D%74%6F%6B 404", "pct-hex-tok")]
    [InlineData("GET /livetv/stream/%70%63%74%2D%68%65%78%2D%74%6F%6B 404", "%70%63%74%2D%68%65%78%2D%74%6F%6B")]
    [InlineData("GET /livetv/stream%252Fpct-double-stream-tok 404", "pct-double-stream-tok")]
    [InlineData("GET /livetv/api/v1/me%3Ftoken%3Dpct-query-tok 404", "pct-query-tok")]
    [InlineData("GET /livetv/api/v1/me%3Ffoo%3D1%26access_token%3Dpct-access-tok%26bar%3D2 404", "pct-access-tok")]
    [InlineData("GET /livetv/api/v1/me%3F%74oken%3Dpct-qspace%20part2-tok 404", "part2-tok")]
    [InlineData("GET /livetv/api/v1/me?token=%71%75%65%72%79%2D%68%65%78", "query-hex")]
    [InlineData("GET /livetv/api/v1/me?token=%71%75%65%72%79%2D%68%65%78", "%71%75%65%72%79%2D%68%65%78")]
    [InlineData("GET /livetv/api/v1/me%253Ftoken%253Dpct-double-query-tok 404", "pct-double-query-tok")]
    public void RedactionEnricher_RedactsPercentEncodedStreamAndQueryTokens(string input, string secret)
    {
        var redacted = new TokenRedactionEnricher().Enrich(input);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.Equal(redacted, new TokenRedactionEnricher().Enrich(redacted));
    }

    [Fact]
    public void RedactionEnricher_PreservesBenignPercentEncodedPathsAndFailsClosedPastDepthLimit()
    {
        var enricher = new TokenRedactionEnricher();

        var benignQuery = "GET /livetv/api/v1/info?q=hello%20world%2520ok";
        Assert.Equal(benignQuery, enricher.Enrich(benignQuery));

        var benignJsonPath = "/livetv/%7B%22Name%22%3A%22Accept%22%2C%22Value%22%3A%22application%2Fjson%22%7D";
        Assert.Equal(benignJsonPath, enricher.Enrich(benignJsonPath));

        // Six nested layers of % encoding exceed the bounded decode depth and must fail closed.
        var pct6 = "%" + string.Concat(Enumerable.Repeat("25", 5));
        var sixNested = $"/livetv/{pct6}7B{pct6}22X-Silo-Token{pct6}22{pct6}3A{pct6}22deep-nested-secret{pct6}22{pct6}7D";
        var redactedDeep = enricher.Enrich(sixNested);
        Assert.DoesNotContain("deep-nested-secret", redactedDeep, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redactedDeep, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(7000)]
    [InlineData(32768)]
    public void RedactionEnricher_BoundsWorkLinearlyOnAdversarialPercentPayloads(int count)
    {
        var enricher = new TokenRedactionEnricher();
        var inputs = new[]
        {
            string.Concat(Enumerable.Repeat("%5B", count)),
            string.Concat(Enumerable.Repeat("%5B", count)) + string.Concat(Enumerable.Repeat("%5D", count)),
            string.Concat(Enumerable.Repeat("%25", count)),
            string.Concat(Enumerable.Repeat("%FF", count)),
        };

        foreach (var input in inputs)
        {
            var result = enricher.EnrichWithWorkCount(input, out var scanSteps);
            Assert.NotNull(result);
            Assert.True(
                scanSteps <= (input.Length * 16) + 16384,
                $"Expected linear work bound for length {input.Length}, observed {scanSteps} steps.");
        }

        var withTrailingSecret = string.Concat(Enumerable.Repeat("%5B", count))
            + "%7B%22X-Silo-Token%22%3A%22pct-trailing-bracket-secret%22%7D%5D";
        var redacted = enricher.EnrichWithWorkCount(withTrailingSecret, out var secretScanSteps);
        Assert.DoesNotContain("pct-trailing-bracket-secret", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.True(
            secretScanSteps <= (withTrailingSecret.Length * 16) + 16384,
            $"Expected linear work bound with trailing encoded JSON, observed {secretScanSteps} steps.");
    }

    [Fact]
    public async Task KestrelJsonConsole_RedactsPercentEncodedRequestPathsInMessagesAndScopes()
    {
        const string encodedHeaderRawToken = "probe-surr-key-tok";
        const string encodedTokenRaw = "probe-enc-tok";
        const string encodedTokenHex = "%70%72%6F%62%65%2D%65%6E%63%2D%74%6F%6B";
        const string encodedStreamToken = "probe-pct-stream-tok";
        const string encodedQueryToken = "probe-pct-query-tok";

        var paths = new[]
        {
            $"/livetv/%7B%22%5CuD800%22%3A%22x%22%2C%22X-Silo-Token%22%3A%22{encodedHeaderRawToken}%22%7D",
            $"/livetv/%7B%22X-Silo-Token%22%3A%22{encodedTokenHex}%22%7D",
            $"/livetv/stream%2F{encodedStreamToken}",
            $"/livetv/api/v1/me%3Ftoken%3D{encodedQueryToken}",
        };

        var secrets = new[]
        {
            encodedHeaderRawToken,
            encodedTokenRaw,
            encodedTokenHex,
            encodedStreamToken,
            encodedQueryToken,
        };

        // Control pass without redaction confirms Kestrel's JSON console receives the raw
        // RequestPath scopes and messages for these paths.
        var control = await CaptureKestrelJsonConsoleAsync(paths, redact: false);
        Assert.Contains(encodedHeaderRawToken, control, StringComparison.Ordinal);
        Assert.Contains(encodedTokenRaw, control, StringComparison.Ordinal);
        Assert.Contains(encodedStreamToken, control, StringComparison.Ordinal);
        Assert.Contains(encodedQueryToken, control, StringComparison.Ordinal);

        var output = await CaptureKestrelJsonConsoleAsync(paths, redact: true);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        }

        Assert.Contains("[redacted]", output, StringComparison.Ordinal);
    }

    [Theory]
    // stream + JSON
    [InlineData(
        "/livetv/%2573tream/ksec-1%253Fnext%253D%257B%2522X-Silo-Token%2522%253A%2522ksec-2%2522%257D",
        "ksec-1",
        "ksec-2")]
    [InlineData(
        "/livetv/%73tream/ksec-1%3Fnext%3D%7B%22X-Silo-Token%22%3A%22ksec-2%22%7D",
        "ksec-1",
        "ksec-2")]
    [InlineData(
        "/livetv/%7B%22X-Silo-Token%22%3A%22ksec-2%22%7D%2F%73tream%2Fksec-1",
        "ksec-1",
        "ksec-2")]
    [InlineData(
        "/livetv/%73tream/ksec-1%3Fnext%3D%7B%22Name%22%3A%22X-Silo-Token%22%2C%22Value%22%3A%22ksec-2%22%7D",
        "ksec-1",
        "ksec-2")]
    // stream + query
    [InlineData(
        "/livetv/%2573tream%252Fksec-3%253F%2574oken%253Dksec-4",
        "ksec-3",
        "ksec-4")]
    [InlineData(
        "/livetv/%73tream%2Fksec-3%3F%74oken%3Dksec-4",
        "ksec-3",
        "ksec-4")]
    [InlineData(
        "/livetv/%73tream%2Fksec-3%20part2%3F%74oken%3Dksec-4",
        "part2",
        "ksec-4")]
    [InlineData(
        "/livetv/%73tream%2Fksec-3%20part2%3Ffoo%3D1&%74oken%3Dksec-4",
        "part2",
        "ksec-4")]
    // stream + Bearer
    [InlineData(
        "/livetv/%2573tream/ksec-5%253Fauth%253DBearer%2520ksec-6",
        "ksec-5",
        "ksec-6")]
    [InlineData(
        "/livetv/%73tream/ksec-5%3Fauth%3DBearer%20ksec-6",
        "ksec-5",
        "ksec-6")]
    [InlineData(
        "/livetv/Authorization%3A%20Bearer%20ksec-5%20%2F%73tream%2Fksec-6",
        "ksec-5",
        "ksec-6")]
    // header + query
    [InlineData(
        "/livetv/%257B%2522X-Silo-Token%2522%253A%2522ksec-7%2522%257D%253F%2574oken%253Dksec-8",
        "ksec-7",
        "ksec-8")]
    [InlineData(
        "/livetv/%7B%22X-Silo-Token%22%3A%22ksec-7%22%7D%3F%74oken%3Dksec-8",
        "ksec-7",
        "ksec-8")]
    [InlineData(
        "/livetv/X-Silo-Token%3A%20ksec-7%26%74oken%3Dksec-8",
        "ksec-7",
        "ksec-8")]
    [InlineData(
        "/livetv/api/v1/me%3F%74oken%3Dksec-8%23X-Silo-Token%3A%20ksec-7",
        "ksec-7",
        "ksec-8")]
    // malformed and multilevel variants
    [InlineData(
        "/livetv/%73tream/ksec-9%3Fnext%3D%7B%22X-Silo-Token%22%3A%22ksec-10",
        "ksec-9",
        "ksec-10")]
    [InlineData(
        "/livetv/%73tream/ksec-9%3Fnext%3D%7B%22%5CuD800%22%3A%22x%22%2C%22X-Silo-Token%22%3A%22ksec-10%22%7D",
        "ksec-9",
        "ksec-10")]
    [InlineData(
        "/livetv/%73tream/ksec-9%3Fnext%3D%7B%22a%22%3A%22%FF%FE%22%2C%22X-Silo-Token%22%3A%22ksec-10%22%7D",
        "ksec-9",
        "ksec-10")]
    [InlineData(
        "/livetv/%73tream/ksec-9%ZZ%3Fnext%3D%7B%22X-Silo-Token%22%3A%22ksec-10%22%7D%2",
        "ksec-9",
        "ksec-10")]
    [InlineData(
        "/livetv/%73tream/ksec-9%3Fnext%3D%7B%5C%22X-Silo-Token%5C%22%3A%5C%22ksec-10%5C%22%7D",
        "ksec-9",
        "ksec-10")]
    [InlineData(
        "/livetv/%73tream/ksec-9%3Fnext%3D%7B%5Cu0022X-Silo-Token%5Cu0022%3A%5Cu0022ksec-10%5Cu0022%7D",
        "ksec-9",
        "ksec-10")]
    [InlineData(
        "/livetv/%2573tream%252Fksec-11%3F%74oken%3Dksec-12",
        "ksec-11",
        "ksec-12")]
    [InlineData(
        "/livetv/%73tream/ksec-11%3Fnext%3D%257B%2522X-Silo-Token%2522%253A%2522ksec-12%2522%257D",
        "ksec-11",
        "ksec-12")]
    [InlineData(
        "/livetv/%25252573tream/ksec-13%2525253Fnext%2525253D%2525257B%25252522X-Silo-Token%25252522%2525253A%25252522ksec-14%25252522%2525257D",
        "ksec-13",
        "ksec-14")]
    [InlineData(
        "/livetv/%2525252573tream/ksec-15%252525253Fnext%252525253D%252525257B%2525252522X-Silo-Token%2525252522%252525253A%2525252522ksec-16%2525252522%252525257D",
        "ksec-15",
        "ksec-16")]
    public void RedactionEnricher_RedactsMixedPercentEncodedCredentials(string input, string firstSecret, string secondSecret)
    {
        var enricher = new TokenRedactionEnricher();
        var redacted = enricher.Enrich(input);

        Assert.DoesNotContain(firstSecret, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecret, redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.Equal(redacted, enricher.Enrich(redacted));
    }

    [Theory]
    [InlineData(7000)]
    [InlineData(32768)]
    public void RedactionEnricher_BoundsWorkLinearlyOnAdversarialMixedPercentPayloads(int count)
    {
        var enricher = new TokenRedactionEnricher();
        var payload = string.Concat(Enumerable.Repeat("%5B", count))
            + "%2F%73tream%2Fksec-bound-1%3Fnext%3D%7B%22X-Silo-Token%22%3A%22ksec-bound-2%22%7D%5D";

        var redacted = enricher.EnrichWithWorkCount(payload, out var scanSteps);

        Assert.DoesNotContain("ksec-bound-1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("ksec-bound-2", redacted, StringComparison.Ordinal);
        Assert.Contains("[redacted]", redacted, StringComparison.Ordinal);
        Assert.True(
            scanSteps <= (payload.Length * 16) + 16384,
            $"Expected linear work bound for mixed payload length {payload.Length}, observed {scanSteps} steps.");
    }

    [Fact]
    public async Task KestrelJsonConsole_RedactsMixedPercentEncodedCredentialsInMessagesAndScopes()
    {
        var paths = new[]
        {
            "/livetv/%2573tream/ksec-1%253Fnext%253D%257B%2522X-Silo-Token%2522%253A%2522ksec-2%2522%257D",
            "/livetv/%2573tream%252Fksec-3%253F%2574oken%253Dksec-4",
            "/livetv/%2573tream/ksec-5%253Fauth%253DBearer%2520ksec-6",
            "/livetv/%257B%2522X-Silo-Token%2522%253A%2522ksec-7%2522%257D%253F%2574oken%253Dksec-8",
        };

        var secrets = new[]
        {
            "ksec-1",
            "ksec-2",
            "ksec-3",
            "ksec-4",
            "ksec-5",
            "ksec-6",
            "ksec-7",
            "ksec-8",
        };

        var control = await CaptureKestrelJsonConsoleAsync(paths, redact: false);
        foreach (var secret in secrets)
        {
            Assert.Contains(secret, control, StringComparison.Ordinal);
        }

        var output = await CaptureKestrelJsonConsoleAsync(paths, redact: true);
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
        }

        Assert.Contains("[redacted]", output, StringComparison.Ordinal);
    }

    private static LiveTvUser LiveTv(SiloAccount account, bool enabled = true) =>
        new(account.Id, account.Username, enabled, "main", 6);

    private static FakeUserStore Allowlisted(SiloAccount account)
    {
        var store = new FakeUserStore();
        store[account.Id] = LiveTv(account);
        return store;
    }

    private static ClaimsPrincipal Principal(string role, params (string Type, string Value)[] extra)
    {
        var claims = new List<Claim> { new(SiloClaims.Role, role), new(SiloClaims.UserId, "7") };
        claims.AddRange(extra.Select(claim => new Claim(claim.Type, claim.Value)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static DefaultHttpContext NewHttpContext(string remoteIp)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static WebApplicationFactory<Program> CreateFactory(
        FakeSiloAccountApi api,
        IUserStore store,
        FakeTimeProvider? clock = null,
        ILoggerProvider? loggerProvider = null,
        ISiloAccountApi? apiOverride = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton(apiOverride ?? (ISiloAccountApi)api);
                services.RemoveAll<IUserStore>();
                services.AddSingleton(store);

                if (clock is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                }
            });

            if (loggerProvider is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(loggerProvider));
            }
        });
    }

    private sealed class FakeSiloAccountApi : ISiloAccountApi
    {
        private int _calls;

        public Func<string, SiloAccountResult> Respond { get; set; } =
            _ => SiloAccountResult.Unavailable();

        public int Calls => Volatile.Read(ref _calls);

        public string? LastToken { get; private set; }

        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            LastToken = token;
            return Task.FromResult(Respond(token));
        }
    }

    private sealed class FakeUserStore : IUserStore
    {
        private readonly ConcurrentDictionary<string, LiveTvUser> _users = new(StringComparer.Ordinal);

        public LiveTvUser this[string siloUserId]
        {
            set => _users[siloUserId] = value;
        }

        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.TryGetValue(siloUserId, out var user) ? user : null);
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);

        public void Rewind(TimeSpan by) => _now = _now.Subtract(by);
    }

    private sealed class ThrowingScopeValue
    {
        public string Boom => throw new InvalidOperationException("scope value cannot be read");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new HttpIOException(
                HttpRequestError.ResponseEnded,
                "The response ended prematurely.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Runs the real JSON console provider with its output pointed at a string writer, then
    /// returns the emitted text. The console provider captures Console.Out when it is
    /// constructed, so the redirect wraps construction and logging together.
    /// </summary>
    private static string CaptureJsonConsole(string message, string scopeValue, bool redact) =>
        CaptureJsonConsole(
            logger =>
            {
                using (logger.BeginScope(new Dictionary<string, object?> { ["Headers"] = scopeValue }))
                {
                    logger.LogInformation("{Detail}", message);
                }
            },
            redact);

    private static string CaptureJsonConsole(Action<ILogger> emit, bool redact)
    {
        var capture = new ThreadSafeStringWriter();
        var original = Console.Out;
        Console.SetOut(capture);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                logging.AddJsonConsole(options => options.IncludeScopes = true);
            });

            var provider = services.BuildServiceProvider();
            try
            {
                if (redact)
                {
                    using var factory = new TokenRedactingLoggerFactory(
                        provider.GetServices<ILoggerProvider>(),
                        provider.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
                        new TokenRedactionEnricher());
                    emit(factory.CreateLogger("grainwave.json"));
                }
                else
                {
                    emit(provider.GetRequiredService<ILoggerFactory>().CreateLogger("grainwave.json"));
                }
            }
            finally
            {
                provider.Dispose();
            }
        }
        finally
        {
            Console.SetOut(original);
        }

        return capture.ToString();
    }

    private static JsonDocument FindJsonEntry(string output, string category)
    {
        foreach (var line in output.Split(
                     '\n',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("Category", out var value)
                && value.GetString() == category)
            {
                return document;
            }

            document.Dispose();
        }

        Assert.Fail($"No JSON console entry for {category} in: {output}");
        return null!;
    }

    private static async Task<string> CaptureKestrelJsonConsoleAsync(IReadOnlyList<string> rawPaths, bool redact)
    {
        var capture = new ThreadSafeStringWriter();
        var original = Console.Out;
        Console.SetOut(capture);
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Production",
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                ["GRAINWAVE_PUBLIC_URLS"] = "http://127.0.0.1:0",
                ["GRAINWAVE_ADMIN_URLS"] = "http://127.0.0.1:0",
            });
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Information);
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Information);
            builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);

            builder.Services.AddOptions<GatewayOptions>()
                .Configure<IConfiguration>((options, configuration) => options.Load(configuration));
            builder.Services.AddGatewayAuthentication();
            builder.Services.AddSingleton<ISiloAccountApi>(new FakeSiloAccountApi());
            builder.Services.AddSingleton<IUserStore>(new FakeUserStore());

            if (redact)
            {
                builder.Services.AddSingleton<TokenRedactionEnricher>();
                builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(provider =>
                    new TokenRedactingLoggerFactory(
                        provider.GetServices<ILoggerProvider>(),
                        provider.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
                        provider.GetRequiredService<TokenRedactionEnricher>())));
            }

            builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));

            await using var app = builder.Build();
            app.UseMiddleware<PublicPathBaseMiddleware>();
            app.UseRouting();
            app.UseMiddleware<FailedAuthRateLimitMiddleware>();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGet("/api/v1/me", () => Results.Ok()).RequireAuthorization(GatewayPolicies.LiveTvUser);
            await app.StartAsync();

            try
            {
                var address = Assert.Single(app.Urls);
                var port = new Uri(address).Port;

                foreach (var rawPath in rawPaths)
                {
                    using var tcp = new TcpClient();
                    await tcp.ConnectAsync(IPAddress.Loopback, port);
                    await using var stream = tcp.GetStream();
                    var request = $"GET {rawPath} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n";
                    var bytes = Encoding.ASCII.GetBytes(request);
                    await stream.WriteAsync(bytes);
                    await stream.FlushAsync();

                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    _ = await reader.ReadToEndAsync();
                }

                // Allow the ConsoleLogger background processor to flush queued entries.
                await Task.Delay(150);
            }
            finally
            {
                await app.StopAsync();
            }
        }
        finally
        {
            Console.SetOut(original);
        }

        return capture.ToString();
    }

    private sealed class ThreadSafeStringWriter : TextWriter
    {
        private readonly object _gate = new();
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _buffer.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                _buffer.Append(value);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_gate)
            {
                _buffer.Append(buffer, index, count);
            }
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            lock (_gate)
            {
                _buffer.Append(buffer);
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ConcurrentQueue<Exception?> Exceptions { get; } = new();

        public ConcurrentQueue<object?> ScopeStates { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            private readonly List<string> _scopes = [];

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                owner.ScopeStates.Enqueue(state);
                var text = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join("; ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                    : state.ToString() ?? string.Empty;

                _scopes.Add(text);
                return new Scope(this, text);
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var scopes = _scopes.Count == 0 ? string.Empty : string.Join(" | ", _scopes) + " || ";
                owner.Messages.Enqueue(scopes + formatter(state, exception));
                owner.Exceptions.Enqueue(exception);
            }

            private sealed class Scope(CapturingLogger owner, string text) : IDisposable
            {
                public void Dispose() => owner._scopes.Remove(text);
            }
        }
    }
}
