// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Provisioning;

/// <summary>
/// Typed HTTP client for Dispatcharr backends. Authenticates admin calls via
/// <c>X-API-Key</c> from each backend's <c>adminApiKeyFile</c> and never logs
/// credentials or raw request/response bodies.
/// </summary>
public sealed class DispatcharrClient : IDispatcharrClient
{
    private const int AdminUserLevelThreshold = 10;
    internal const int MaxPaginationPages = 100;

    internal static HttpMessageHandler CreatePrimaryHandler() =>
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<DispatcharrClient> _logger;

    public DispatcharrClient(HttpClient httpClient, ILogger<DispatcharrClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DispatcharrUser?> GetUserByUsernameAsync(
        DispatcharrBackendConfig backend,
        string username,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var path = $"api/accounts/users/?username={Uri.EscapeDataString(username)}";
        DispatcharrUser? matched = null;

        await ReadPagesCoreAsync<DispatcharrUser>(
            backend,
            path,
            "GetUserByUsername",
            pageItems =>
            {
                foreach (var item in pageItems)
                {
                    if (!string.Equals(item.Username, username, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (matched is not null)
                    {
                        throw new DispatcharrClientException(
                            $"Dispatcharr backend '{backend.Id}' returned multiple users matching '{username}'.");
                    }

                    matched = item;
                }

                return true;
            },
            cancellationToken);

        return matched;
    }

    public async Task<DispatcharrUser?> GetUserByIdAsync(
        DispatcharrBackendConfig backend,
        int userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Get,
            $"api/accounts/users/{userId}/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(backend, "GetUserById", response, cancellationToken);
        return await ReadRequiredJsonAsync<DispatcharrUser>(backend, "GetUserById", response, cancellationToken);
    }

    public async Task<DispatcharrUser> CreateUserAsync(
        DispatcharrBackendConfig backend,
        DispatcharrCreateUserRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(request);

        if (request.UserLevel >= AdminUserLevelThreshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Grainwave never provisions Dispatcharr admin-level users.");
        }

        var payload = new JsonObject
        {
            ["username"] = request.Username,
            ["password"] = request.Password,
            ["user_level"] = request.UserLevel,
            ["channel_profiles"] = new JsonArray(request.ChannelProfiles.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
            ["stream_limit"] = request.StreamLimit,
            ["custom_properties"] = new JsonObject
            {
                ["xc_password"] = request.XcPassword,
                ["dvr_access"] = request.DvrAccess,
            },
        };

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/accounts/users/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "CreateUser", response, cancellationToken);
        return await ReadRequiredJsonAsync<DispatcharrUser>(backend, "CreateUser", response, cancellationToken);
    }

    public async Task<DispatcharrUser> UpdateUserAsync(
        DispatcharrBackendConfig backend,
        int userId,
        DispatcharrUpdateUserRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(request);

        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        if (request.UserLevel is >= AdminUserLevelThreshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "Grainwave never grants Dispatcharr admin-level privileges.");
        }

        var payload = new JsonObject();
        if (request.UserLevel.HasValue)
        {
            payload["user_level"] = request.UserLevel.Value;
        }

        if (request.ChannelProfiles is not null)
        {
            payload["channel_profiles"] = new JsonArray(
                request.ChannelProfiles.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());
        }

        if (request.StreamLimit.HasValue)
        {
            payload["stream_limit"] = request.StreamLimit.Value;
        }

        if (request.CustomProperties is not null)
        {
            var customProps = new JsonObject();
            foreach (var (key, value) in request.CustomProperties)
            {
                customProps[key] = value switch
                {
                    null => null,
                    string s => JsonValue.Create(s),
                    bool b => JsonValue.Create(b),
                    int i => JsonValue.Create(i),
                    long l => JsonValue.Create(l),
                    _ => JsonSerializer.SerializeToNode(value, JsonOptions),
                };
            }

            payload["custom_properties"] = customProps;
        }

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Patch,
            $"api/accounts/users/{userId}/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "UpdateUser", response, cancellationToken);
        return await ReadRequiredJsonAsync<DispatcharrUser>(backend, "UpdateUser", response, cancellationToken);
    }

    public async Task<string> GenerateApiKeyAsync(
        DispatcharrBackendConfig backend,
        int userId,
        string? fallbackUsername = null,
        string? fallbackPassword = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        var payload = new JsonObject { ["user_id"] = userId };
        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/accounts/api-keys/generate/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            var body = await ReadRequiredJsonAsync<ApiKeyGenerateResponse>(
                backend,
                "GenerateApiKey",
                response,
                cancellationToken);

            var targetsRequestedUser = body.User is null || body.User.Id == userId;
            if (targetsRequestedUser && !string.IsNullOrWhiteSpace(body.Key))
            {
                return body.Key;
            }

            if (targetsRequestedUser)
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned an empty API key.",
                    response.StatusCode);
            }
        }
        else if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
                 || string.IsNullOrWhiteSpace(fallbackUsername)
                 || string.IsNullOrWhiteSpace(fallbackPassword))
        {
            await EnsureSuccessAsync(backend, "GenerateApiKey", response, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(fallbackUsername) || string.IsNullOrWhiteSpace(fallbackPassword))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' did not issue an API key for target user {userId}.",
                response.StatusCode);
        }

        _logger.LogInformation(
            "Target-user API key generation unavailable on backend {BackendId}; falling back to user JWT token login",
            backend.Id);

        var jwt = await ObtainUserJwtAsync(backend, fallbackUsername, fallbackPassword, cancellationToken);
        using var emptyContent = new StringContent("{}", Encoding.UTF8, "application/json");
        using var requestMessage = new HttpRequestMessage(
            HttpMethod.Post,
            BuildUri(backend, "api/accounts/api-keys/generate/"))
        {
            Content = emptyContent,
        };
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var fallbackResponse = await SendRawAsync(
            backend,
            "GenerateApiKeyWithJwt",
            requestMessage,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "GenerateApiKeyWithJwt", fallbackResponse, cancellationToken);
        var fallbackBody = await ReadRequiredJsonAsync<ApiKeyGenerateResponse>(
            backend,
            "GenerateApiKeyWithJwt",
            fallbackResponse,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(fallbackBody.Key))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an empty API key via JWT fallback.",
                fallbackResponse.StatusCode);
        }

        return fallbackBody.Key;
    }

    public async Task RevokeApiKeyAsync(
        DispatcharrBackendConfig backend,
        int userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        var payload = new JsonObject { ["user_id"] = userId };
        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/accounts/api-keys/revoke/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(backend, "RevokeApiKey", response, cancellationToken);
    }

    public async Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (profileId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(profileId));
        }

        var rawChannels = await ReadAllPagesAsync<RawDispatcharrChannel>(
            backend,
            $"api/channels/channels/?channel_profile_id={profileId.ToString(CultureInfo.InvariantCulture)}",
            "GetChannels",
            cancellationToken);

        var result = new List<DispatcharrChannel>(rawChannels.Count);
        foreach (var ch in rawChannels)
        {
            result.Add(new DispatcharrChannel(
                ch.Id,
                ch.Uuid ?? string.Empty,
                ch.ChannelNumber,
                ch.Name ?? string.Empty,
                ch.TvgId,
                ch.EpgDataId,
                ch.ChannelGroupId,
                ch.LogoId,
                ch.HiddenFromOutput,
                ch.IsAdult,
                ch.CatchupDays,
                ch.AutoCreated,
                ch.EffectiveName ?? ch.Name ?? string.Empty,
                ch.EffectiveChannelNumber ?? ch.ChannelNumber,
                ch.EffectiveChannelGroupId ?? ch.ChannelGroupId ?? 0,
                ch.EffectiveLogoId ?? ch.LogoId ?? 0,
                ch.EffectiveTvgId ?? ch.TvgId ?? string.Empty,
                ch.EffectiveEpgDataId ?? ch.EpgDataId ?? 0));
        }

        return result;
    }

    public async Task<IReadOnlyList<DispatcharrChannelStreams>> GetChannelsWithStreamsAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (profileId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(profileId));
        }

        // Stream objects carry provider URLs with credentials; never keep or surface body text.
        var rawChannels = await ReadAllPagesAsync<RawDispatcharrChannelStreams?>(
            backend,
            $"api/channels/channels/?channel_profile_id={profileId.ToString(CultureInfo.InvariantCulture)}&include_streams=true",
            "GetChannelsWithStreams",
            cancellationToken,
            redactJsonError: true);

        var result = new List<DispatcharrChannelStreams>(rawChannels.Count);
        foreach (var raw in rawChannels)
        {
            result.Add(MapRequiredChannelStreams(backend, "GetChannelsWithStreams", raw, expectedChannelId: null));
        }

        return result;
    }

    public async Task<DispatcharrChannelStreams?> GetChannelWithStreamsAsync(
        DispatcharrBackendConfig backend,
        int channelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (channelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Get,
            $"api/channels/channels/{channelId.ToString(CultureInfo.InvariantCulture)}/?include_streams=true",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(backend, "GetChannelWithStreams", response, cancellationToken);

        RawDispatcharrChannelStreams? raw;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            raw = await JsonSerializer.DeserializeAsync<RawDispatcharrChannelStreams>(
                stream,
                JsonOptions,
                cancellationToken);
        }
        catch (JsonException)
        {
            // Do not attach JsonException so response snippets (provider URLs) cannot enter exceptions or logs.
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned unreadable channel stream data for GetChannelWithStreams.",
                response.StatusCode);
        }

        return MapRequiredChannelStreams(
            backend,
            "GetChannelWithStreams",
            raw,
            expectedChannelId: channelId,
            response.StatusCode);
    }

    public async Task<IReadOnlyList<DispatcharrHiddenChannel>> ListHiddenChannelsAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);

        var rawChannels = await ReadAllPagesAsync<RawDispatcharrHiddenChannel?>(
            backend,
            "api/channels/channels/?visibility_filter=hidden",
            "ListHiddenChannels",
            cancellationToken,
            redactJsonError: true);

        var result = new List<DispatcharrHiddenChannel>(rawChannels.Count);
        foreach (var raw in rawChannels)
        {
            result.Add(MapRequiredHiddenChannel(backend, "ListHiddenChannels", raw));
        }

        return result;
    }

    public async Task<DispatcharrChannelDetails?> GetChannelDetailsAsync(
        DispatcharrBackendConfig backend,
        int channelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (channelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Get,
            $"api/channels/channels/{channelId.ToString(CultureInfo.InvariantCulture)}/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(backend, "GetChannelDetails", response, cancellationToken);
        var raw = await ReadRequiredJsonAsync<RawDispatcharrChannelDetails>(
            backend,
            "GetChannelDetails",
            response,
            cancellationToken,
            redactJsonError: true);

        return MapRequiredChannelDetails(
            backend,
            "GetChannelDetails",
            raw,
            expectedChannelId: channelId,
            response.StatusCode);
    }

    public async Task<DispatcharrHiddenChannel> CreateHiddenChannelAsync(
        DispatcharrBackendConfig backend,
        DispatcharrCreateHiddenChannelRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name);

        if (request.ChannelGroupId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "ChannelGroupId must be at least 1.");
        }

        if (request.LogoId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "LogoId must be positive when specified.");
        }

        if (request.StreamProfileId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "StreamProfileId must be positive when specified.");
        }

        if (request.StreamIds is null || request.StreamIds.Count == 0)
        {
            throw new ArgumentException("StreamIds must contain at least one stream id.", nameof(request));
        }

        var streams = new JsonArray();
        for (var i = 0; i < request.StreamIds.Count; i++)
        {
            var streamId = request.StreamIds[i];
            if (streamId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "StreamIds must contain only positive stream ids.");
            }

            streams.Add(JsonValue.Create(streamId));
        }

        // Send explicit null channel_number (else Dispatcharr assigns one) and empty
        // channel_profile_ids (else Dispatcharr adds the channel to every profile).
        // Never send tvg_id or epg_data_id.
        var payload = new JsonObject
        {
            ["name"] = request.Name,
            ["logo_id"] = request.LogoId,
            ["stream_profile_id"] = request.StreamProfileId,
            ["channel_group_id"] = request.ChannelGroupId,
            ["streams"] = streams,
            ["channel_number"] = null,
            ["hidden_from_output"] = true,
            ["channel_profile_ids"] = new JsonArray(),
        };

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/channels/channels/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "CreateHiddenChannel", response, cancellationToken);
        var raw = await ReadRequiredJsonAsync<RawDispatcharrHiddenChannel>(
            backend,
            "CreateHiddenChannel",
            response,
            cancellationToken,
            redactJsonError: true);

        return MapRequiredHiddenChannel(backend, "CreateHiddenChannel", raw, response.StatusCode);
    }

    public async Task<bool> DeleteChannelAsync(
        DispatcharrBackendConfig backend,
        int channelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (channelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Delete,
            $"api/channels/channels/{channelId.ToString(CultureInfo.InvariantCulture)}/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(backend, "DeleteChannel", response, cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);

        return await ReadAllPagesAsync<DispatcharrCategory>(
            backend,
            "api/channels/groups/",
            "GetCategories",
            cancellationToken);
    }

    public async Task<DispatcharrCategory> CreateChannelGroupAsync(
        DispatcharrBackendConfig backend,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var payload = new JsonObject
        {
            ["name"] = name,
        };

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/channels/groups/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "CreateChannelGroup", response, cancellationToken);
        var created = await ReadRequiredJsonAsync<DispatcharrCategory>(
            backend,
            "CreateChannelGroup",
            response,
            cancellationToken,
            redactJsonError: true);

        if (created.Id <= 0 || string.IsNullOrWhiteSpace(created.Name))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an invalid channel group payload for CreateChannelGroup.",
                response.StatusCode);
        }

        return created;
    }

    public async Task<IReadOnlyList<DispatcharrChannelProfile>> ListChannelProfilesAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);

        var rawProfiles = await ReadAllPagesAsync<RawDispatcharrChannelProfile?>(
            backend,
            "api/channels/profiles/",
            "ListChannelProfiles",
            cancellationToken,
            redactJsonError: true);

        var result = new List<DispatcharrChannelProfile>(rawProfiles.Count);
        foreach (var raw in rawProfiles)
        {
            result.Add(MapRequiredChannelProfile(backend, "ListChannelProfiles", raw));
        }

        return result;
    }

    public async Task<DispatcharrChannelProfile> CreateEmptyChannelProfileAsync(
        DispatcharrBackendConfig backend,
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var payload = new JsonObject
        {
            ["name"] = name,
            ["start_empty"] = true,
        };

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/channels/profiles/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "CreateEmptyChannelProfile", response, cancellationToken);
        var raw = await ReadRequiredJsonAsync<RawDispatcharrChannelProfile>(
            backend,
            "CreateEmptyChannelProfile",
            response,
            cancellationToken,
            redactJsonError: true);

        var profile = MapRequiredChannelProfile(backend, "CreateEmptyChannelProfile", raw, response.StatusCode);
        if (profile.ChannelIds.Count > 0)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' created channel profile {profile.Id} with {profile.ChannelIds.Count} enabled channels despite start_empty=true.",
                response.StatusCode);
        }

        return profile;
    }

    public async Task<bool> DeleteChannelProfileAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (profileId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profileId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Delete,
            $"api/channels/profiles/{profileId.ToString(CultureInfo.InvariantCulture)}/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(backend, "DeleteChannelProfile", response, cancellationToken);
        return true;
    }

    public async Task<DispatcharrProfileMembershipUpdateResult> UpdateChannelProfileMembershipAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        IReadOnlyList<int> enableIds,
        IReadOnlyList<int> disableIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (profileId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profileId));
        }

        ArgumentNullException.ThrowIfNull(enableIds);
        ArgumentNullException.ThrowIfNull(disableIds);

        var enableSet = new HashSet<int>();
        var channels = new JsonArray();

        for (var i = 0; i < enableIds.Count; i++)
        {
            var channelId = enableIds[i];
            if (channelId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(enableIds), "Channel ids must be positive.");
            }

            if (enableSet.Add(channelId))
            {
                channels.Add(new JsonObject
                {
                    ["channel_id"] = channelId,
                    ["enabled"] = true,
                });
            }
        }

        var disableSet = new HashSet<int>();
        for (var i = 0; i < disableIds.Count; i++)
        {
            var channelId = disableIds[i];
            if (channelId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(disableIds), "Channel ids must be positive.");
            }

            if (enableSet.Contains(channelId))
            {
                throw new ArgumentException(
                    $"Channel id {channelId} cannot appear in both enableIds and disableIds.",
                    nameof(disableIds));
            }

            if (disableSet.Add(channelId))
            {
                channels.Add(new JsonObject
                {
                    ["channel_id"] = channelId,
                    ["enabled"] = false,
                });
            }
        }

        if (channels.Count == 0)
        {
            return DispatcharrProfileMembershipUpdateResult.Success;
        }

        var payload = new JsonObject
        {
            ["channels"] = channels,
        };

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Patch,
            $"api/channels/profiles/{profileId.ToString(CultureInfo.InvariantCulture)}/channels/bulk-update/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return DispatcharrProfileMembershipUpdateResult.Success;
        }

        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var invalidChannels = await TryReadInvalidChannelsAsync(response, cancellationToken);
            if (invalidChannels is { Count: > 0 })
            {
                return DispatcharrProfileMembershipUpdateResult.WithInvalidChannels(invalidChannels);
            }
        }

        await EnsureSuccessAsync(backend, "UpdateChannelProfileMembership", response, cancellationToken);
        return DispatcharrProfileMembershipUpdateResult.Success;
    }

    public async Task<DispatcharrGridResult> GetGridAsync(
        DispatcharrBackendConfig backend,
        DateTimeOffset start,
        DateTimeOffset end,
        int profileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (profileId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(profileId));
        }

        if (end <= start)
        {
            throw new ArgumentException("Grid end time must be after start time.", nameof(end));
        }

        // Dispatcharr rejects epoch seconds with 400 and requires ISO 8601 UTC.
        var startIso = start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var endIso = end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var path =
            $"api/epg/grid/?start={Uri.EscapeDataString(startIso)}&end={Uri.EscapeDataString(endIso)}&channel_profile_id={profileId.ToString(CultureInfo.InvariantCulture)}";

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Get,
            path,
            content: null,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "GetGrid", response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await ParseGridStreamAsync(stream, cancellationToken);
    }

    public async Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(
        DispatcharrBackendConfig backend,
        IReadOnlyList<string>? channelUuids = null,
        IReadOnlyList<int>? epgDataIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (channelUuids is not null && epgDataIds is not null)
        {
            throw new ArgumentException("Provide either channelUuids or epgDataIds, not both.");
        }

        var payload = new JsonObject();
        if (channelUuids is not null)
        {
            payload["channel_uuids"] = new JsonArray(
                channelUuids.Select(uuid => (JsonNode)JsonValue.Create(uuid)).ToArray());
        }
        else if (epgDataIds is not null)
        {
            payload["epg_data_ids"] = new JsonArray(
                epgDataIds.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());
        }

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/epg/current-programs/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "GetCurrentPrograms", response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var (rawPrograms, nextRaw) = await ReadListPageAsync<RawCurrentProgram>(stream, cancellationToken);
        if (!string.IsNullOrWhiteSpace(nextRaw))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an unexpected paginated 'next' cursor for GetCurrentPrograms.");
        }

        var result = new List<DispatcharrCurrentProgram>(rawPrograms.Count);
        foreach (var raw in rawPrograms)
        {
            result.Add(new DispatcharrCurrentProgram(
                ReadFlexibleId(raw.Id),
                ParseOptionalDateTime(raw.StartTime),
                ParseOptionalDateTime(raw.EndTime),
                raw.Title,
                raw.SubTitle,
                raw.Description,
                raw.TvgId,
                raw.Season,
                raw.Episode,
                raw.IsNew,
                raw.IsLive,
                raw.IsPremiere,
                raw.IsFinale,
                raw.ChannelUuid,
                raw.EpgDataId,
                raw.Parsing));
        }

        return result;
    }

    public async Task<DispatcharrLogoResult?> GetLogoAsync(
        DispatcharrBackendConfig backend,
        int logoId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (logoId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(logoId));
        }

        // Logo cache endpoint is AllowAny on Dispatcharr; omit admin API key.
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildUri(backend, $"api/channels/logos/{logoId.ToString(CultureInfo.InvariantCulture)}/cache"));

        using var response = await SendRawAsync(
            backend,
            "GetLogo",
            request,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(backend, "GetLogo", response, cancellationToken);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return new DispatcharrLogoResult(bytes, contentType);
    }

    public async Task<IReadOnlyList<DispatcharrRecording>> ListRecordingsAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);

        var rawList = await ReadAllPagesAsync<RawDispatcharrRecording>(
            backend,
            "api/channels/recordings/",
            "ListRecordings",
            cancellationToken);

        var result = new List<DispatcharrRecording>(rawList.Count);
        foreach (var raw in rawList)
        {
            if (TryMapRecording(raw, out var mapped))
            {
                result.Add(mapped);
            }
        }

        return result;
    }

    public async Task<IReadOnlySet<int>> ListRecordedChannelIdsAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);

        var rawList = await ReadAllPagesAsync<RawDispatcharrRecording?>(
            backend,
            "api/channels/recordings/",
            "ListRecordedChannelIds",
            cancellationToken);

        var channelIds = new HashSet<int>();
        foreach (var raw in rawList)
        {
            if (raw is not { Channel: > 0 })
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned a recording without a readable channel for ListRecordedChannelIds.");
            }

            channelIds.Add(raw.Channel);
        }

        return channelIds;
    }

    public async Task<DispatcharrRecording?> GetRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (recordingId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recordingId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Get,
            $"api/channels/recordings/{recordingId.ToString(CultureInfo.InvariantCulture)}/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(backend, "GetRecording", response, cancellationToken);
        var raw = await ReadRequiredJsonAsync<RawDispatcharrRecording>(
            backend,
            "GetRecording",
            response,
            cancellationToken);

        if (!TryMapRecording(raw, out var mapped))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an invalid recording payload for GetRecording.",
                response.StatusCode);
        }

        return mapped;
    }

    public async Task<DispatcharrRecording> CreateRecordingAsync(
        DispatcharrBackendConfig backend,
        DispatcharrCreateRecordingRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "ChannelId must be positive.");
        }

        if (request.EndTime <= request.StartTime)
        {
            throw new ArgumentException("Recording end time must be after start time.", nameof(request));
        }

        var customProperties = new JsonObject();
        if (!string.IsNullOrWhiteSpace(request.Title)
            || !string.IsNullOrWhiteSpace(request.SubTitle)
            || !string.IsNullOrWhiteSpace(request.Description))
        {
            var program = new JsonObject();
            if (!string.IsNullOrWhiteSpace(request.Title))
            {
                program["title"] = request.Title;
            }

            if (!string.IsNullOrWhiteSpace(request.SubTitle))
            {
                program["sub_title"] = request.SubTitle;
            }

            if (!string.IsNullOrWhiteSpace(request.Description))
            {
                program["description"] = request.Description;
            }

            customProperties["program"] = program;
        }

        var payload = new JsonObject
        {
            ["channel"] = request.ChannelId,
            ["start_time"] = request.StartTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["end_time"] = request.EndTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["custom_properties"] = customProperties,
        };

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            "api/channels/recordings/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "CreateRecording", response, cancellationToken);
        var raw = await ReadRequiredJsonAsync<RawDispatcharrRecording>(
            backend,
            "CreateRecording",
            response,
            cancellationToken);

        if (!TryMapRecording(raw, out var mapped))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an invalid recording payload for CreateRecording.",
                response.StatusCode);
        }

        return mapped;
    }

    public async Task<bool> DeleteRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (recordingId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recordingId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Delete,
            $"api/channels/recordings/{recordingId.ToString(CultureInfo.InvariantCulture)}/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await EnsureSuccessAsync(backend, "DeleteRecording", response, cancellationToken);
        return true;
    }

    public Task<DispatcharrRecording> UpdateRecordingTimesAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        CancellationToken cancellationToken = default) =>
        PatchRecordingAsync(
            backend,
            recordingId,
            channelId: null,
            startTime,
            endTime,
            "UpdateRecordingTimes",
            cancellationToken);

    public Task<DispatcharrRecording> UpdateRecordingChannelAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        int channelId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        CancellationToken cancellationToken = default)
    {
        if (channelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelId));
        }

        return PatchRecordingAsync(
            backend,
            recordingId,
            channelId,
            startTime,
            endTime,
            "UpdateRecordingChannel",
            cancellationToken);
    }

    private async Task<DispatcharrRecording> PatchRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        int? channelId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        string operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (recordingId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recordingId));
        }

        if (endTime <= startTime)
        {
            throw new ArgumentException("Recording end time must be after start time.", nameof(endTime));
        }

        // Dispatcharr's RecordingSerializer.validate reads data["start_time"] even on PATCH,
        // and sending custom_properties would re-apply global offsets or drop fields.
        var payload = new JsonObject
        {
            ["start_time"] = startTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["end_time"] = endTime.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        if (channelId.HasValue)
        {
            payload["channel"] = channelId.Value;
        }

        using var content = CreateJsonContent(payload);
        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Patch,
            $"api/channels/recordings/{recordingId.ToString(CultureInfo.InvariantCulture)}/",
            content,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, operation, response, cancellationToken);
        var raw = await ReadRequiredJsonAsync<RawDispatcharrRecording>(
            backend,
            operation,
            response,
            cancellationToken);

        if (!TryMapRecording(raw, out var mapped))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an invalid recording payload for {operation}.",
                response.StatusCode);
        }

        return mapped;
    }

    public async Task StopRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (recordingId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recordingId));
        }

        using var response = await SendAuthenticatedAsync(
            backend,
            HttpMethod.Post,
            $"api/channels/recordings/{recordingId.ToString(CultureInfo.InvariantCulture)}/stop/",
            content: null,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "StopRecording", response, cancellationToken);
    }

    private async Task<string> ObtainUserJwtAsync(
        DispatcharrBackendConfig backend,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["username"] = username,
            ["password"] = password,
        };

        using var content = CreateJsonContent(payload);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            BuildUri(backend, "api/accounts/token/"))
        {
            Content = content,
        };

        using var response = await SendRawAsync(
            backend,
            "ObtainUserJwt",
            request,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken);

        await EnsureSuccessAsync(backend, "ObtainUserJwt", response, cancellationToken);
        var tokenResponse = await ReadRequiredJsonAsync<TokenObtainResponse>(
            backend,
            "ObtainUserJwt",
            response,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(tokenResponse.Access))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an empty JWT access token.",
                response.StatusCode);
        }

        return tokenResponse.Access;
    }

    private Task<HttpResponseMessage> SendAuthenticatedAsync(
        DispatcharrBackendConfig backend,
        HttpMethod method,
        string relativePath,
        HttpContent? content,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken) =>
        SendAuthenticatedUriAsync(
            backend,
            method,
            BuildUri(backend, relativePath),
            content,
            completionOption,
            cancellationToken);

    private async Task<HttpResponseMessage> SendAuthenticatedUriAsync(
        DispatcharrBackendConfig backend,
        HttpMethod method,
        Uri requestUri,
        HttpContent? content,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        var apiKey = await ReadAdminApiKeyAsync(backend, cancellationToken);
        using var request = new HttpRequestMessage(method, requestUri)
        {
            Content = content,
        };
        request.Headers.Add("X-API-Key", apiKey);

        return await SendRawAsync(backend, method.Method, request, completionOption, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        DispatcharrBackendConfig backend,
        string operation,
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _httpClient.SendAsync(request, completionOption, cancellationToken);
            if (response.RequestMessage?.RequestUri is Uri finalUri
                && !IsSameOriginAndPrefix(BuildBaseUri(backend), finalUri))
            {
                response.Dispose();
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' redirected '{operation}' outside the configured backend origin.");
            }

            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(
                "Dispatcharr request failed for backend {BackendId} operation {Operation} on {Path}: {ErrorType}",
                backend.Id,
                operation,
                request.RequestUri?.AbsolutePath,
                ex.GetType().Name);

            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' request '{operation}' could not be completed.",
                innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(
        DispatcharrBackendConfig backend,
        string operation,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        // Do not read or log raw response bodies here so server messages cannot echo credentials.
        _logger.LogWarning(
            "Dispatcharr backend {BackendId} returned HTTP {StatusCode} for {Operation} ({Path})",
            backend.Id,
            (int)response.StatusCode,
            operation,
            response.RequestMessage?.RequestUri?.AbsolutePath);

        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();

        throw new DispatcharrClientException(
            $"Dispatcharr backend '{backend.Id}' returned HTTP {(int)response.StatusCode} ({response.StatusCode}) for {operation}.",
            response.StatusCode);
    }

    private static async Task<T> ReadRequiredJsonAsync<T>(
        DispatcharrBackendConfig backend,
        string operation,
        HttpResponseMessage response,
        CancellationToken cancellationToken,
        bool redactJsonError = false)
    {
        try
        {
            T? value;
            if (redactJsonError)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                value = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            }
            else
            {
                value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            }

            if (value is null)
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned an empty JSON body for {operation}.",
                    response.StatusCode);
            }

            return value;
        }
        catch (JsonException ex)
        {
            throw redactJsonError
                ? new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned malformed JSON for {operation}.",
                    response.StatusCode)
                : new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned malformed JSON for {operation}.",
                    response.StatusCode,
                    ex);
        }
    }

    private async Task<List<T>> ReadAllPagesAsync<T>(
        DispatcharrBackendConfig backend,
        string initialRelativePath,
        string operation,
        CancellationToken cancellationToken,
        bool redactJsonError = false)
    {
        var all = new List<T>();
        await ReadPagesCoreAsync<T>(
            backend,
            initialRelativePath,
            operation,
            pageItems =>
            {
                all.AddRange(pageItems);
                return true;
            },
            cancellationToken,
            redactJsonError);
        return all;
    }

    private async Task ReadPagesCoreAsync<T>(
        DispatcharrBackendConfig backend,
        string initialRelativePath,
        string operation,
        Func<List<T>, bool> onPageItems,
        CancellationToken cancellationToken,
        bool redactJsonError = false)
    {
        var backendBaseUri = BuildBaseUri(backend);
        var currentUri = BuildUri(backendBaseUri, initialRelativePath);
        var visitedUris = new HashSet<string>(StringComparer.Ordinal) { currentUri.AbsoluteUri };

        for (var page = 1; ; page++)
        {
            using var response = await SendAuthenticatedUriAsync(
                backend,
                HttpMethod.Get,
                currentUri,
                content: null,
                HttpCompletionOption.ResponseContentRead,
                cancellationToken);

            await EnsureSuccessAsync(backend, operation, response, cancellationToken);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var (items, nextRaw) = await ReadListPageAsync<T>(stream, cancellationToken, redactJsonError);

            if (!onPageItems(items) || string.IsNullOrWhiteSpace(nextRaw))
            {
                return;
            }

            var nextUri = ResolveSafeNextPageUri(backend, backendBaseUri, currentUri, nextRaw);
            if (!visitedUris.Add(nextUri.AbsoluteUri))
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned a cyclical pagination 'next' URL for {operation}.");
            }

            if (page >= MaxPaginationPages)
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' exceeded the {MaxPaginationPages}-page pagination limit for {operation}.");
            }

            currentUri = nextUri;
        }
    }

    private static async Task<(List<T> Items, string? Next)> ReadListPageAsync<T>(
        Stream stream,
        CancellationToken cancellationToken,
        bool redactJsonError = false)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return (doc.RootElement.Deserialize<List<T>>(JsonOptions) ?? [], null);
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("results", out var results)
                && results.ValueKind == JsonValueKind.Array)
            {
                string? next = null;
                if (doc.RootElement.TryGetProperty("next", out var nextElement))
                {
                    next = nextElement.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => nextElement.GetString(),
                        _ => throw new DispatcharrClientException("Unexpected Dispatcharr pagination 'next' value."),
                    };
                }

                return (results.Deserialize<List<T>>(JsonOptions) ?? [], next);
            }

            throw new DispatcharrClientException("Unexpected Dispatcharr list JSON shape.");
        }
        catch (JsonException ex)
        {
            throw redactJsonError
                ? new DispatcharrClientException("Malformed Dispatcharr JSON list payload.")
                : new DispatcharrClientException("Malformed Dispatcharr JSON list payload.", innerException: ex);
        }
    }

    private static Uri ResolveSafeNextPageUri(
        DispatcharrBackendConfig backend,
        Uri backendBaseUri,
        Uri currentUri,
        string nextRaw)
    {
        if (nextRaw.StartsWith("//", StringComparison.Ordinal)
            || nextRaw.StartsWith("\\\\", StringComparison.Ordinal))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned an invalid pagination 'next' URL.");
        }

        Uri candidate;
        // Root-relative paths ('/...') parse as file:// URIs on Unix with UriKind.Absolute.
        if (!nextRaw.StartsWith('/')
            && Uri.TryCreate(nextRaw, UriKind.Absolute, out var absolute))
        {
            candidate = absolute;
        }
        else if (Uri.TryCreate(nextRaw, UriKind.Relative, out var relative)
                 && Uri.TryCreate(currentUri, relative, out var resolved))
        {
            candidate = resolved;
        }
        else
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned a malformed pagination 'next' URL.");
        }

        if (!IsSameOriginAndPrefix(backendBaseUri, candidate))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned a pagination 'next' URL outside the configured backend origin.");
        }

        return candidate;
    }

    internal static bool IsSameOriginAndPrefix(Uri backendBaseUri, Uri candidate) =>
        candidate.IsAbsoluteUri
        && string.Equals(candidate.Scheme, backendBaseUri.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(candidate.Host, backendBaseUri.Host, StringComparison.OrdinalIgnoreCase)
        && candidate.Port == backendBaseUri.Port
        && string.IsNullOrEmpty(candidate.UserInfo)
        && candidate.AbsolutePath.StartsWith(backendBaseUri.AbsolutePath, StringComparison.Ordinal);

    private static async Task<DispatcharrGridResult> ParseGridStreamAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var programs = new List<DispatcharrGridProgram>();
        var parseErrors = 0;

        var pipeReader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        var phase = GridParsePhase.BeforeRoot;
        var readerState = new JsonReaderState(new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        try
        {
            while (true)
            {
                var readResult = await pipeReader.ReadAsync(cancellationToken);
                var buffer = readResult.Buffer;

                var parseResult = ProcessGridBuffer(
                    buffer,
                    readResult.IsCompleted,
                    ref phase,
                    ref readerState,
                    programs,
                    ref parseErrors,
                    out var consumed,
                    out var examined);

                pipeReader.AdvanceTo(consumed, examined);

                if (parseResult == GridBufferResult.Done)
                {
                    break;
                }

                if (readResult.IsCompleted)
                {
                    if (phase != GridParsePhase.Done)
                    {
                        throw new DispatcharrClientException("Truncated Dispatcharr EPG grid JSON payload.");
                    }

                    break;
                }
            }
        }
        catch (JsonException ex)
        {
            throw new DispatcharrClientException("Malformed Dispatcharr EPG grid JSON payload.", innerException: ex);
        }
        finally
        {
            await pipeReader.CompleteAsync();
        }

        return new DispatcharrGridResult(programs, parseErrors);
    }

    private static GridBufferResult ProcessGridBuffer(
        ReadOnlySequence<byte> buffer,
        bool isFinalBlock,
        ref GridParsePhase phase,
        ref JsonReaderState readerState,
        List<DispatcharrGridProgram> programs,
        ref int parseErrors,
        out SequencePosition consumed,
        out SequencePosition examined)
    {
        var reader = new Utf8JsonReader(buffer, isFinalBlock, readerState);
        consumed = buffer.Start;
        examined = buffer.End;

        while (true)
        {
            var positionBeforeToken = reader.Position;
            var stateBeforeToken = reader.CurrentState;

            if (!reader.Read())
            {
                consumed = positionBeforeToken;
                readerState = stateBeforeToken;
                return GridBufferResult.NeedMoreData;
            }

            switch (phase)
            {
                case GridParsePhase.BeforeRoot:
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        phase = GridParsePhase.InRoot;
                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                    }
                    else if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        phase = GridParsePhase.InDataArray;
                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                    }
                    else
                    {
                        throw new JsonException("Expected EPG grid root object or array.");
                    }
                    break;

                case GridParsePhase.InRoot:
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        phase = GridParsePhase.Done;
                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                        return GridBufferResult.Done;
                    }

                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        throw new JsonException("Expected property name in EPG grid root.");
                    }

                    var isDataProperty = reader.ValueTextEquals("data"u8);
                    if (!reader.Read())
                    {
                        consumed = positionBeforeToken;
                        readerState = stateBeforeToken;
                        return GridBufferResult.NeedMoreData;
                    }

                    if (isDataProperty)
                    {
                        if (reader.TokenType != JsonTokenType.StartArray)
                        {
                            throw new JsonException("Expected 'data' property to be a JSON array.");
                        }

                        phase = GridParsePhase.InDataArray;
                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                    }
                    else
                    {
                        if (!reader.TrySkip())
                        {
                            consumed = positionBeforeToken;
                            readerState = stateBeforeToken;
                            return GridBufferResult.NeedMoreData;
                        }

                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                    }
                    break;

                case GridParsePhase.InDataArray:
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        phase = GridParsePhase.Done;
                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                        return GridBufferResult.Done;
                    }

                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        if (!reader.TrySkip())
                        {
                            consumed = positionBeforeToken;
                            readerState = stateBeforeToken;
                            return GridBufferResult.NeedMoreData;
                        }

                        parseErrors++;
                        consumed = reader.Position;
                        readerState = reader.CurrentState;
                        break;
                    }

                    var startIndex = reader.TokenStartIndex;
                    if (!reader.TrySkip())
                    {
                        consumed = positionBeforeToken;
                        readerState = stateBeforeToken;
                        return GridBufferResult.NeedMoreData;
                    }

                    var elementSlice = buffer.Slice(startIndex, reader.BytesConsumed - startIndex);
                    if (TryParseGridProgram(elementSlice, out var program))
                    {
                        programs.Add(program);
                    }
                    else
                    {
                        parseErrors++;
                    }

                    consumed = reader.Position;
                    readerState = reader.CurrentState;
                    break;

                case GridParsePhase.Done:
                    consumed = reader.Position;
                    readerState = reader.CurrentState;
                    return GridBufferResult.Done;
            }
        }
    }

    private static bool TryParseGridProgram(
        ReadOnlySequence<byte> slice,
        out DispatcharrGridProgram program)
    {
        program = default!;
        try
        {
            var itemReader = new Utf8JsonReader(slice);
            var raw = JsonSerializer.Deserialize<RawGridProgram>(ref itemReader, JsonOptions);
            if (raw is null
                || !TryParseRequiredDateTime(raw.StartTime, out var startTime)
                || !TryParseRequiredDateTime(raw.EndTime, out var endTime)
                || endTime <= startTime)
            {
                return false;
            }

            program = new DispatcharrGridProgram(
                ReadFlexibleId(raw.Id),
                startTime,
                endTime,
                raw.Title,
                raw.SubTitle,
                raw.Description,
                raw.TvgId,
                raw.Season,
                raw.Episode,
                raw.IsNew,
                raw.IsLive,
                raw.IsPremiere,
                raw.IsFinale,
                ParseCategories(raw.Categories, raw.Category));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static async Task<string> ReadAdminApiKeyAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(backend.AdminApiKeyFile))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' does not configure an admin API key file.");
        }

        try
        {
            var raw = await File.ReadAllTextAsync(backend.AdminApiKeyFile, cancellationToken);
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' admin API key file is empty.");
            }

            return trimmed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' admin API key file could not be read.",
                innerException: ex);
        }
    }

    internal static Uri BuildBaseUri(DispatcharrBackendConfig backend) =>
        new(backend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);

    internal static Uri BuildUri(DispatcharrBackendConfig backend, string relativePath) =>
        BuildUri(BuildBaseUri(backend), relativePath);

    internal static Uri BuildUri(Uri backendBaseUri, string relativePath) =>
        new(backendBaseUri, relativePath.TrimStart('/'));

    private static StringContent CreateJsonContent(JsonNode node) =>
        new(node.ToJsonString(), Encoding.UTF8, "application/json");

    private static string ReadFlexibleId(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            _ => string.Empty,
        };

    private static bool TryParseRequiredDateTime(string? value, out DateTimeOffset parsed)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            parsed = default;
            return false;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out parsed);
    }

    private static IReadOnlyList<string> ParseCategories(JsonElement categoriesElement, JsonElement categoryElement)
    {
        List<string>? collected = null;
        HashSet<string>? seen = null;

        CollectCategoriesFromElement(categoriesElement, ref collected, ref seen);
        CollectCategoriesFromElement(categoryElement, ref collected, ref seen);

        return collected is null ? [] : collected;
    }

    private static void CollectCategoriesFromElement(
        JsonElement element,
        ref List<string>? collected,
        ref HashSet<string>? seen)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            AddCategory(element.GetString(), ref collected, ref seen);
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    AddCategory(item.GetString(), ref collected, ref seen);
                }
            }
        }
    }

    private static void AddCategory(
        string? raw,
        ref List<string>? collected,
        ref HashSet<string>? seen)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        var trimmed = raw.Trim();
        collected ??= [];
        seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (seen.Add(trimmed))
        {
            collected.Add(trimmed);
        }
    }

    private static DateTimeOffset? ParseOptionalDateTime(string? value) =>
        TryParseRequiredDateTime(value, out var parsed) ? parsed : null;

    private enum GridParsePhase
    {
        BeforeRoot,
        InRoot,
        InDataArray,
        Done,
    }

    private enum GridBufferResult
    {
        NeedMoreData,
        Done,
    }

    private sealed class ApiKeyGenerateResponse
    {
        [JsonPropertyName("key")]
        public string? Key { get; set; }

        [JsonPropertyName("user")]
        public DispatcharrUser? User { get; set; }
    }

    private sealed class TokenObtainResponse
    {
        [JsonPropertyName("access")]
        public string? Access { get; set; }
    }

    private sealed class RawDispatcharrChannel
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("channel_number")]
        public double? ChannelNumber { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("tvg_id")]
        public string? TvgId { get; set; }

        [JsonPropertyName("epg_data_id")]
        public int? EpgDataId { get; set; }

        [JsonPropertyName("channel_group_id")]
        public int? ChannelGroupId { get; set; }

        [JsonPropertyName("logo_id")]
        public int? LogoId { get; set; }

        [JsonPropertyName("hidden_from_output")]
        public bool HiddenFromOutput { get; set; }

        [JsonPropertyName("is_adult")]
        public bool IsAdult { get; set; }

        [JsonPropertyName("catchup_days")]
        public int CatchupDays { get; set; }

        [JsonPropertyName("auto_created")]
        public bool AutoCreated { get; set; }

        [JsonPropertyName("effective_name")]
        public string? EffectiveName { get; set; }

        [JsonPropertyName("effective_channel_number")]
        public double? EffectiveChannelNumber { get; set; }

        [JsonPropertyName("effective_channel_group_id")]
        public int? EffectiveChannelGroupId { get; set; }

        [JsonPropertyName("effective_logo_id")]
        public int? EffectiveLogoId { get; set; }

        [JsonPropertyName("effective_tvg_id")]
        public string? EffectiveTvgId { get; set; }

        [JsonPropertyName("effective_epg_data_id")]
        public int? EffectiveEpgDataId { get; set; }
    }

    private sealed class RawGridProgram
    {
        [JsonPropertyName("id")]
        public JsonElement Id { get; set; }

        [JsonPropertyName("start_time")]
        public string? StartTime { get; set; }

        [JsonPropertyName("end_time")]
        public string? EndTime { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("sub_title")]
        public string? SubTitle { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("tvg_id")]
        public string? TvgId { get; set; }

        [JsonPropertyName("season")]
        public int? Season { get; set; }

        [JsonPropertyName("episode")]
        public int? Episode { get; set; }

        [JsonPropertyName("is_new")]
        public bool IsNew { get; set; }

        [JsonPropertyName("is_live")]
        public bool IsLive { get; set; }

        [JsonPropertyName("is_premiere")]
        public bool IsPremiere { get; set; }

        [JsonPropertyName("is_finale")]
        public bool IsFinale { get; set; }

        [JsonPropertyName("category")]
        public JsonElement Category { get; set; }

        [JsonPropertyName("categories")]
        public JsonElement Categories { get; set; }
    }

    private sealed class RawCurrentProgram
    {
        [JsonPropertyName("id")]
        public JsonElement Id { get; set; }

        [JsonPropertyName("start_time")]
        public string? StartTime { get; set; }

        [JsonPropertyName("end_time")]
        public string? EndTime { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("sub_title")]
        public string? SubTitle { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("tvg_id")]
        public string? TvgId { get; set; }

        [JsonPropertyName("season")]
        public int? Season { get; set; }

        [JsonPropertyName("episode")]
        public int? Episode { get; set; }

        [JsonPropertyName("is_new")]
        public bool IsNew { get; set; }

        [JsonPropertyName("is_live")]
        public bool IsLive { get; set; }

        [JsonPropertyName("is_premiere")]
        public bool IsPremiere { get; set; }

        [JsonPropertyName("is_finale")]
        public bool IsFinale { get; set; }

        [JsonPropertyName("channel_uuid")]
        public string? ChannelUuid { get; set; }

        [JsonPropertyName("epg_data_id")]
        public int? EpgDataId { get; set; }

        [JsonPropertyName("parsing")]
        public bool Parsing { get; set; }
    }

    private static bool TryMapRecording(RawDispatcharrRecording raw, out DispatcharrRecording mapped)
    {
        mapped = default!;
        if (raw.Id <= 0 || raw.Channel <= 0)
        {
            return false;
        }

        var start = ParseOptionalDateTime(raw.StartTime);
        var end = ParseOptionalDateTime(raw.EndTime);
        if (!start.HasValue || !end.HasValue)
        {
            return false;
        }

        string? status = null;
        string? title = null;
        string? subTitle = null;
        string? description = null;
        DateTimeOffset? stoppedAt = null;
        var hasFile = false;
        var isHls = false;

        if (raw.CustomProperties is { ValueKind: JsonValueKind.Object } cp)
        {
            status = TryGetJsonString(cp, "status");
            stoppedAt = ParseOptionalDateTime(TryGetJsonString(cp, "stopped_at"));
            var filePath = TryGetJsonString(cp, "file_path");
            var fileUrl = TryGetJsonString(cp, "file_url");
            var outputFileUrl = TryGetJsonString(cp, "output_file_url");
            var hlsDir = TryGetJsonString(cp, "_hls_dir");

            hasFile = !string.IsNullOrWhiteSpace(filePath)
                || (!string.IsNullOrWhiteSpace(fileUrl) && !fileUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                || !string.IsNullOrWhiteSpace(outputFileUrl);

            isHls = !string.IsNullOrWhiteSpace(hlsDir)
                || (!string.IsNullOrWhiteSpace(fileUrl) && fileUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                || string.Equals(status, "recording", StringComparison.OrdinalIgnoreCase);

            if (cp.TryGetProperty("program", out var program) && program.ValueKind == JsonValueKind.Object)
            {
                title = TryGetJsonString(program, "title");
                subTitle = TryGetJsonString(program, "sub_title");
                description = TryGetJsonString(program, "description");
            }

            title ??= TryGetJsonString(cp, "title");
            description ??= TryGetJsonString(cp, "description");
        }

        mapped = new DispatcharrRecording(
            raw.Id,
            raw.Channel,
            start.Value.ToUniversalTime(),
            end.Value.ToUniversalTime(),
            raw.TaskId,
            status,
            title,
            subTitle,
            description,
            hasFile,
            isHls,
            stoppedAt);
        return true;
    }

    private static string? TryGetJsonString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = prop.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static DispatcharrChannelStreams MapRequiredChannelStreams(
        DispatcharrBackendConfig backend,
        string operation,
        RawDispatcharrChannelStreams? raw,
        int? expectedChannelId,
        HttpStatusCode? statusCode = null)
    {
        if (raw is null || raw.Id is not > 0 || raw.Streams is null)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned unreadable channel stream data for {operation}.",
                statusCode);
        }

        var channelId = raw.Id.Value;
        if (expectedChannelId.HasValue && channelId != expectedChannelId.Value)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned mismatched channel id for {operation}.",
                statusCode);
        }

        var streams = new List<DispatcharrChannelStream>(raw.Streams.Count);
        foreach (var rawStream in raw.Streams)
        {
            if (rawStream is null || rawStream.Id is not > 0)
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned unreadable channel stream data for {operation}.",
                    statusCode);
            }

            streams.Add(new DispatcharrChannelStream(rawStream.Id.Value, rawStream.M3uAccount));
        }

        var effectiveNumber = raw.EffectiveChannelNumber ?? raw.ChannelNumber;
        if (effectiveNumber is 0.0)
        {
            effectiveNumber = 0.0;
        }

        return new DispatcharrChannelStreams(channelId, effectiveNumber, streams);
    }

    private static DispatcharrHiddenChannel MapRequiredHiddenChannel(
        DispatcharrBackendConfig backend,
        string operation,
        RawDispatcharrHiddenChannel? raw,
        HttpStatusCode? statusCode = null)
    {
        if (raw is null
            || raw.Id is not > 0
            || string.IsNullOrWhiteSpace(raw.Name)
            || raw.ChannelGroupId is <= 0
            || !raw.HiddenFromOutput.HasValue
            || raw.Streams is null)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned unreadable hidden channel data for {operation}.",
                statusCode);
        }

        var streamIds = MapRequiredPositiveIds(backend, operation, raw.Streams, "channel stream", statusCode);
        return new DispatcharrHiddenChannel(
            raw.Id.Value,
            raw.Name,
            raw.ChannelGroupId,
            raw.HiddenFromOutput.Value,
            streamIds);
    }

    private static DispatcharrChannelDetails MapRequiredChannelDetails(
        DispatcharrBackendConfig backend,
        string operation,
        RawDispatcharrChannelDetails? raw,
        int expectedChannelId,
        HttpStatusCode? statusCode = null)
    {
        if (raw is null || raw.Id is not > 0 || raw.Streams is null)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned unreadable channel details for {operation}.",
                statusCode);
        }

        if (raw.Id.Value != expectedChannelId)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned mismatched channel id for {operation}.",
                statusCode);
        }

        var effectiveName = !string.IsNullOrWhiteSpace(raw.EffectiveName) ? raw.EffectiveName : raw.Name;
        if (string.IsNullOrWhiteSpace(effectiveName))
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned unreadable channel details for {operation}.",
                statusCode);
        }

        var streamIds = MapRequiredPositiveIds(backend, operation, raw.Streams, "channel stream", statusCode);
        var effectiveLogoId = raw.EffectiveLogoId ?? raw.LogoId;
        var effectiveStreamProfileId = raw.EffectiveStreamProfileId ?? raw.StreamProfileId;

        return new DispatcharrChannelDetails(
            raw.Id.Value,
            effectiveName,
            effectiveLogoId,
            effectiveStreamProfileId,
            streamIds,
            raw.HiddenFromOutput);
    }

    private static DispatcharrChannelProfile MapRequiredChannelProfile(
        DispatcharrBackendConfig backend,
        string operation,
        RawDispatcharrChannelProfile? raw,
        HttpStatusCode? statusCode = null)
    {
        if (raw is null
            || raw.Id is not > 0
            || string.IsNullOrWhiteSpace(raw.Name)
            || raw.Channels is null)
        {
            throw new DispatcharrClientException(
                $"Dispatcharr backend '{backend.Id}' returned unreadable channel profile data for {operation}.",
                statusCode);
        }

        var channelIds = MapRequiredPositiveIds(backend, operation, raw.Channels, "channel profile", statusCode);
        return new DispatcharrChannelProfile(raw.Id.Value, raw.Name, channelIds);
    }

    private static List<int> MapRequiredPositiveIds(
        DispatcharrBackendConfig backend,
        string operation,
        List<int?> rawIds,
        string kind,
        HttpStatusCode? statusCode)
    {
        var ids = new List<int>(rawIds.Count);
        for (var i = 0; i < rawIds.Count; i++)
        {
            var id = rawIds[i];
            if (id is not > 0)
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backend.Id}' returned unreadable {kind} data for {operation}.",
                    statusCode);
            }

            ids.Add(id.Value);
        }

        return ids;
    }

    private static async Task<IReadOnlyList<int>?> TryReadInvalidChannelsAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("invalid_channels", out var invalidProp)
                || invalidProp.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var invalidIds = new List<int>(invalidProp.GetArrayLength());
            foreach (var element in invalidProp.EnumerateArray())
            {
                int id;
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out id))
                {
                    // Parsed integer id.
                }
                else if (element.ValueKind == JsonValueKind.String
                         && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                {
                    // Parsed numeric string id.
                }
                else
                {
                    return null;
                }

                if (id <= 0)
                {
                    return null;
                }

                invalidIds.Add(id);
            }

            return invalidIds.Count > 0 ? invalidIds : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class RawDispatcharrHiddenChannel
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("channel_group_id")]
        public int? ChannelGroupId { get; set; }

        [JsonPropertyName("hidden_from_output")]
        public bool? HiddenFromOutput { get; set; }

        [JsonPropertyName("streams")]
        public List<int?>? Streams { get; set; }
    }

    private sealed class RawDispatcharrChannelDetails
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("effective_name")]
        public string? EffectiveName { get; set; }

        [JsonPropertyName("logo_id")]
        public int? LogoId { get; set; }

        [JsonPropertyName("effective_logo_id")]
        public int? EffectiveLogoId { get; set; }

        [JsonPropertyName("stream_profile_id")]
        public int? StreamProfileId { get; set; }

        [JsonPropertyName("effective_stream_profile_id")]
        public int? EffectiveStreamProfileId { get; set; }

        [JsonPropertyName("hidden_from_output")]
        public bool? HiddenFromOutput { get; set; }

        [JsonPropertyName("streams")]
        public List<int?>? Streams { get; set; }
    }

    private sealed class RawDispatcharrChannelProfile
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("channels")]
        public List<int?>? Channels { get; set; }
    }

    private sealed class RawDispatcharrChannelStreams
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("channel_number")]
        public double? ChannelNumber { get; set; }

        [JsonPropertyName("effective_channel_number")]
        public double? EffectiveChannelNumber { get; set; }

        [JsonPropertyName("streams")]
        public List<RawDispatcharrChannelStream?>? Streams { get; set; }
    }

    private sealed class RawDispatcharrChannelStream
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("m3u_account")]
        public int? M3uAccount { get; set; }
    }

    private sealed class RawDispatcharrRecording
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("channel")]
        public int Channel { get; set; }

        [JsonPropertyName("start_time")]
        public string? StartTime { get; set; }

        [JsonPropertyName("end_time")]
        public string? EndTime { get; set; }

        [JsonPropertyName("task_id")]
        public string? TaskId { get; set; }

        [JsonPropertyName("custom_properties")]
        public JsonElement? CustomProperties { get; set; }
    }
}
