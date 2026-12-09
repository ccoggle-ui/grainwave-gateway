// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
// Ported from vantaflow/ultra-tv 837b94e7 (MIT), android-native/app/src/main/kotlin/com/ultratv/tv/nativeapp/data/sport/SportDetector.kt

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>
/// Pure multilingual sports programme and channel detector (fr / en / es / ar / pl plus US team/separator extensions).
/// Case- and accent-insensitive with whole-token matching ("Transport" is not sport).
/// </summary>
public static class SportDetector
{
    private static readonly Regex NonLetter = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    /// <summary>
    /// Folds text to lowercase NFKD without non-spacing marks, stripping tatweel and normalizing
    /// non-decomposing letters (l-stroke, eszett, o-slash, alef variants, ta marbouta, alef maqsoura),
    /// collapsing non-letter/non-digit runs to single spaces.
    /// </summary>
    public static string Fold(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        var n = s.Normalize(NormalizationForm.FormKD).ToLowerInvariant();
        var sb = new StringBuilder(n.Length);
        foreach (var ch in n)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            switch (ch)
            {
                case '\u0640': // tatweel
                    break;
                case '\u0142': // ł
                    sb.Append('l');
                    break;
                case '\u00df': // ß
                    sb.Append("ss");
                    break;
                case '\u00f8': // ø
                    sb.Append('o');
                    break;
                case '\u0623': // أ
                case '\u0625': // إ
                case '\u0622': // آ
                    sb.Append('\u0627'); // ا
                    break;
                case '\u0629': // ة
                    sb.Append('\u0647'); // ه
                    break;
                case '\u0649': // ى
                    sb.Append('\u064a'); // ي
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return NonLetter.Replace(sb.ToString(), " ").Trim();
    }

    internal static IReadOnlyList<string> Tokens(string folded)
    {
        if (string.IsNullOrEmpty(folded))
        {
            return Array.Empty<string>();
        }

        return Array.ConvertAll(folded.Split(' '), StripArticle);
    }

    private static string StripArticle(string t) =>
        t.Length > 4 && t.StartsWith("\u0627\u0644", StringComparison.Ordinal) ? t[2..] : t;

    private sealed class Words
    {
        private readonly HashSet<string> _exact;
        private readonly string[] _starts;
        private readonly string[] _phrases;

        public Words(
            IEnumerable<string> words,
            IEnumerable<string>? prefixes = null,
            IEnumerable<string>? phrases = null)
        {
            _exact = words.Select(w => StripArticle(Fold(w))).ToHashSet(StringComparer.Ordinal);
            _starts = (prefixes ?? Array.Empty<string>()).Select(Fold).ToArray();
            _phrases = (phrases ?? Array.Empty<string>()).Select(p => " " + Fold(p) + " ").ToArray();
        }

        public bool Matches(string folded, IReadOnlyList<string>? toks = null)
        {
            if (string.IsNullOrEmpty(folded))
            {
                return false;
            }

            toks ??= Tokens(folded);
            foreach (var t in toks)
            {
                if (_exact.Contains(t))
                {
                    return true;
                }

                foreach (var p in _starts)
                {
                    if (t.StartsWith(p, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            if (_phrases.Length == 0)
            {
                return false;
            }

            var padded = " " + folded + " ";
            foreach (var p in _phrases)
            {
                if (padded.Contains(p, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static readonly Words Disciplines = new(
        words: new[]
        {
            "football", "foot", "soccer", "futbol", "fussball", "calcio", "basket", "nba", "nfl", "nhl", "mlb", "tennis", "tenis",
            "rugby", "f1", "motogp", "boxe", "boxing", "boxeo", "ufc", "mma", "cycling", "volley", "golf", "cricket", "baseball",
            "hockey", "nascar", "wta", "atp", "motocross", "snooker", "darts", "mecz", "meczu", "mecze", "pilka", "ekstraklasa",
            "koszykowka", "siatkowka", "zuzel", "baloncesto", "ciclismo", "balonmano", "automovilismo", "motociclismo", "automobilisme",
            "\u0645\u0628\u0627\u0631\u0627\u0629", "\u0645\u0628\u0627\u0631\u064a\u0627\u062a", "\u062f\u0648\u0631\u064a", "\u0643\u0623\u0633",
        },
        prefixes: new[] { "footbal", "basketbal", "handbal", "volleybal", "cyclis", "athleti", "gymnast", "fussbal", "natation", "swimming", "formul" },
        phrases: new[]
        {
            "moto gp", "moto 3", "moto2", "kick boxing", "arts martiaux", "pilka nozna", "pilka reczna", "skoki narciarskie", "tennis de table",
            "\u0643\u0631\u0629 \u0627\u0644\u0642\u062f\u0645", "\u0643\u0631\u0629 \u0627\u0644\u0633\u0644\u0629", "\u0643\u0631\u0629 \u0627\u0644\u064a\u062f", "\u0643\u0631\u0629 \u0627\u0644\u0637\u0627\u0626\u0631\u0629", "\u0643\u0631\u0629 \u0627\u0644\u0645\u0636\u0631\u0628",
        });

    private static readonly Words Competitions = new(
        words: new[] { "bundesliga", "laliga", "eredivisie", "botola", "wimbledon", "afcon", "ucl", "uefa", "fifa", "olympics" },
        phrases: new[]
        {
            "premier league", "champions league", "europa league", "conference league", "la liga", "liga mx", "liga portugal", "serie a",
            "ligue 1", "ligue 2", "ligue des champions", "ligue europa", "coupe du monde", "world cup", "copa america", "copa libertadores",
            "copa del rey", "fa cup", "coupe de france", "carabao cup", "grand prix", "formula 1", "formule 1", "formula one", "tour de france",
            "roland garros", "us open", "australian open", "grand slam", "super bowl", "six nations", "top 14", "champions cup",
            "coupe d afrique", "africa cup", "jeux olympiques", "diamond league", "liga mistrzow", "puchar polski", "liga de campeones",
            "\u0643\u0623\u0633 \u0627\u0644\u0639\u0627\u0644\u0645", "\u062f\u0648\u0631\u064a \u0623\u0628\u0637\u0627\u0644", "\u0627\u0644\u062f\u0648\u0631\u064a \u0627\u0644\u0625\u0633\u0628\u0627\u0646\u064a", "\u0627\u0644\u062f\u0648\u0631\u064a \u0627\u0644\u0625\u0646\u062c\u0644\u064a\u0632\u064a", "\u0627\u0644\u062f\u0648\u0631\u064a \u0627\u0644\u0625\u064a\u0637\u0627\u0644\u064a",
        });

    private static readonly Words Generic = new(
        words: new[] { "sport", "sports", "spor", "deporte", "deportes", "deportivo", "deportiva", "sportif", "sportive", "sportifs", "sportowy", "sportowe", "\u0631\u064a\u0627\u0636\u0629", "\u0631\u064a\u0627\u0636\u064a", "\u0631\u064a\u0627\u0636\u064a\u0629", "\u0631\u064a\u0627\u0636\u0627\u062a" },
        prefixes: new[] { "sport", "deport" });

    private static readonly Words Negative = new(
        words: new[] { "teleshopping", "teleachat", "televente" },
        phrases: new[] { "tele achat", "tele shopping", "tele boutique", "home shopping" });

    private static readonly Words TeamWords = new(
        words: new[]
        {
            "fc", "cf", "ac", "cd", "ca", "rc", "ud", "afc", "sv", "fk", "bk", "psg", "om", "ol", "asse", "ogcn", "losc", "rcl", "oss",
            "athletic", "atletico", "sporting", "olympique", "olympiakos", "racing", "dynamo", "dinamo", "rovers", "wanderers", "rangers",
            "celtic", "juventus", "milan", "napoli", "lazio", "barcelona", "barcelone", "barca", "madrid", "marseille", "lyon", "monaco",
            "lille", "rennes", "nantes", "strasbourg", "bayern", "munich", "dortmund", "leverkusen", "schalke", "chelsea", "arsenal",
            "liverpool", "tottenham", "everton", "manchester", "newcastle", "wydad", "raja", "hassania", "berkane", "ahly", "zamalek",
            "esperance", "sevilla", "valencia", "betis", "villarreal", "porto", "benfica", "ajax", "galatasaray", "fenerbahce", "besiktas",
            "lakers", "celtics", "warriors", "knicks", "lech", "legia", "wisla", "gornik", "cracovia", "slask", "lechia",
            "\u0627\u0644\u0623\u0647\u0644\u064a", "\u0627\u0644\u0632\u0645\u0627\u0644\u0643", "\u0627\u0644\u0647\u0644\u0627\u0644", "\u0627\u0644\u0646\u0635\u0631", "\u0627\u0644\u0648\u062f\u0627\u062f", "\u0627\u0644\u0631\u062c\u0627\u0621", "\u0631\u064a\u0627\u0644", "\u0628\u0631\u0634\u0644\u0648\u0646\u0629",
            // US pro team nicknames (distinctive tokens unlikely to match movie/show titles)
            "bears", "packers", "patriots", "chiefs", "cowboys", "eagles", "steelers", "ravens", "49ers", "niners",
            "seahawks", "bills", "dolphins", "bengals", "browns", "broncos", "chargers", "raiders", "texans", "colts",
            "jaguars", "titans", "commanders", "vikings", "lions", "falcons", "panthers", "saints", "buccaneers", "bucs",
            "cardinals", "nuggets", "clippers", "mavericks", "mavs", "cavaliers", "cavs", "pistons", "pacers", "hornets",
            "timberwolves", "blazers", "rockets", "grizzlies", "pelicans", "yankees", "dodgers", "phillies", "astros",
            "mariners", "padres", "orioles", "brewers", "braves", "mets", "guardians", "diamondbacks", "pirates", "rockies",
            "marlins", "nationals", "athletics", "bruins", "canadiens", "habs", "blackhawks", "penguins", "oilers", "canucks",
            "avalanche", "predators", "sabres", "islanders", "capitals", "flyers", "hurricanes", "senators", "kraken",
        },
        prefixes: new[] { "united", "juventus", "atletic" },
        phrases: new[]
        {
            "chicago bears", "green bay packers", "red sox", "white sox", "maple leafs", "blue jays", "trail blazers",
            "golden knights", "blue jackets", "miami heat", "orlando magic", "utah jazz", "dallas stars", "phoenix suns",
            "chicago bulls", "milwaukee bucks", "chicago cubs", "new york jets", "winnipeg jets", "brooklyn nets",
            "tampa bay rays", "tampa bay lightning", "los angeles rams", "los angeles kings", "sacramento kings",
            "new york giants", "san francisco giants", "san antonio spurs", "minnesota wild", "st louis blues",
            "cincinnati reds", "atlanta hawks", "anaheim ducks", "calgary flames", "san jose sharks", "oklahoma city thunder",
        });

    private static readonly Words Channel = new(
        words: new[]
        {
            "dazn", "tsn", "ssc", "foot", "nba", "nfl", "nhl", "mlb", "ufc", "wwe", "golf", "tennis", "f1", "gol", "mutv", "arryadia", "alkass",
            "botola", "laliga", "bundesliga", "\u0633\u0628\u0648\u0631\u062a", "\u0633\u0628\u0648\u0631\u062a\u0633", "\u0627\u0644\u0631\u064a\u0627\u0636\u064a\u0629", "\u0627\u0644\u0631\u064a\u0627\u0636\u0629",
        },
        prefixes: new[] { "beinsport", "espn", "eurosport", "supersport", "dsport", "motorsport", "racing", "fight" },
        phrases: new[] { "bein sport", "bein sports", "ligue 1", "premier league", "champions league", "serie a", "la liga" });

    private static readonly Words BeinNotSport = new(
        new[] { "movies", "drama", "series", "serie", "junior", "gourmet", "cinema", "box", "premium" });

    private static readonly Regex Versus = new(@"^(.{2,60}?)\s+(?:vs\.?|versus|v/s)\s+(.{2,60})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Dash = new(@"^(.{2,40}?)\s+[-\u2013\u2014]\s+(.{2,40}?)\s*(?:\(.*\)|\[.*\])?\s*$", RegexOptions.Compiled);
    private static readonly Regex AtMatch = new(@"^(.{2,60}?)\s+(?:@|at)\s+(.{2,60}?)\s*(?:\(.*\)|\[.*\])?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LivePrefix = new(@"^\s*(?:live|direct|en direct|en vivo|en directo|na zywo|na \u017cywo|\u0645\u0628\u0627\u0634\u0631)\s*[:|\u2022\-\u2013]\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsTeamLike(string side) => TeamWords.Matches(Fold(side));

    private static bool MatchesAnyKeyword(string f, IReadOnlyList<string> toks) =>
        Generic.Matches(f, toks) || Disciplines.Matches(f, toks) || Competitions.Matches(f, toks);

    /// <summary>
    /// Determines whether a programme title/description represents sports content.
    /// </summary>
    public static bool IsSportProgramme(string? title, string? description = null, bool onSportChannel = false)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var f = Fold(title);
        if (f.Length == 0)
        {
            return false;
        }

        var toks = Tokens(f);
        if (Negative.Matches(f, toks))
        {
            return false;
        }

        if (onSportChannel)
        {
            return true;
        }

        if (MatchesAnyKeyword(f, toks))
        {
            return true;
        }

        var live = LivePrefix.Match(title);
        var rest = live.Success ? title[(live.Index + live.Length)..].Trim() : title.Trim();

        var vs = Versus.Match(rest);
        if (vs.Success && (live.Success || IsTeamLike(vs.Groups[1].Value) || IsTeamLike(vs.Groups[2].Value)))
        {
            return true;
        }

        var dash = Dash.Match(rest);
        if (dash.Success)
        {
            var a = IsTeamLike(dash.Groups[1].Value);
            var b = IsTeamLike(dash.Groups[2].Value);
            if ((a && b) || (live.Success && (a || b)))
            {
                return true;
            }
        }

        var at = AtMatch.Match(rest);
        if (at.Success && IsTeamLike(at.Groups[1].Value) && IsTeamLike(at.Groups[2].Value))
        {
            return true;
        }

        if (description is not null)
        {
            var head = description.Length > 120 ? description[..120] : description;
            if (Competitions.Matches(Fold(head)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a channel is a sports channel from its name and/or category name.
    /// </summary>
    public static bool IsSportChannel(string? channelName, string? categoryName) =>
        IsSportName(channelName) || IsSportName(categoryName);

    private static bool IsSportName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var f = Fold(name);
        if (f.Length == 0)
        {
            return false;
        }

        var toks = Tokens(f);
        if (Negative.Matches(f, toks))
        {
            return false;
        }

        if (Generic.Matches(f, toks) || Channel.Matches(f, toks))
        {
            return true;
        }

        return toks.Contains("bein", StringComparer.Ordinal) && !BeinNotSport.Matches(f, toks);
    }

    /// <summary>
    /// Case-insensitive SQL LIKE pre-filter patterns for programme titles.
    /// </summary>
    public static IReadOnlyList<string> TitleLike { get; } = new[]
    {
        "%sport%", "%football%", "%soccer%", "% vs %", "% vs. %", "live :%", "live:%", "direct :%", "direct:%", "%ligue 1%", "%league%",
        "%liga%", "%bundesliga%", "%serie a%", "%nba%", "%nfl%", "%nhl%", "%ufc%", "%mma%", "%tennis%", "%tenis%", "%rugby%", "%basket%",
        "%handball%", "%cyclisme%", "%formul%", "%motogp%", "%boxe%", "%boxing%", "%f_tbol%", "%mecz%", "%coupe du monde%", "%grand prix%",
        "%botola%", "%derby%", "%\u0643\u0631\u0629%", "%\u0645\u0628\u0627\u0631\u0627\u0629%", "%\u062f\u0648\u0631\u064a%", "%\u0631\u064a\u0627\u0636%",
    };

    /// <summary>
    /// Case-insensitive SQL LIKE pre-filter patterns for channel names.
    /// </summary>
    public static IReadOnlyList<string> ChannelLike { get; } = new[]
    {
        "%sport%", "%bein%", "%dazn%", "%espn%", "%ssc%", "%tsn%", "%foot%", "%nba%", "%nfl%", "%ufc%", "%golf%", "%tennis%", "%racing%",
        "%motor%", "%deport%", "%arryadia%", "%alkass%", "%\u0631\u064a\u0627\u0636%", "%\u0633\u0628\u0648\u0631\u062a%",
    };
}
