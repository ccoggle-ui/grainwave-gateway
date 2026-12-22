// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Grainwave.LiveGateway.Sports;

/// <summary>A Dispatcharr channel as the captured fixture records it.</summary>
/// <param name="Id">The Dispatcharr channel id.</param>
/// <param name="Uuid">The Dispatcharr channel uuid.</param>
/// <param name="Number">The channel number.</param>
/// <param name="Name">The channel name.</param>
/// <param name="TvgId">The EPG id the guide keys the channel by.</param>
/// <param name="GroupId">The channel group id.</param>
/// <param name="LogoId">The logo id, when the channel has one.</param>
internal sealed record FixtureChannel(
    int Id,
    string? Uuid,
    double? Number,
    string Name,
    string? TvgId,
    int GroupId,
    int? LogoId);

/// <summary>A guide programme as the captured fixture records it.</summary>
/// <param name="TvgId">The EPG id the programme belongs to.</param>
/// <param name="Title">The programme title.</param>
/// <param name="SubTitle">The episode or matchup sub-title.</param>
/// <param name="Description">The description.</param>
/// <param name="StartUtc">When it starts.</param>
/// <param name="EndUtc">When it ends.</param>
/// <param name="IsLive">Whether the guide marks it live.</param>
internal sealed record FixtureProgramme(
    string? TvgId,
    string Title,
    string? SubTitle,
    string? Description,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    bool IsLive);

/// <summary>
/// Reads the task 27 capture files (<c>capture-livetv.ps1</c> output) for
/// <see cref="SportsFixtureMode"/>.
/// </summary>
internal static class SportsFixtureFiles
{
    /// <summary>The captured Dispatcharr channel page.</summary>
    public const string ChannelsFileName = "dispatcharr-channels.json";

    /// <summary>The captured Dispatcharr EPG grid, plain.</summary>
    public const string GridFileName = "dispatcharr-grid.json";

    /// <summary>The captured Dispatcharr EPG grid, gzip-compressed.</summary>
    public const string GridGzipFileName = "dispatcharr-grid.json.gz";

    /// <summary>The captured Teamarr managed channels.</summary>
    public const string TeamarrFileName = "teamarr-managed-channels.json";

    /// <summary>The prefix of a captured ESPN scoreboard file, followed by the league id and date.</summary>
    public const string EspnFilePrefix = "espn-";

    /// <summary>The prefix of a captured ESPN teams file, followed by the league id.</summary>
    public const string EspnTeamsFilePrefix = "espn-teams-";

    /// <summary>The optional subdirectory containing captured ESPN team files.</summary>
    public const string TeamsDirectoryName = "teams";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>
    /// Reads the captured channels, skipping rows without an id or a name.
    /// </summary>
    /// <param name="directory">The fixture directory.</param>
    /// <returns>The channels in capture order.</returns>
    public static IReadOnlyList<FixtureChannel> ReadChannels(string directory)
    {
        using var document = ReadJson(directory, ChannelsFileName);
        if (document is null
            || !document.RootElement.TryGetProperty("channels", out var channels)
            || channels.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<FixtureChannel>();
        }

        var result = new List<FixtureChannel>(channels.GetArrayLength());
        foreach (var row in channels.EnumerateArray())
        {
            var id = ReadInt(row, "id");
            var name = ReadString(row, "name");
            if (id is null || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            result.Add(new FixtureChannel(
                id.Value,
                ReadString(row, "uuid"),
                ReadDouble(row, "channel_number"),
                name.Trim(),
                ReadString(row, "effective_tvg_id") ?? ReadString(row, "tvg_id"),
                ReadInt(row, "effective_channel_group_id") ?? ReadInt(row, "channel_group_id") ?? 0,
                ReadInt(row, "effective_logo_id") ?? ReadInt(row, "logo_id")));
        }

        return result;
    }

    /// <summary>
    /// Reads the captured guide programmes, skipping rows without a usable window.
    /// </summary>
    /// <param name="directory">The fixture directory.</param>
    /// <returns>The programmes in capture order.</returns>
    public static IReadOnlyList<FixtureProgramme> ReadProgrammes(string directory)
    {
        using var document = ReadGridJson(directory);
        if (document is null
            || !document.RootElement.TryGetProperty("programmes", out var programmes)
            || programmes.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<FixtureProgramme>();
        }

        var result = new List<FixtureProgramme>(programmes.GetArrayLength());
        foreach (var row in programmes.EnumerateArray())
        {
            var title = ReadString(row, "title");
            var start = ReadTimestamp(row, "start_time");
            var end = ReadTimestamp(row, "end_time");
            if (string.IsNullOrWhiteSpace(title) || start is null || end is null || end <= start)
            {
                continue;
            }

            result.Add(new FixtureProgramme(
                ReadString(row, "tvg_id"),
                title.Trim(),
                ReadString(row, "sub_title"),
                ReadString(row, "description"),
                start.Value,
                end.Value,
                row.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True));
        }

        return result;
    }

    /// <summary>
    /// Reads the captured ESPN teams payload for a league, checking
    /// <c>espn-teams-&lt;league&gt;.json</c>, <c>teams/&lt;league&gt;.json</c>, and
    /// <c>&lt;league&gt;.json</c> under <paramref name="directory"/>.
    /// </summary>
    public static byte[]? TryReadTeamsBytes(string directory, string leagueId)
    {
        var prefixed = TryReadBytes(directory, string.Concat(EspnTeamsFilePrefix, leagueId, ".json"));
        if (prefixed is not null)
        {
            return prefixed;
        }

        var nested = Path.Combine(directory, TeamsDirectoryName, string.Concat(leagueId, ".json"));
        if (File.Exists(nested))
        {
            return File.ReadAllBytes(nested);
        }

        return TryReadBytes(directory, string.Concat(leagueId, ".json"));
    }

    /// <summary>
    /// Reads a fixture file's bytes.
    /// </summary>
    /// <param name="directory">The fixture directory.</param>
    /// <param name="fileName">The file name inside it.</param>
    /// <returns>The bytes, or <see langword="null"/> when the file is absent.</returns>
    public static byte[]? TryReadBytes(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private static JsonDocument? ReadJson(string directory, string fileName)
    {
        var bytes = TryReadBytes(directory, fileName);
        return bytes is null ? null : JsonDocument.Parse(bytes);
    }

    private static JsonDocument? ReadGridJson(string directory)
    {
        var plain = TryReadBytes(directory, GridFileName);
        if (plain is not null)
        {
            return JsonDocument.Parse(plain);
        }

        var compressed = TryReadBytes(directory, GridGzipFileName);
        if (compressed is null)
        {
            return null;
        }

        using var stream = new MemoryStream(compressed);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        return JsonDocument.Parse(gzip);
    }

    private static string? ReadString(JsonElement row, string property)
        => row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadInt(JsonElement row, string property)
    {
        if (!row.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out var number) ? number : null,
            JsonValueKind.String => int.TryParse(
                value.GetString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : null,
            _ => null,
        };
    }

    private static double? ReadDouble(JsonElement row, string property)
    {
        if (!row.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDouble(out var number) ? number : null,
            JsonValueKind.String => double.TryParse(
                value.GetString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : null,
            _ => null,
        };
    }

    private static DateTimeOffset? ReadTimestamp(JsonElement row, string property)
        => row.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed)
            ? parsed
            : null;
}
