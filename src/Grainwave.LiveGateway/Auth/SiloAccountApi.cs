// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Calls Silo's <c>/api/v2/account/me</c> with the caller's bearer. Any outcome other
/// than a usable account is reported, never thrown, so the handler can fail closed.
/// </summary>
public sealed class SiloAccountApi(HttpClient client) : ISiloAccountApi
{
    public async Task<SiloAccountResult> GetAccountAsync(
        string token,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SiloAuthDefaults.AccountPath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return SiloAccountResult.Unauthorized();
            }

            if (!response.IsSuccessStatusCode)
            {
                return SiloAccountResult.Unavailable();
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken);

            return Parse(document.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller went away; let the request abort instead of reporting a Silo
            // outage it did not observe.
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
            or TaskCanceledException
            or JsonException
            or IOException
            or InvalidOperationException)
        {
            // Includes the HttpClient timeout (TaskCanceledException), a malformed body,
            // an unreachable host and a mid-body disconnect (HttpIOException derives from
            // IOException). The token is never part of the message.
            return SiloAccountResult.Unavailable();
        }
    }

    private static SiloAccountResult Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return SiloAccountResult.Unavailable();
        }

        var id = ReadId(root, "id");
        var username = ReadString(root, "username");
        var role = ReadString(root, "role");

        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(username) || string.IsNullOrEmpty(role))
        {
            return SiloAccountResult.Unavailable();
        }

        SiloImpersonation? impersonation = null;
        if (root.TryGetProperty("impersonation", out var impersonationElement)
            && impersonationElement.ValueKind == JsonValueKind.Object)
        {
            impersonation = new SiloImpersonation(
                ReadId(impersonationElement, "impersonator_user_id"),
                ReadString(impersonationElement, "impersonator_username"));
        }

        return SiloAccountResult.Valid(new SiloAccount(id, username, role, impersonation));
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // Silo's v2 ID serializes as a string; the numeric branch keeps a v1-shaped body
    // from being mistaken for an outage.
    private static string? ReadId(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }
}
