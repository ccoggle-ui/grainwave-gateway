// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Provisioning;

public interface IDispatcharrClient
{
    Task<DispatcharrUser?> GetUserByUsernameAsync(
        DispatcharrBackendConfig backend,
        string username,
        CancellationToken cancellationToken = default);

    Task<DispatcharrUser?> GetUserByIdAsync(
        DispatcharrBackendConfig backend,
        int userId,
        CancellationToken cancellationToken = default);

    Task<DispatcharrUser> CreateUserAsync(
        DispatcharrBackendConfig backend,
        DispatcharrCreateUserRequest request,
        CancellationToken cancellationToken = default);

    Task<DispatcharrUser> UpdateUserAsync(
        DispatcharrBackendConfig backend,
        int userId,
        DispatcharrUpdateUserRequest request,
        CancellationToken cancellationToken = default);

    Task<string> GenerateApiKeyAsync(
        DispatcharrBackendConfig backend,
        int userId,
        string? fallbackUsername = null,
        string? fallbackPassword = null,
        CancellationToken cancellationToken = default);

    Task RevokeApiKeyAsync(
        DispatcharrBackendConfig backend,
        int userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default);

    Task<DispatcharrGridResult> GetGridAsync(
        DispatcharrBackendConfig backend,
        DateTimeOffset start,
        DateTimeOffset end,
        int profileId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(
        DispatcharrBackendConfig backend,
        IReadOnlyList<string>? channelUuids = null,
        IReadOnlyList<int>? epgDataIds = null,
        CancellationToken cancellationToken = default);

    Task<DispatcharrLogoResult?> GetLogoAsync(
        DispatcharrBackendConfig backend,
        int logoId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DispatcharrRecording>> ListRecordingsAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    /// <summary>
    /// The channels that any recording belongs to, whatever its status. Unlike
    /// <see cref="ListRecordingsAsync"/> it fails when a recording has no readable channel.
    /// </summary>
    async Task<IReadOnlySet<int>> ListRecordedChannelIdsAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default) =>
        (await ListRecordingsAsync(backend, cancellationToken)).Select(static recording => recording.ChannelId).ToHashSet();

    Task<DispatcharrRecording?> GetRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    Task<DispatcharrRecording> CreateRecordingAsync(
        DispatcharrBackendConfig backend,
        DispatcharrCreateRecordingRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    Task<bool> DeleteRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    Task<DispatcharrRecording> UpdateRecordingTimesAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    Task<DispatcharrRecording> UpdateRecordingChannelAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        int channelId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    Task StopRecordingAsync(
        DispatcharrBackendConfig backend,
        int recordingId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("DVR recordings are not implemented by this client.");

    Task<IReadOnlyList<DispatcharrChannelStreams>> GetChannelsWithStreamsAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel stream reads are not implemented by this client.");

    Task<DispatcharrChannelStreams?> GetChannelWithStreamsAsync(
        DispatcharrBackendConfig backend,
        int channelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel stream reads are not implemented by this client.");

    Task<IReadOnlyList<DispatcharrHiddenChannel>> ListHiddenChannelsAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Hidden channel reads are not implemented by this client.");

    Task<DispatcharrChannelDetails?> GetChannelDetailsAsync(
        DispatcharrBackendConfig backend,
        int channelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel detail reads are not implemented by this client.");

    Task<DispatcharrHiddenChannel> CreateHiddenChannelAsync(
        DispatcharrBackendConfig backend,
        DispatcharrCreateHiddenChannelRequest request,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Hidden channel creation is not implemented by this client.");

    Task<bool> DeleteChannelAsync(
        DispatcharrBackendConfig backend,
        int channelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel deletion is not implemented by this client.");

    Task<DispatcharrCategory> CreateChannelGroupAsync(
        DispatcharrBackendConfig backend,
        string name,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel group creation is not implemented by this client.");

    Task<IReadOnlyList<DispatcharrChannelProfile>> ListChannelProfilesAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel profile reads are not implemented by this client.");

    Task<DispatcharrChannelProfile> CreateEmptyChannelProfileAsync(
        DispatcharrBackendConfig backend,
        string name,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel profile creation is not implemented by this client.");

    Task<bool> DeleteChannelProfileAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel profile deletion is not implemented by this client.");

    Task<DispatcharrProfileMembershipUpdateResult> UpdateChannelProfileMembershipAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        IReadOnlyList<int> enableIds,
        IReadOnlyList<int> disableIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Channel profile membership updates are not implemented by this client.");
}
