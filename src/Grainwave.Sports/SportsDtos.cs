// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Grainwave.Sports;

/// <summary>
/// League summary entry inside <see cref="ScheduleSportDto"/>.
/// </summary>
public sealed record ScheduleLeagueDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name);

/// <summary>
/// Sport category and active leagues inside <see cref="ScheduleResponse"/>.
/// </summary>
public sealed record ScheduleSportDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("leagues")] IReadOnlyList<ScheduleLeagueDto> Leagues);

/// <summary>
/// Team summary inside <see cref="ScheduleGameDto"/>.
/// </summary>
public sealed record ScheduleTeamDto(
    [property: JsonPropertyName("espnId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EspnId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("abbr")] string Abbr,
    [property: JsonPropertyName("logo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Logo = null,
    [property: JsonPropertyName("record"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Record = null,
    [property: JsonPropertyName("score"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Score = null,
    [property: JsonPropertyName("winner"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Winner = null,
    [property: JsonPropertyName("color"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Color = null,
    [property: JsonPropertyName("altColor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AltColor = null,
    [property: JsonPropertyName("logoLarge"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogoLarge = null,
    [property: JsonPropertyName("shortName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ShortName = null,
    [property: JsonPropertyName("logoDark"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogoDark = null);

/// <summary>
/// Betting odds snapshot inside <see cref="ScheduleGameDto"/> or <see cref="OddsBlockDto"/>.
/// </summary>
public sealed record OddsLineDto(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("details"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Details,
    [property: JsonPropertyName("overUnder"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? OverUnder,
    [property: JsonPropertyName("spread"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Spread,
    [property: JsonPropertyName("awayMoneyline"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AwayMoneyline,
    [property: JsonPropertyName("homeMoneyline"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HomeMoneyline,
    [property: JsonPropertyName("asOfUtc")] DateTime AsOfUtc);

/// <summary>
/// Single scheduled game or event returned by the v2 sports schedule endpoint.
/// </summary>
public sealed record ScheduleGameDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("sport")] string Sport,
    [property: JsonPropertyName("league")] string League,
    [property: JsonPropertyName("leagueName")] string LeagueName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("away"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduleTeamDto? Away,
    [property: JsonPropertyName("home"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduleTeamDto? Home,
    [property: JsonPropertyName("day")] string Day,
    [property: JsonPropertyName("startUtc")] DateTime StartUtc,
    [property: JsonPropertyName("endUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? EndUtc,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail,
    [property: JsonPropertyName("network"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Network,
    [property: JsonPropertyName("odds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OddsLineDto? Odds,
    [property: JsonPropertyName("followed")] bool Followed,
    [property: JsonPropertyName("channelCount")] int ChannelCount,
    [property: JsonPropertyName("onNow")] bool OnNow,
    [property: JsonPropertyName("availability")] string Availability,
    [property: JsonPropertyName("confirmedChannelCount")] int ConfirmedChannelCount = 0);

/// <summary>
/// V2 sports schedule hub payload.
/// </summary>
public sealed record ScheduleResponse(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("now")] DateTime NowUtc,
    [property: JsonPropertyName("tz")] string Tz,
    [property: JsonPropertyName("enrichment")] string Enrichment,
    [property: JsonPropertyName("espnAsOfUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? EspnAsOfUtc,
    [property: JsonPropertyName("sports")] IReadOnlyList<ScheduleSportDto> Sports,
    [property: JsonPropertyName("games")] IReadOnlyList<ScheduleGameDto> Games);

/// <summary>
/// Minimal live score and status update for a single game returned inside <see cref="LiveResponse"/>.
/// </summary>
public sealed record LiveGameStateDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail,
    [property: JsonPropertyName("awayScore"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AwayScore,
    [property: JsonPropertyName("homeScore"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HomeScore,
    [property: JsonPropertyName("awayWinner"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AwayWinner,
    [property: JsonPropertyName("homeWinner"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HomeWinner);

/// <summary>
/// Demand-driven live scores and states payload.
/// </summary>
public sealed record LiveResponse(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("now")] DateTime NowUtc,
    [property: JsonPropertyName("games")] IReadOnlyList<LiveGameStateDto> Games);

/// <summary>
/// Ranked channel entry carrying a game inside <see cref="GameDetailResponse"/>.
/// </summary>
public sealed record DetailChannel(
    [property: JsonPropertyName("idx")] int Idx,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("num")] string Num,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("airStartUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? AirStartUtc,
    [property: JsonPropertyName("airEndUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? AirEndUtc,
    [property: JsonPropertyName("onNow")] bool OnNow,
    [property: JsonPropertyName("confirmed")] bool Confirmed = true,
    [property: JsonPropertyName("label"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null,
    [property: JsonPropertyName("teamId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TeamId = null);

/// <summary>
/// Broadcast market entry inside <see cref="GameDetailResponse"/>.
/// </summary>
public sealed record BroadcastDto(
    [property: JsonPropertyName("market")] string Market,
    [property: JsonPropertyName("names")] IReadOnlyList<string> Names);

/// <summary>
/// Venue metadata inside <see cref="GameDetailResponse"/>.
/// </summary>
public sealed record VenueDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("city"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? City);

/// <summary>
/// Channel-first game detail payload.
/// </summary>
public sealed record GameDetailResponse(
    [property: JsonPropertyName("game")] ScheduleGameDto Game,
    [property: JsonPropertyName("channels")] IReadOnlyList<DetailChannel> Channels,
    [property: JsonPropertyName("broadcasts")] IReadOnlyList<BroadcastDto> Broadcasts,
    [property: JsonPropertyName("venue"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VenueDto? Venue);

/// <summary>
/// Catalogue team inside <see cref="SportsTeamsResponse"/> and <see cref="SportsTeamDetailResponse"/>.
/// <paramref name="Id"/> is the ESPN team id, which is only unique within <paramref name="League"/>.
/// </summary>
public sealed record SportsTeamDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("league")] string League,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("shortName")] string ShortName,
    [property: JsonPropertyName("abbr")] string Abbr,
    [property: JsonPropertyName("location")] string Location,
    [property: JsonPropertyName("logo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Logo,
    [property: JsonPropertyName("logoLarge"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogoLarge,
    [property: JsonPropertyName("logoDark"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogoDark,
    [property: JsonPropertyName("color"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Color,
    [property: JsonPropertyName("altColor"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AltColor,
    [property: JsonPropertyName("followed")] bool Followed,
    [property: JsonPropertyName("channelCount")] int ChannelCount);

/// <summary>
/// Catalogue league and its teams inside <see cref="SportsTeamsResponse"/>.
/// </summary>
public sealed record SportsTeamLeagueDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("teams")] IReadOnlyList<SportsTeamDto> Teams);

/// <summary>
/// Sports team catalogue payload.
/// </summary>
public sealed record SportsTeamsResponse(
    [property: JsonPropertyName("leagues")] IReadOnlyList<SportsTeamLeagueDto> Leagues);

/// <summary>
/// Channel dedicated to a team inside <see cref="SportsTeamDetailResponse"/>.
/// Shares its field names with <see cref="DetailChannel"/>.
/// </summary>
public sealed record SportsTeamChannelDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("num")] string Num,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("label"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
    [property: JsonPropertyName("logo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Logo);

/// <summary>
/// Single team payload: the team, its channels and its games in the schedule window.
/// </summary>
public sealed record SportsTeamDetailResponse(
    [property: JsonPropertyName("team")] SportsTeamDto Team,
    [property: JsonPropertyName("channels")] IReadOnlyList<SportsTeamChannelDto> Channels,
    [property: JsonPropertyName("games")] IReadOnlyList<ScheduleGameDto> Games);

/// <summary>
/// Normalized player injury entry inside <see cref="InjuryTeamDto"/>.
/// </summary>
public sealed record InjuryEntryDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("position"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Position,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type,
    [property: JsonPropertyName("detail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail,
    [property: JsonPropertyName("returnDate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReturnDate);

/// <summary>
/// Team injury group inside <see cref="InjuryBlockDto"/>.
/// </summary>
public sealed record InjuryTeamDto(
    [property: JsonPropertyName("espnId")] string EspnId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("entries")] IReadOnlyList<InjuryEntryDto> Entries);

/// <summary>
/// Injuries enrichment block inside <see cref="GameEnrichmentResponse"/>.
/// </summary>
public sealed record InjuryBlockDto(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("asOfUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? AsOfUtc,
    [property: JsonPropertyName("teams")] IReadOnlyList<InjuryTeamDto> Teams);

/// <summary>
/// Odds enrichment block inside <see cref="GameEnrichmentResponse"/>.
/// </summary>
public sealed record OddsBlockDto(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("line"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OddsLineDto? Line);

/// <summary>
/// Per-game ESPN enrichment payload.
/// </summary>
public sealed record GameEnrichmentResponse(
    [property: JsonPropertyName("injuries")] InjuryBlockDto Injuries,
    [property: JsonPropertyName("odds")] OddsBlockDto Odds);
