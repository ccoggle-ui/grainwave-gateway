// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Streams;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Backends;

/// <summary>
/// Read-only registry of Dispatcharr backends loaded from <c>GRAINWAVE_BACKENDS_FILE</c>.
/// Backends are environment/file-configured only and are never stored in or edited via SQLite.
/// </summary>
public interface IBackendRegistry
{
    IReadOnlyList<DispatcharrBackendConfig> GetAll();

    DispatcharrBackendConfig? Find(string backendId);
}

public sealed class FileBackendRegistry : IBackendRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly IReadOnlyList<DispatcharrBackendConfig> _backends;
    private readonly Dictionary<string, DispatcharrBackendConfig> _byId;

    [ActivatorUtilitiesConstructor]
    public FileBackendRegistry(IOptions<GatewayOptions> options)
        : this(LoadFromFile(options.Value.BackendsFile))
    {
    }

    internal FileBackendRegistry(IEnumerable<DispatcharrBackendConfig> backends)
    {
        var list = backends.ToList();
        var map = new Dictionary<string, DispatcharrBackendConfig>(StringComparer.Ordinal);
        foreach (var backend in list)
        {
            Validate(backend);
            if (!map.TryAdd(backend.Id, backend))
            {
                throw new InvalidOperationException($"Duplicate backend id '{backend.Id}' in backends configuration.");
            }
        }

        _backends = list;
        _byId = map;
    }

    public IReadOnlyList<DispatcharrBackendConfig> GetAll() => _backends;

    public DispatcharrBackendConfig? Find(string backendId) =>
        !string.IsNullOrWhiteSpace(backendId) && _byId.TryGetValue(backendId, out var backend)
            ? backend
            : null;

    private static List<DispatcharrBackendConfig> LoadFromFile(string? backendsFile)
    {
        if (string.IsNullOrWhiteSpace(backendsFile))
        {
            return [];
        }

        var fullPath = Path.GetFullPath(backendsFile);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                $"GRAINWAVE_BACKENDS_FILE '{fullPath}' does not exist.",
                fullPath);
        }

        var json = File.ReadAllText(fullPath);
        var entries = JsonSerializer.Deserialize<List<RawBackendEntry>>(json, JsonOptions)
            ?? throw new InvalidOperationException("GRAINWAVE_BACKENDS_FILE must contain a JSON array.");

        var result = new List<DispatcharrBackendConfig>(entries.Count);
        foreach (var entry in entries)
        {
            result.Add(new DispatcharrBackendConfig(
                entry.Id?.Trim() ?? string.Empty,
                entry.Name?.Trim() ?? string.Empty,
                entry.BaseUrl?.Trim() ?? string.Empty,
                entry.AdminApiKeyFile?.Trim() ?? string.Empty,
                entry.ChannelProfileId,
                entry.OutputProfiles is { Count: > 0 }
                    ? new Dictionary<string, int>(entry.OutputProfiles, StringComparer.Ordinal)
                    : null,
                entry.LivePause,
                entry.Providers is { Count: > 0 }
                    ? entry.Providers.Select(static provider => provider is null
                        ? new DispatcharrProviderConfig(string.Empty, string.Empty, [])
                        : new DispatcharrProviderConfig(
                            provider.Id?.Trim() ?? string.Empty,
                            provider.Name?.Trim() ?? string.Empty,
                            provider.M3uAccountIds?.ToArray() ?? [])).ToArray()
                    : null));
        }

        return result;
    }

    private static void Validate(DispatcharrBackendConfig backend)
    {
        if (string.IsNullOrWhiteSpace(backend.Id))
        {
            throw new InvalidOperationException("Each backend entry must define a non-empty 'id'.");
        }

        if (string.IsNullOrWhiteSpace(backend.Name))
        {
            throw new InvalidOperationException($"Backend '{backend.Id}' must define a non-empty 'name'.");
        }

        if (!Uri.TryCreate(backend.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.Host.Length == 0)
        {
            throw new InvalidOperationException($"Backend '{backend.Id}' must define an absolute http(s) 'baseUrl'.");
        }

        if (string.IsNullOrWhiteSpace(backend.AdminApiKeyFile))
        {
            throw new InvalidOperationException($"Backend '{backend.Id}' must define a non-empty 'adminApiKeyFile'.");
        }

        if (backend.ChannelProfileId < 1)
        {
            throw new InvalidOperationException($"Backend '{backend.Id}' must define 'channelProfileId' >= 1.");
        }

        if (backend.OutputProfiles is { } profiles)
        {
            foreach (var (variant, profileId) in profiles)
            {
                if (!StreamVariants.Names.Contains(variant, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' maps unknown stream variant '{variant}' in 'outputProfiles'.");
                }

                if (profileId < 1)
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' must map variant '{variant}' to an output profile id >= 1.");
                }
            }
        }

        if (backend.Providers is { Count: > 0 } providers)
        {
            var seenProviderIds = new HashSet<string>(StringComparer.Ordinal);
            var seenAccountIds = new Dictionary<int, string>();

            foreach (var provider in providers)
            {
                if (provider is null)
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' contains a null entry in 'providers'.");
                }

                if (string.IsNullOrWhiteSpace(provider.Id))
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' has a provider entry with an empty 'id'.");
                }

                if (!seenProviderIds.Add(provider.Id))
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' contains duplicate provider id '{provider.Id}'.");
                }

                if (string.IsNullOrWhiteSpace(provider.Name))
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' provider '{provider.Id}' must define a non-empty 'name'.");
                }

                if (provider.M3uAccountIds is null || provider.M3uAccountIds.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"Backend '{backend.Id}' provider '{provider.Id}' must define at least one 'm3uAccountIds' entry.");
                }

                foreach (var accountId in provider.M3uAccountIds)
                {
                    if (accountId < 1)
                    {
                        throw new InvalidOperationException(
                            $"Backend '{backend.Id}' provider '{provider.Id}' must only define 'm3uAccountIds' >= 1.");
                    }

                    if (!seenAccountIds.TryAdd(accountId, provider.Id))
                    {
                        var existingProviderId = seenAccountIds[accountId];
                        throw new InvalidOperationException(
                            string.Equals(existingProviderId, provider.Id, StringComparison.Ordinal)
                                ? $"Backend '{backend.Id}' provider '{provider.Id}' repeats m3uAccountId {accountId}."
                                : $"Backend '{backend.Id}' maps m3uAccountId {accountId} to both provider '{existingProviderId}' and '{provider.Id}'.");
                    }
                }
            }
        }
    }

    private sealed class RawBackendEntry
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public string? BaseUrl { get; set; }

        public string? AdminApiKeyFile { get; set; }

        public int ChannelProfileId { get; set; }

        public Dictionary<string, int>? OutputProfiles { get; set; }

        public bool LivePause { get; set; }

        public List<RawProviderEntry?>? Providers { get; set; }
    }

    private sealed class RawProviderEntry
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public List<int>? M3uAccountIds { get; set; }
    }
}
