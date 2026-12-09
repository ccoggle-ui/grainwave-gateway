// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
// Ported from vantaflow/ultra-tv 837b94e7 (MIT), android-native/app/src/test/kotlin/com/ultratv/tv/nativeapp/data/sport/SportMatchingTest.kt

using System;
using System.Collections.Generic;
using System.Linq;
using Grainwave.Sports;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class SportMatchingTests
{
    private const long MinMs = 60_000L;
    private const long T0 = 1_700_000_000_000L;

    private static SportChannel Ch(long id, string name = "", int num = 0, string lang = "", string? country = null, int quality = 0)
    {
        var actualName = string.IsNullOrEmpty(name) ? $"Chaine {id}" : name;
        return new SportChannel(id, actualName, actualName, num, quality, lang, country);
    }

    private static SportEntry Entry(SportChannel c, string title, long start = T0, bool sportChannel = false) =>
        new(
            c,
            new SportProgram(c.Id, title, start, start + 120 * MinMs),
            sportChannel,
            true);

    private static string Key(string title) => SportMatching.Parse(title).Key;

    private static bool Same(string a, string b, long dMin = 0) =>
        SportMatching.SameEvent(SportMatching.Parse(a), T0, SportMatching.Parse(b), T0 + dMin * MinMs);

    [Fact]
    public void Francais_VariantesDuMemeMatch()
    {
        var k = Key("PSG - OM");
        Assert.Equal(k, Key("Paris SG vs Marseille"));
        Assert.Equal(k, Key("Ligue 1 : PSG / OM"));
        Assert.Equal(k, Key("Ligue 1 : Paris Saint-Germain - Olympique de Marseille"));
        Assert.Equal(k, Key("Direct : Paris SG contre OM (HD)"));
        Assert.Equal(k, Key("OM - PSG"));
        Assert.Equal("ligue1", SportMatching.Parse("Ligue 1 : PSG / OM").Competition);
        Assert.Equal("ligue1", SportMatching.Parse("FR | Ligue 1 Uber Eats - PSG - OM").Competition);
    }

    [Fact]
    public void Anglais_AbreviationsCourantes()
    {
        Assert.Equal(Key("Man Utd vs Liverpool"), Key("Manchester United v Liverpool FC"));
        Assert.Equal(Key("Man City vs Spurs"), Key("Premier League: Manchester City - Tottenham Hotspur"));
        Assert.Equal(Key("Real Madrid vs Barca"), Key("Real Madrid CF - FC Barcelona"));
        Assert.Equal(Key("Bayern Munich vs BVB"), Key("FC Bayern M\u00fcnchen - Borussia Dortmund"));
        Assert.Equal(Key("Inter vs Juve"), Key("Inter Milan - Juventus FC 20:45"));
        Assert.Equal("epl", SportMatching.Parse("Premier League: Man City v Spurs").Competition);
    }

    [Fact]
    public void Espagnol_Et_Portugais()
    {
        Assert.Equal(Key("Atl\u00e9tico de Madrid vs Barcelona"), Key("Atletico Madrid x FC Barcelona"));
        Assert.Equal("laliga", SportMatching.Parse("LaLiga: Sevilla - Betis").Competition);
    }

    [Fact]
    public void ArabeTranslitere_Et_Arabe()
    {
        Assert.Equal(Key("Al Ahly vs Zamalek"), Key("\u0627\u0644\u0623\u0647\u0644\u064a - \u0627\u0644\u0632\u0645\u0627\u0644\u0643"));
        Assert.Equal(Key("Al-Ahly SC vs Zamalek SC"), Key("Ahly - Zamalek"));
        Assert.Equal(Key("Wydad AC - Raja CA"), Key("Wydad Casablanca vs Raja Casablanca"));
        Assert.Equal(Key("Wydad AC - Raja CA"), Key("\u0627\u0644\u0648\u062f\u0627\u062f - \u0627\u0644\u0631\u062c\u0627\u0621"));
        Assert.Equal(Key("Al Hilal - Al Nassr"), Key("\u0627\u0644\u0647\u0644\u0627\u0644 \u0636\u062f \u0627\u0644\u0646\u0635\u0631"));
        Assert.Equal("botola", SportMatching.Parse("Botola Pro: Wydad - Raja").Competition);
    }

    [Fact]
    public void Horaire_ToleranceDe15Minutes()
    {
        Assert.True(Same("PSG - OM", "Paris SG vs Marseille", 0));
        Assert.True(Same("PSG - OM", "Paris SG vs Marseille", 15));
        Assert.True(Same("PSG - OM", "Paris SG vs Marseille", -15));
        Assert.False(Same("PSG - OM", "Paris SG vs Marseille", 16));
        Assert.False(Same("PSG - OM", "PSG - OM", 24 * 60));
    }

    [Fact]
    public void CompetitionsDifferentes_OntPasMelangees()
    {
        Assert.False(Same("Ligue 1 : PSG - OM", "Coupe de France : PSG - OM"));
        Assert.True(Same("Ligue 1 : PSG - OM", "PSG - OM"));
    }

    [Fact]
    public void EquipesDifferentes_NonRapprochees()
    {
        Assert.False(Same("PSG - OM", "PSG - Lyon"));
        Assert.False(Same("Man City - Arsenal", "Man Utd - Arsenal"));
        Assert.False(Same("Real Madrid - Barcelona", "Atletico Madrid - Barcelona"));
    }

    [Fact]
    public void SansEquipes_TitreIdentiqueEtHoraireStrict()
    {
        Assert.True(Same("UFC 300 : Main Card", "UFC 300 : Main Card (HD)", 0));
        Assert.True(Same("Grand Prix de Monaco", "Grand Prix de Monaco - Live", 5));
        Assert.False(Same("Grand Prix de Monaco", "Grand Prix de Monaco", 6));
        Assert.False(Same("Football", "Basketball"));
        Assert.False(Same("Magazine du sport", "Studio foot"));
        Assert.False(Same(string.Empty, string.Empty, 0));
    }

    [Fact]
    public void TitreAvecTiretsDansUnNom_NeSeCassePas()
    {
        var p = SportMatching.Parse("Paris Saint-Germain - Marseille");
        Assert.True(p.IsMatch);
        Assert.Equal(Key("PSG - OM"), p.Key);
        Assert.False(SportMatching.Parse("PSG - PSG").IsMatch);
        Assert.False(SportMatching.Parse("Documentaire - Histoire - Culture").IsMatch);
    }

    [Fact]
    public void CompetitionOf_ReconnaitLesNomsCourants()
    {
        Assert.Equal("ucl", SportMatching.CompetitionOf("UEFA Champions League"));
        Assert.Equal("ucl", SportMatching.CompetitionOf("Ligue des Champions"));
        Assert.Equal("caf-cl", SportMatching.CompetitionOf("CAF Champions League"));
        Assert.Equal("laliga", SportMatching.CompetitionOf("La Liga EA Sports"));
        Assert.Null(SportMatching.CompetitionOf("Football"));
    }

    [Fact]
    public void CanonTeam_StatutsEtAccentsIgnores()
    {
        Assert.Equal("psg", SportMatching.CanonTeam("Paris S.G."));
        Assert.Equal("bayern", SportMatching.CanonTeam("Bayern M\u00fcnchen"));
        Assert.Equal(SportMatching.CanonTeam("FC Nantes"), SportMatching.CanonTeam("Nantes"));
        Assert.Equal(string.Empty, SportMatching.CanonTeam("  "));
    }

    [Fact]
    public void Groups_RegroupeParEvenement_EtSepareLesAutres()
    {
        var a = Ch(1);
        var b = Ch(2);
        var c = Ch(3);
        var d = Ch(4);
        var list = new List<SportEntry>
        {
            Entry(a, "PSG - OM"),
            Entry(b, "Ligue 1 : Paris SG vs Marseille", T0 + 10 * MinMs),
            Entry(c, "Lyon - Monaco"),
            Entry(d, "PSG - OM", T0 + 3 * 24 * 60 * MinMs),
        };

        var g = SportMatching.Groups(list);
        Assert.Equal(3, g.Count);
        Assert.Equal(new HashSet<long> { 1L, 2L }, g.First(x => x.Count == 2).Select(x => x.Channel.Id).ToHashSet());
    }

    [Fact]
    public void AlsoOn_AutresChainesSeulement_Triees()
    {
        var a = Ch(1, "TV A", num: 5);
        var b = Ch(2, "TV B", num: 3);
        var c = Ch(3, "TV C", num: 1);
        var hd = Ch(4, "TV D FHD", quality: 3);
        var x = Ch(5, "Autre");

        var list = new List<SportEntry>
        {
            Entry(a, "PSG - OM"),
            Entry(b, "Paris SG vs Marseille", T0 + 5 * MinMs),
            Entry(c, "PSG / OM"),
            Entry(hd, "PSG - OM"),
            Entry(x, "Lyon - Nice"),
        };

        var @out = SportMatching.AlsoOn(list[0], list);
        Assert.Equal(new[] { 4L, 3L, 2L }, @out.Select(e => e.Channel.Id));
        Assert.Empty(SportMatching.AlsoOn(list[4], list));
    }

    [Fact]
    public void AlsoOn_UneEntreeParChaine()
    {
        var a = Ch(1);
        var b = Ch(2);
        var list = new List<SportEntry>
        {
            Entry(a, "PSG - OM"),
            Entry(b, "PSG - OM"),
            Entry(b, "Paris SG vs Marseille", T0 + 5 * MinMs),
        };

        Assert.Single(SportMatching.AlsoOn(list[0], list));
    }

    [Fact]
    public void AlsoOnMap_ClePourChaqueMembre()
    {
        var a = Ch(1);
        var b = Ch(2);
        var c = Ch(3);
        var list = new List<SportEntry>
        {
            Entry(a, "PSG - OM"),
            Entry(b, "Paris SG vs Marseille"),
            Entry(c, "Autre chose"),
        };

        var m = SportMatching.AlsoOnMap(list);
        Assert.Equal(new[] { 2L }, m[SportMatching.EntryKey(list[0])].Select(e => e.Channel.Id));
        Assert.Equal(new[] { 1L }, m[SportMatching.EntryKey(list[1])].Select(e => e.Channel.Id));
        Assert.False(m.ContainsKey(SportMatching.EntryKey(list[2])));
    }

    [Fact]
    public void Collapse_GardeLaPremiere_EtConserveLOrdre()
    {
        var a = Ch(1);
        var b = Ch(2);
        var c = Ch(3);
        var list = new List<SportEntry>
        {
            Entry(a, "Lyon - Nice"),
            Entry(b, "PSG - OM"),
            Entry(c, "Paris SG vs Marseille", T0 + MinMs),
        };

        Assert.Equal(new[] { 1L, 2L }, SportMatching.Collapse(list).Select(e => e.Channel.Id));
        Assert.Empty(SportMatching.Collapse(Array.Empty<SportEntry>()));
    }

    [Fact]
    public void BadgesOf_QualiteEtLangue()
    {
        Assert.Equal("FHD \u00b7 FR", SportMatching.BadgesOf(Ch(1, lang: "fr", quality: 3)));
        Assert.Equal("HD \u00b7 MA", SportMatching.BadgesOf(Ch(1, country: "MA", quality: 2)));
        Assert.Equal(string.Empty, SportMatching.BadgesOf(Ch(1)));
        Assert.Equal("4K", SportMatching.BadgesOf(Ch(1, quality: 4)));
    }

    [Fact]
    public void Selections_NomsFrancaisEtAnglais()
    {
        Assert.Equal(SportMatching.CanonTeam("Congo DR"), SportMatching.CanonTeam("RD Congo"));
        Assert.Equal(SportMatching.CanonTeam("Egypt"), SportMatching.CanonTeam("\u00c9gypte"));
        Assert.Equal(SportMatching.CanonTeam("Ivory Coast"), SportMatching.CanonTeam("C\u00f4te d'Ivoire"));
        Assert.Equal(SportMatching.CanonTeam("Equatorial Guinea"), SportMatching.CanonTeam("Guin\u00e9e \u00e9quatoriale"));
        Assert.NotEqual(SportMatching.CanonTeam("Guinea"), SportMatching.CanonTeam("Guin\u00e9e \u00e9quatoriale"));
        Assert.NotEqual(SportMatching.CanonTeam("Congo"), SportMatching.CanonTeam("RD Congo"));

        var expected = string.Join(
            "|",
            new[] { SportMatching.CanonTeam("Congo DR"), SportMatching.CanonTeam("Sierra Leone") }
                .OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(
            expected,
            SportMatching.Parse("Football : Qualifications de la CAN | RD Congo / Sierra Leone").Key);
    }

    [Fact]
    public void Us_AtAndAtSignAndLeaguePrefix_GiveOneKey()
    {
        var p1 = SportMatching.Parse("Bears @ Packers");
        var p2 = SportMatching.Parse("Chicago Bears at Green Bay Packers");
        var p3 = SportMatching.Parse("NFL: Bears vs. Packers");
        var p4 = SportMatching.Parse("NFL: Bears @ Packers");

        Assert.True(p1.IsMatch);
        Assert.True(p2.IsMatch);
        Assert.True(p3.IsMatch);
        Assert.True(p4.IsMatch);

        Assert.Equal(p1.Key, p2.Key);
        Assert.Equal(p1.Key, p3.Key);
        Assert.Equal(p1.Key, p4.Key);
        Assert.Equal("nfl", p3.Competition);
        Assert.Equal("nfl", p4.Competition);

        Assert.True(SportMatching.SameEvent(p1, T0, p3, T0 + 10 * MinMs));
    }

    [Fact]
    public void Us_LeadingLeaguePipePrefix_SplitsLikeColonRule()
    {
        var p1 = SportMatching.Parse("NBA | Lakers at Celtics");
        var p2 = SportMatching.Parse("Lakers @ Celtics");

        Assert.True(p1.IsMatch);
        Assert.True(p2.IsMatch);
        Assert.Equal("nba", p1.Competition);
        Assert.Equal(p2.Key, p1.Key);
    }

    [Fact]
    public void Us_AtBetweenNonTeams_IsNotAMatch()
    {
        var batman = SportMatching.Parse("Batman at Night");
        Assert.False(batman.IsMatch);

        var batmanAtSign = SportMatching.Parse("Batman @ Night");
        Assert.False(batmanAtSign.IsMatch);

        var bearsAtNight = SportMatching.Parse("Bears at Night");
        Assert.False(bearsAtNight.IsMatch);

        var prefixWithAt = SportMatching.Parse("Live at 8: Arsenal vs Chelsea");
        Assert.True(prefixWithAt.IsMatch);
        Assert.Equal(Key("Arsenal - Chelsea"), prefixWithAt.Key);
    }

    [Fact]
    public void Parse_LruCache_HoldsUpTo4096Entries()
    {
        for (var i = 0; i < 4200; i++)
        {
            var res = SportMatching.Parse($"CacheTest Team{i}A vs Team{i}B");
            Assert.True(res.IsMatch);
        }

        Assert.Equal(4096, SportMatching.CacheCount);
    }

    [Fact]
    public void DashBetweenNonTeams_AndEnglishCanInOverview_AreNotSportsMatches()
    {
        Assert.False(SportMatching.Parse("Superthotics - Relieve Pain with Every Step").IsMatch);
        Assert.False(SportMatching.Parse("Paris - New York").IsMatch);
        Assert.False(SportMatching.Parse("First Alert Weather Extra - Winter Forecast").IsMatch);
        Assert.False(SportMatching.Parse("afcon | Superthotics - Relieve Pain with Every Step").IsMatch);
        Assert.Null(SportMatching.CompetitionOf("Superthotics is the first genuinely personalized orthotic available without a doctors visit that can instantly relieve pain"));
    }

    [Fact]
    public void RealLinearSoonTitles_ParseCorrectly()
    {
        var chiefs = SportMatching.Parse("NFL Football : Kansas City Chiefs at Buffalo Bills");
        Assert.True(chiefs.IsMatch);
        Assert.Equal("nfl", chiefs.Competition);

        var broncos = SportMatching.Parse("[NFL 01] Denver Broncos @ Pittsburgh Steelers 3:00 PM ET Nov 27");
        Assert.True(broncos.IsMatch);
        Assert.Equal("nfl", SportMatching.CompetitionOf("[NFL 01] Denver Broncos @ Pittsburgh Steelers 3:00 PM ET Nov 27"));

        var leafs = SportMatching.Parse("NHL Hockey / Toronto Maple Leafs at Boston Bruins");
        Assert.True(leafs.IsMatch);
        Assert.Equal("nhl", leafs.Competition);

        var mls = SportMatching.Parse("MLS 03 | Nashville SC vs. FC Cincinnati (English) @ 22 Nov 05:10 PM ET");
        Assert.True(mls.IsMatch);
        Assert.Equal("mls", mls.Competition);

        var laliga = SportMatching.Parse("F\u00fatbol LaLiga / Real Betis vs. Rayo Vallecano");
        Assert.True(laliga.IsMatch);
        Assert.Equal("laliga", laliga.Competition);
    }
}
