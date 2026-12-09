// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
// Ported from vantaflow/ultra-tv 837b94e7 (MIT), android-native/app/src/test/kotlin/com/ultratv/tv/nativeapp/data/sport/SportDetectorTest.kt

using System;
using System.Linq;
using Grainwave.Sports;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class SportDetectorTests
{
    private static bool Sport(string title, string? desc = null) =>
        SportDetector.IsSportProgramme(title, desc);

    [Fact]
    public void Fold_AccentsCasseEtLettresSpeciales()
    {
        Assert.Equal("ligue 1 elements", SportDetector.Fold("  LIGUE 1 \u2013 \u00c9l\u00e9ments "));
        Assert.Equal("futbol", SportDetector.Fold("F\u00daTBOL"));
        Assert.Equal("pilka nozna", SportDetector.Fold("Pi\u0142ka no\u017cna"));
        Assert.Equal("sport", SportDetector.Fold("\ud835\udde6\ud835\udde3\ud835\udde2\ud835\udde5\ud835\udde7"));
    }

    [Fact]
    public void Programme_Francais()
    {
        Assert.True(Sport("Le Journal des Sports"));
        Assert.True(Sport("Ligue 1 : PSG - OM"));
        Assert.True(Sport("Rugby : Top 14"));
        Assert.True(Sport("Live: Lyon - Marseille"));
        Assert.True(Sport("Direct : Wydad - Raja"));
        Assert.True(Sport("Real Madrid vs FC Barcelone"));
        Assert.True(Sport("Bar\u00e7a - Real Madrid"));
        Assert.True(Sport("Tennis - Roland Garros"));
        Assert.True(Sport("FORMULE 1 : Grand Prix de Monaco"));
    }

    [Fact]
    public void Programme_Anglais()
    {
        Assert.True(Sport("Premier League: Arsenal v Chelsea") || Sport("Premier League: Arsenal vs Chelsea"));
        Assert.True(Sport("NBA: Lakers vs Celtics"));
        Assert.True(Sport("UFC 300 Main Event"));
        Assert.True(Sport("MotoGP Qualifying"));
        Assert.True(Sport("Live: Manchester United vs Liverpool"));
        Assert.True(Sport("World Cup Highlights"));
    }

    [Fact]
    public void Programme_Espagnol()
    {
        Assert.True(Sport("F\u00fatbol: Sevilla - Betis"));
        Assert.True(Sport("Baloncesto ACB"));
        Assert.True(Sport("En directo: Valencia vs Villarreal"));
        Assert.True(Sport("Deportes Cuatro"));
    }

    [Fact]
    public void Programme_Arabe()
    {
        Assert.True(Sport("\u0645\u0628\u0627\u0631\u0627\u0629 \u0627\u0644\u0623\u0647\u0644\u064a \u0648\u0627\u0644\u0632\u0645\u0627\u0644\u0643"));
        Assert.True(Sport("\u0643\u0631\u0629 \u0627\u0644\u0642\u062f\u0645: \u0627\u0644\u0645\u063a\u0631\u0628 \u0636\u062f \u0627\u0644\u062c\u0632\u0627\u0626\u0631"));
        Assert.True(Sport("\u0627\u0644\u062f\u0648\u0631\u064a \u0627\u0644\u0625\u0633\u0628\u0627\u0646\u064a"));
        Assert.True(Sport("\u0627\u0644\u0646\u0634\u0631\u0629 \u0627\u0644\u0631\u064a\u0627\u0636\u064a\u0629"));
    }

    [Fact]
    public void Programme_Polonais()
    {
        Assert.True(Sport("Mecz Ekstraklasy: Legia - Lech"));
        Assert.True(Sport("Pi\u0142ka no\u017cna: Liga Mistrz\u00f3w"));
        Assert.True(Sport("Koszyk\u00f3wka: Energa Basket Liga") || Sport("Siatk\u00f3wka: PlusLiga"));
    }

    [Fact]
    public void Programme_FaussesAlertes()
    {
        Assert.False(Sport("Transport en commun"));
        Assert.False(Sport("Passport to Paradise"));
        Assert.False(Sport("Support technique"));
        Assert.False(Sport("Godzilla vs Kong"));
        Assert.False(Sport("Paris - New York"));
        Assert.False(Sport("Mon Mercredi - Le Film"));
        Assert.False(Sport("Live: Concert Coldplay"));
        Assert.False(Sport("Les Feux de l'amour"));
        Assert.False(Sport("   "));
        Assert.False(Sport("eSports Weekly"));
    }

    [Fact]
    public void Programme_TeleAchatEcarteMemeSurChaineDeSport()
    {
        Assert.False(SportDetector.IsSportProgramme("T\u00e9l\u00e9achat", onSportChannel: true));
        Assert.False(SportDetector.IsSportProgramme("Teleshopping Sport", onSportChannel: true));
        Assert.True(SportDetector.IsSportProgramme("Plateau d'avant-match", onSportChannel: true));
    }

    [Fact]
    public void Programme_DescriptionNeCompteQuePourLesCompetitions()
    {
        Assert.True(Sport("Match du jour", "Retransmission de la Premier League"));
        Assert.False(Sport("Le grand film", "Un champion de tennis revient chez lui"));
        Assert.False(Sport("Le grand film", new string('x', 130) + " Premier League"));
    }

    [Fact]
    public void Chaine_ParNom()
    {
        var names = new[]
        {
            "beIN SPORTS 1 HD", "FR | Canal+ Sport 360", "RMC Sport 2", "DAZN 1", "Eurosport 1",
            "SuperSport Premier League", "Sky Sports Main Event", "Arena Sport 1", "ESPN 2",
            "TSN 3", "Sport TV 1", "AD Sports 1", "SSC 2", "beIN 1 HD", "Canal+ Foot",
            "Arryadia", "Movistar Deportes"
        };

        foreach (var n in names)
        {
            Assert.True(SportDetector.IsSportChannel(n, null), $"Expected sport channel: {n}");
        }

        Assert.True(SportDetector.IsSportChannel("\u0628\u064a \u0627\u0646 \u0633\u0628\u0648\u0631\u062a 1", null));
    }

    [Fact]
    public void Chaine_ParCategorie()
    {
        Assert.True(SportDetector.IsSportChannel("Chaine X", "FR | SPORTS"));
        Assert.True(SportDetector.IsSportChannel("Chaine X", "\u0642\u0646\u0648\u0627\u062a \u0631\u064a\u0627\u0636\u064a\u0629"));
        Assert.True(SportDetector.IsSportChannel("Chaine X", "DEPORTES"));
        Assert.True(SportDetector.IsSportChannel("Chaine X", "PL | Sportowe"));
    }

    [Fact]
    public void Chaine_FausseAlerte()
    {
        Assert.False(SportDetector.IsSportChannel("Transport TV", null));
        Assert.False(SportDetector.IsSportChannel("beIN Movies 1", "Cin\u00e9ma"));
        Assert.False(SportDetector.IsSportChannel("Movies HD", "Cinema"));
        Assert.False(SportDetector.IsSportChannel("eSports TV", null));
        Assert.False(SportDetector.IsSportChannel("Teleshopping Sport", null));
        Assert.False(SportDetector.IsSportChannel(null, null));
    }

    [Fact]
    public void MotifsLike_SontDesLikeValides()
    {
        foreach (var p in SportDetector.TitleLike.Concat(SportDetector.ChannelLike))
        {
            Assert.False(string.IsNullOrWhiteSpace(p.Replace("%", string.Empty).Replace("_", string.Empty)), $"Invalid LIKE pattern: {p}");
        }
    }

    [Fact]
    public void Programme_UsAtAndAtSignBetweenTeamLikeSides()
    {
        Assert.True(Sport("Bears @ Packers"));
        Assert.True(Sport("Chicago Bears at Green Bay Packers"));
        Assert.True(Sport("NFL: Bears vs. Packers"));
        Assert.True(Sport("NBA | Lakers at Celtics"));

        Assert.False(Sport("Batman at Night"));
        Assert.False(Sport("Batman @ Night"));
        Assert.False(Sport("Bears at Night"));
        Assert.False(Sport("Live: Batman at Night"));
    }
}
