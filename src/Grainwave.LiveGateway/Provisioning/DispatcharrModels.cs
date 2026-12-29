// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Text.Json.Serialization;

namespace Grainwave.LiveGateway.Provisioning;

public sealed record DispatcharrUser(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("api_key")] string? ApiKey,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("user_level")] int UserLevel,
    [property: JsonPropertyName("channel_profiles")] IReadOnlyList<int>? ChannelProfiles,
    [property: JsonPropertyName("custom_properties")] DispatcharrUserCustomProperties? CustomProperties,
    [property: JsonPropertyName("stream_limit")] int StreamLimit,
    [property: JsonPropertyName("is_staff")] bool IsStaff,
    [property: JsonPropertyName("is_superuser")] bool IsSuperuser);

public sealed record DispatcharrUserCustomProperties(
    [property: JsonPropertyName("xc_password")] string? XcPassword,
    [property: JsonPropertyName("dvr_access")] string? DvrAccess);

public sealed record DispatcharrCreateUserRequest(
    string Username,
    string Password,
    int UserLevel,
    IReadOnlyList<int> ChannelProfiles,
    int StreamLimit,
    string XcPassword,
    string DvrAccess = "none");

public sealed record DispatcharrUpdateUserRequest(
    int? UserLevel = null,
    IReadOnlyList<int>? ChannelProfiles = null,
    int? StreamLimit = null,
    IReadOnlyDictionary<string, object?>? CustomProperties = null);

public sealed record DispatcharrChannel(
    int Id,
    string Uuid,
    double? ChannelNumber,
    string Name,
    string? TvgId,
    int? EpgDataId,
    int? ChannelGroupId,
    int? LogoId,
    bool HiddenFromOutput,
    bool IsAdult,
    int CatchupDays,
    bool AutoCreated,
    string EffectiveName,
    double? EffectiveChannelNumber,
    int? EffectiveChannelGroupId,
    int? EffectiveLogoId,
    string? EffectiveTvgId,
    int? EffectiveEpgDataId);

public sealed record DispatcharrChannelStream(
    int Id,
    int? M3uAccountId);

public sealed record DispatcharrChannelStreams(
    int Id,
    double? EffectiveChannelNumber,
    IReadOnlyList<DispatcharrChannelStream> Streams);

public sealed record DispatcharrHiddenChannel(
    int Id,
    string Name,
    int? ChannelGroupId,
    bool HiddenFromOutput,
    IReadOnlyList<int> StreamIds);

/// <param name="HiddenFromOutput">Null when Dispatcharr did not say.</param>
public sealed record DispatcharrChannelDetails(
    int Id,
    string EffectiveName,
    int? EffectiveLogoId,
    int? EffectiveStreamProfileId,
    IReadOnlyList<int> StreamIds,
    bool? HiddenFromOutput);

public sealed record DispatcharrCreateHiddenChannelRequest(
    string Name,
    int? LogoId,
    int? StreamProfileId,
    int ChannelGroupId,
    IReadOnlyList<int> StreamIds);

public sealed record DispatcharrChannelProfile(
    int Id,
    string Name,
    IReadOnlyList<int> ChannelIds);

public sealed record DispatcharrProfileMembershipUpdateResult(
    bool Applied,
    IReadOnlyList<int> InvalidChannels)
{
    public static DispatcharrProfileMembershipUpdateResult Success { get; } =
        new(Applied: true, InvalidChannels: []);

    public static DispatcharrProfileMembershipUpdateResult WithInvalidChannels(IReadOnlyList<int> invalidChannels) =>
        new(Applied: false, InvalidChannels: invalidChannels);
}

public sealed record DispatcharrCategory(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("channel_count")] int ChannelCount);

public sealed record DispatcharrGridProgram(
    string Id,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    string? Title,
    string? SubTitle,
    string? Description,
    string? TvgId,
    int? Season,
    int? Episode,
    bool IsNew,
    bool IsLive,
    bool IsPremiere,
    bool IsFinale,
    IReadOnlyList<string>? Categories = null);

public sealed record DispatcharrGridResult(
    IReadOnlyList<DispatcharrGridProgram> Programs,
    int ParseErrors);

public sealed record DispatcharrCurrentProgram(
    string Id,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime,
    string? Title,
    string? SubTitle,
    string? Description,
    string? TvgId,
    int? Season,
    int? Episode,
    bool IsNew,
    bool IsLive,
    bool IsPremiere,
    bool IsFinale,
    string? ChannelUuid,
    int? EpgDataId,
    bool Parsing);

public sealed record DispatcharrLogoResult(
    byte[] Content,
    string ContentType);

public sealed record DispatcharrRecording(
    int Id,
    int ChannelId,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    string? TaskId,
    string? Status,
    string? Title,
    string? SubTitle,
    string? Description,
    bool HasFile,
    bool IsHls,
    DateTimeOffset? StoppedAt = null);

public sealed record DispatcharrCreateRecordingRequest(
    int ChannelId,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    string? Title = null,
    string? SubTitle = null,
    string? Description = null);

public sealed class DispatcharrClientException(
    string message,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}
