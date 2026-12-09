// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
//
// Taxonomy tests only. The source file also carries four test methods that cannot
// compile here yet and are not part of the pure-core port:
//   - GameIndexBuild_PreservesLegacyV1Projection_WhileExposingV2DisplayAndSport
//     exercises GameIndex, ChannelIndex, UserChannelView and SportsService, which
//     arrive in todos 24-28.
//   - PluginConfiguration_Defaults_, _CustomValues_ and _OutOfRangeValues_ cover the
//     plugin's XML configuration type, which the gateway replaces with
//     SportsOptions.

using System;
using System.Collections.Generic;
using System.Linq;
using Grainwave.Sports;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class LeagueTaxonomyTests
{
    [Fact]
    public void LeaguesAll_EveryEntryHasNonOtherSportDerivedFromSportPath()
    {
        Assert.Equal(17, Leagues.All.Count);
        var sportIds = Leagues.Sports.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var league in Leagues.All)
        {
            Assert.NotEqual("other", league.Sport);
            Assert.Contains(league.Sport, sportIds);
            var expectedFirstSegment = league.SportPath.Split('/')[0];
            Assert.Equal(expectedFirstSegment, league.Sport);
            Assert.Equal(league.Sport, Leagues.SportOf(league.Id));
        }
    }

    [Fact]
    public void LeaguesSports_HasExpectedOrderAndDisplayNames()
    {
        Assert.Equal(
            new[]
            {
                new SportInfo("football", "Football"),
                new SportInfo("basketball", "Basketball"),
                new SportInfo("hockey", "Hockey"),
                new SportInfo("soccer", "Soccer"),
                new SportInfo("baseball", "Baseball"),
                new SportInfo("other", "Other"),
            },
            Leagues.Sports);
    }

    [Theory]
    [InlineData("ligue1", "ligue-1", "Ligue 1", "soccer")]
    [InlineData("Ligue 1", "ligue-1", "Ligue 1", "soccer")]
    [InlineData("laliga", "la-liga", "La Liga", "soccer")]
    [InlineData("seriea", "serie-a", "Serie A", "soccer")]
    [InlineData("epl", "premier-league", "Premier League", "soccer")]
    [InlineData("ucl", "champions-league", "UEFA Champions League", "soccer")]
    public void FromGroupSuffix_ResolvesVerifiedLeagueAliases(
        string suffix,
        string expectedId,
        string expectedName,
        string expectedSport)
    {
        var league = Leagues.FromGroupSuffix(suffix);

        Assert.NotNull(league);
        Assert.Equal(expectedId, league!.Id);
        Assert.Equal(expectedName, league.Name);
        Assert.Equal(expectedSport, league.Sport);
        Assert.Equal(expectedName, Leagues.DisplayName(suffix));
        Assert.Equal(expectedSport, Leagues.SportOf(suffix));
    }

    [Fact]
    public void FromLegacyGroupSuffix_PreservesOriginalMap_ExcludingCompactV2Aliases()
    {
        Assert.Equal("la-liga", Leagues.FromLegacyGroupSuffix("laliga")?.Id);
        Assert.Equal("ligue-1", Leagues.FromLegacyGroupSuffix("Ligue 1")?.Id);
        Assert.Null(Leagues.FromLegacyGroupSuffix("ligue1"));
        Assert.Null(Leagues.FromLegacyGroupSuffix("seriea"));
        Assert.Null(Leagues.FromLegacyGroupSuffix("epl"));
        Assert.Null(Leagues.FromLegacyGroupSuffix("ucl"));
        Assert.Null(Leagues.FromLegacyGroupSuffix("UFC"));
    }

    [Fact]
    public void FromCompetitionKey_PreservesLegacyOrdinalAndUntrimmedBehavior()
    {
        Assert.Equal("la-liga", Leagues.FromCompetitionKey("laliga")?.Id);
        Assert.Equal("ligue-1", Leagues.FromCompetitionKey("ligue1")?.Id);
        Assert.Null(Leagues.FromCompetitionKey("LALIGA"));
        Assert.Null(Leagues.FromCompetitionKey(" ligue1 "));

        // V2 taxonomy helpers normalize casing and whitespace independently.
        Assert.Equal("La Liga", Leagues.DisplayName("LALIGA"));
        Assert.Equal("soccer", Leagues.SportOf(" ligue1 "));
    }

    [Theory]
    [InlineData("F1", "F1")]
    [InlineData("f1", "F1")]
    [InlineData("UFC", "UFC")]
    [InlineData("ufc", "UFC")]
    [InlineData("PGA", "PGA")]
    [InlineData("golf", "Golf")]
    [InlineData("GOLF", "Golf")]
    [InlineData("NASCAR", "NASCAR")]
    [InlineData("nascar", "NASCAR")]
    [InlineData("boxing", "Boxing")]
    [InlineData("WWE", "WWE")]
    public void NonTeamAndUnknownSuffixes_MapToOtherSportWithCleanDisplayName(string suffix, string expectedDisplayName)
    {
        Assert.Null(Leagues.FromGroupSuffix(suffix));
        Assert.Equal("other", Leagues.SportOf(suffix));
        Assert.Equal(expectedDisplayName, Leagues.DisplayName(suffix));
    }
}
