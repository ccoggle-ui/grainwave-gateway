// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
// Ported from vantaflow/ultra-tv 837b94e7 (MIT), android-native/app/src/main/kotlin/com/ultratv/tv/nativeapp/data/sport/SportMatching.kt

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>
/// A parsed sports programme title: optional recognized competition key, stable event key, and whether
/// two distinct sides were matched.
/// </summary>
public sealed record ParsedEvent(string? Competition, string Key, bool IsMatch);

/// <summary>
/// Minimal channel metadata required for event grouping, ordering and badge formatting.
/// </summary>
public sealed record SportChannel(
    long Id,
    string Name,
    string Title,
    int Num = 0,
    int Quality = 0,
    string Lang = "",
    string? Country = null);

/// <summary>
/// Minimal EPG programme metadata required for event grouping and deduplication.
/// </summary>
public sealed record SportProgram(
    long ChannelId,
    string Title,
    long StartMs,
    long EndMs = 0,
    string? Description = null);

/// <summary>
/// Candidate sports programme on a channel.
/// </summary>
public sealed record SportEntry(
    SportChannel Channel,
    SportProgram Prog,
    bool SportChannel,
    bool Strict = true);

/// <summary>
/// Matches EPG sports programmes broadcasting the same event across channels ("PSG - OM",
/// "Paris SG vs Marseille", "Bears @ Packers", "Chicago Bears at Green Bay Packers"...).
/// </summary>
public static class SportMatching
{
    public const long MatchToleranceMs = 15L * 60_000L;
    public const long OtherToleranceMs = 5L * 60_000L;
    public static readonly TimeSpan MatchTolerance = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan OtherTolerance = TimeSpan.FromMinutes(5);

    private const int MaxCacheEntries = 4096;

    private static readonly Regex Brackets = new(@"\([^)]*\)|\[[^\]]*\]", RegexOptions.Compiled);
    private static readonly Regex LivePrefix = new(@"^\s*(?:live|direct|en direct|en vivo|en directo|na zywo|na \u017cywo|\u0645\u0628\u0627\u0634\u0631)\s*[:|\u2022\-\u2013]\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Trailing = new(@"\s*(?:[-\u2013|]\s*)?(?:\d{1,2}\s*[:h]\s*\d{2}|hd|fhd|4k|live|en direct|en vivo|direct)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SepStrong = new(@"\s+(?:vs\.?|v|versus|contre|x|\u0636\u062f|[/\u00d7])\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SepDash = new(@"\s+[-\u2013\u2014]\s+", RegexOptions.Compiled);
    private static readonly Regex SepAt = new(@"\s+(?:@|at)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Suffix = new(@"^(?:u[ -]?\d{2}|women|woman|feminin|f\u00e9minin|femmes|hommes|men|w|f|m|[a-z]{1,3}\d?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> QualityWords = new(StringComparer.Ordinal)
    {
        "hd", "fhd", "4k", "live", "direct", "vivo", "directo",
    };

    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "fc", "cf", "ac", "sc", "cd", "ca", "afc", "sv", "fk", "bk", "rc", "ud", "cs", "us", "as", "club", "de", "du", "the", "al", "el",
    };

    private static readonly Dictionary<string, string> Synonym = new(StringComparer.Ordinal)
    {
        ["utd"] = "united",
        ["atl"] = "atletico",
        ["st"] = "saint",
    };

    private static readonly Dictionary<string, string[]> AliasSrc = new(StringComparer.Ordinal)
    {
        ["psg"] = new[] { "psg", "paris", "paris sg", "paris saint germain", "paris s g", "\u0628\u0627\u0631\u064a\u0633 \u0633\u0627\u0646 \u062c\u064a\u0631\u0645\u0627\u0646" },
        ["marseille"] = new[] { "om", "o marseille", "olympique marseille", "olympique de marseille", "marseille" },
        ["lyon"] = new[] { "ol", "lyon", "lyonnais", "olympique lyonnais", "olympique lyon" },
        ["man united"] = new[] { "man united", "man utd", "manchester united", "manchester utd", "mufc", "\u0645\u0627\u0646\u0634\u0633\u062a\u0631 \u064a\u0648\u0646\u0627\u064a\u062a\u062f" },
        ["man city"] = new[] { "man city", "manchester city", "mcfc", "\u0645\u0627\u0646\u0634\u0633\u062a\u0631 \u0633\u064a\u062a\u064a" },
        ["real madrid"] = new[] { "real madrid", "real", "r madrid", "\u0631\u064a\u0627\u0644 \u0645\u062f\u0631\u064a\u062f" },
        ["barcelona"] = new[] { "barcelona", "barcelone", "barca", "fc barcelona", "\u0628\u0631\u0634\u0644\u0648\u0646\u0629" },
        ["atletico madrid"] = new[] { "atletico madrid", "atletico", "atl madrid", "atm", "\u0627\u062a\u0644\u062a\u064a\u0643\u0648 \u0645\u062f\u0631\u064a\u062f" },
        ["bayern"] = new[] { "bayern", "bayern munich", "bayern munchen", "fc bayern", "\u0628\u0627\u064a\u0631\u0646 \u0645\u064a\u0648\u0646\u062e" },
        ["inter"] = new[] { "inter", "inter milan", "internazionale", "inter milano", "\u0627\u0646\u062a\u0631 \u0645\u064a\u0644\u0627\u0646" },
        ["juventus"] = new[] { "juve", "juventus", "\u064a\u0648\u0641\u0646\u062a\u0648\u0633" },
        ["tottenham"] = new[] { "spurs", "tottenham", "tottenham hotspur" },
        ["wolves"] = new[] { "wolves", "wolverhampton", "wolverhampton wanderers" },
        ["newcastle"] = new[] { "newcastle", "newcastle united", "nufc" },
        ["dortmund"] = new[] { "bvb", "dortmund", "borussia dortmund" },
        ["gladbach"] = new[] { "gladbach", "monchengladbach", "borussia monchengladbach" },
        ["leverkusen"] = new[] { "leverkusen", "bayer leverkusen", "bayer 04 leverkusen" },
        ["sporting"] = new[] { "sporting", "sporting cp", "sporting lisbon", "sporting lisbonne" },
        ["benfica"] = new[] { "benfica", "sl benfica" },
        ["ahly"] = new[] { "ahly", "al ahly", "\u0627\u0644\u0623\u0647\u0644\u064a" },
        ["zamalek"] = new[] { "zamalek", "\u0627\u0644\u0632\u0645\u0627\u0644\u0643" },
        ["wydad"] = new[] { "wydad", "wydad casablanca", "wydad athletic", "\u0627\u0644\u0648\u062f\u0627\u062f" },
        ["raja"] = new[] { "raja", "raja casablanca", "raja club athletic", "\u0627\u0644\u0631\u062c\u0627\u0621" },
        ["hilal"] = new[] { "hilal", "al hilal", "\u0627\u0644\u0647\u0644\u0627\u0644" },
        ["nassr"] = new[] { "nassr", "nasr", "al nassr", "\u0627\u0644\u0646\u0635\u0631" },
        ["esperance"] = new[] { "esperance", "esperance tunis", "esperance sportive tunis", "\u0627\u0644\u062a\u0631\u062c\u064a" },
        // US major-league canonical team aliases (city + nickname -> nickname)
        ["bears"] = new[] { "bears", "chicago bears", "chi bears" },
        ["packers"] = new[] { "packers", "green bay packers", "gb packers" },
        ["patriots"] = new[] { "patriots", "new england patriots", "pats" },
        ["chiefs"] = new[] { "chiefs", "kansas city chiefs", "kc chiefs" },
        ["cowboys"] = new[] { "cowboys", "dallas cowboys" },
        ["eagles"] = new[] { "eagles", "philadelphia eagles" },
        ["steelers"] = new[] { "steelers", "pittsburgh steelers" },
        ["ravens"] = new[] { "ravens", "baltimore ravens" },
        ["49ers"] = new[] { "49ers", "niners", "san francisco 49ers", "sf 49ers" },
        ["seahawks"] = new[] { "seahawks", "seattle seahawks" },
        ["bills"] = new[] { "bills", "buffalo bills" },
        ["dolphins"] = new[] { "dolphins", "miami dolphins" },
        ["bengals"] = new[] { "bengals", "cincinnati bengals" },
        ["browns"] = new[] { "browns", "cleveland browns" },
        ["broncos"] = new[] { "broncos", "denver broncos" },
        ["chargers"] = new[] { "chargers", "los angeles chargers", "la chargers" },
        ["raiders"] = new[] { "raiders", "las vegas raiders", "lv raiders" },
        ["texans"] = new[] { "texans", "houston texans" },
        ["colts"] = new[] { "colts", "indianapolis colts" },
        ["jaguars"] = new[] { "jaguars", "jacksonville jaguars", "jags" },
        ["titans"] = new[] { "titans", "tennessee titans" },
        ["commanders"] = new[] { "commanders", "washington commanders" },
        ["vikings"] = new[] { "vikings", "minnesota vikings" },
        ["lions"] = new[] { "lions", "detroit lions" },
        ["falcons"] = new[] { "falcons", "atlanta falcons" },
        ["saints"] = new[] { "saints", "new orleans saints" },
        ["buccaneers"] = new[] { "buccaneers", "bucs", "tampa bay buccaneers" },
        ["rams"] = new[] { "rams", "los angeles rams", "la rams" },
        ["lakers"] = new[] { "lakers", "los angeles lakers", "la lakers" },
        ["celtics"] = new[] { "celtics", "boston celtics" },
        ["warriors"] = new[] { "warriors", "golden state warriors", "gsw" },
        ["knicks"] = new[] { "knicks", "new york knicks", "ny knicks" },
        ["nets"] = new[] { "nets", "brooklyn nets" },
        ["bucks"] = new[] { "bucks", "milwaukee bucks" },
        ["bulls"] = new[] { "bulls", "chicago bulls" },
        ["cavaliers"] = new[] { "cavaliers", "cavs", "cleveland cavaliers" },
        ["pistons"] = new[] { "pistons", "detroit pistons" },
        ["pacers"] = new[] { "pacers", "indiana pacers" },
        ["hawks"] = new[] { "hawks", "atlanta hawks" },
        ["hornets"] = new[] { "hornets", "charlotte hornets" },
        ["heat"] = new[] { "heat", "miami heat" },
        ["magic"] = new[] { "magic", "orlando magic" },
        ["wizards"] = new[] { "wizards", "washington wizards" },
        ["nuggets"] = new[] { "nuggets", "denver nuggets" },
        ["timberwolves"] = new[] { "timberwolves", "minnesota timberwolves" },
        ["trail blazers"] = new[] { "trail blazers", "blazers", "portland trail blazers" },
        ["thunder"] = new[] { "thunder", "oklahoma city thunder", "okc thunder" },
        ["jazz"] = new[] { "jazz", "utah jazz" },
        ["clippers"] = new[] { "clippers", "los angeles clippers", "la clippers" },
        ["suns"] = new[] { "suns", "phoenix suns" },
        ["mavericks"] = new[] { "mavericks", "mavs", "dallas mavericks" },
        ["rockets"] = new[] { "rockets", "houston rockets" },
        ["grizzlies"] = new[] { "grizzlies", "memphis grizzlies" },
        ["pelicans"] = new[] { "pelicans", "new orleans pelicans" },
        ["spurs sa"] = new[] { "san antonio spurs", "sa spurs" },
        ["76ers"] = new[] { "76ers", "sixers", "philadelphia 76ers" },
        ["raptors"] = new[] { "raptors", "toronto raptors" },
        ["yankees"] = new[] { "yankees", "new york yankees", "ny yankees" },
        ["red sox"] = new[] { "red sox", "boston red sox" },
        ["blue jays"] = new[] { "blue jays", "toronto blue jays" },
        ["orioles"] = new[] { "orioles", "baltimore orioles" },
        ["rays"] = new[] { "rays", "tampa bay rays" },
        ["guardians"] = new[] { "guardians", "cleveland guardians" },
        ["tigers"] = new[] { "tigers", "detroit tigers" },
        ["royals"] = new[] { "royals", "kansas city royals" },
        ["twins"] = new[] { "twins", "minnesota twins" },
        ["white sox"] = new[] { "white sox", "chicago white sox" },
        ["astros"] = new[] { "astros", "houston astros" },
        ["athletics"] = new[] { "athletics", "oakland athletics" },
        ["angels"] = new[] { "angels", "los angeles angels", "la angels" },
        ["mariners"] = new[] { "mariners", "seattle mariners" },
        ["braves"] = new[] { "braves", "atlanta braves" },
        ["marlins"] = new[] { "marlins", "miami marlins" },
        ["mets"] = new[] { "mets", "new york mets", "ny mets" },
        ["phillies"] = new[] { "phillies", "philadelphia phillies" },
        ["nationals"] = new[] { "nationals", "washington nationals" },
        ["cubs"] = new[] { "cubs", "chicago cubs" },
        ["reds"] = new[] { "reds", "cincinnati reds" },
        ["brewers"] = new[] { "brewers", "milwaukee brewers" },
        ["pirates"] = new[] { "pirates", "pittsburgh pirates" },
        ["diamondbacks"] = new[] { "diamondbacks", "arizona diamondbacks" },
        ["rockies"] = new[] { "rockies", "colorado rockies" },
        ["dodgers"] = new[] { "dodgers", "los angeles dodgers", "la dodgers" },
        ["padres"] = new[] { "padres", "san diego padres" },
        ["bruins"] = new[] { "bruins", "boston bruins" },
        ["sabres"] = new[] { "sabres", "buffalo sabres" },
        ["red wings"] = new[] { "red wings", "detroit red wings" },
        ["senators"] = new[] { "senators", "ottawa senators" },
        ["maple leafs"] = new[] { "maple leafs", "toronto maple leafs" },
        ["canadiens"] = new[] { "canadiens", "habs", "montreal canadiens" },
        ["lightning"] = new[] { "lightning", "tampa bay lightning" },
        ["hurricanes"] = new[] { "hurricanes", "carolina hurricanes" },
        ["blue jackets"] = new[] { "blue jackets", "columbus blue jackets" },
        ["devils"] = new[] { "devils", "new jersey devils" },
        ["islanders"] = new[] { "islanders", "new york islanders", "ny islanders" },
        ["flyers"] = new[] { "flyers", "philadelphia flyers" },
        ["penguins"] = new[] { "penguins", "pittsburgh penguins" },
        ["capitals"] = new[] { "capitals", "washington capitals" },
        ["blackhawks"] = new[] { "blackhawks", "chicago blackhawks" },
        ["avalanche"] = new[] { "avalanche", "colorado avalanche" },
        ["stars"] = new[] { "stars", "dallas stars" },
        ["wild"] = new[] { "wild", "minnesota wild" },
        ["predators"] = new[] { "predators", "nashville predators" },
        ["blues"] = new[] { "blues", "st louis blues", "saint louis blues" },
        ["ducks"] = new[] { "ducks", "anaheim ducks" },
        ["flames"] = new[] { "flames", "calgary flames" },
        ["oilers"] = new[] { "oilers", "edmonton oilers" },
        ["sharks"] = new[] { "sharks", "san jose sharks" },
        ["kraken"] = new[] { "kraken", "seattle kraken" },
        ["canucks"] = new[] { "canucks", "vancouver canucks" },
        ["golden knights"] = new[] { "golden knights", "vegas golden knights" },
    };

    private static readonly Dictionary<string, string[]> CountrySrc = new(StringComparer.Ordinal)
    {
        ["egypt"] = new[] { "egypt", "egypte", "egipto", "\u0645\u0635\u0631" },
        ["morocco"] = new[] { "morocco", "maroc", "marruecos", "\u0627\u0644\u0645\u063a\u0631\u0628" },
        ["algeria"] = new[] { "algeria", "algerie", "argelia", "\u0627\u0644\u062c\u0632\u0627\u0626\u0631" },
        ["tunisia"] = new[] { "tunisia", "tunisie", "tunez", "\u062a\u0648\u0646\u0633" },
        ["senegal"] = new[] { "senegal", "\u0627\u0644\u0633\u0646\u063a\u0627\u0644" },
        ["ivorycoast"] = new[] { "ivorycoast", "ivory coast", "cote d ivoire", "cote divoire", "costa de marfil", "\u0633\u0627\u062d\u0644 \u0627\u0644\u0639\u0627\u062c" },
        ["cameroon"] = new[] { "cameroon", "cameroun", "camerun", "\u0627\u0644\u0643\u0627\u0645\u064a\u0631\u0648\u0646" },
        ["southafrica"] = new[] { "southafrica", "south africa", "afrique du sud", "sudafrica", "\u062c\u0646\u0648\u0628 \u0627\u0641\u0631\u064a\u0642\u064a\u0627" },
        ["drcongo"] = new[] { "drcongo", "dr congo", "congo dr", "rd congo", "rdc", "republique democratique du congo", "congo kinshasa", "\u0627\u0644\u0643\u0648\u0646\u063a\u0648 \u0627\u0644\u062f\u064a\u0645\u0642\u0631\u0627\u0637\u064a\u0629" },
        ["congo"] = new[] { "congo", "congo brazzaville", "republique du congo" },
        ["guinea"] = new[] { "guinea", "guinee", "\u063a\u064a\u0646\u064a\u0627" },
        ["eqguinea"] = new[] { "eqguinea", "equatorial guinea", "guinee equatoriale", "guinea ecuatorial" },
        ["guineabissau"] = new[] { "guineabissau", "guinea bissau", "guinee bissau" },
        ["capeverde"] = new[] { "capeverde", "cape verde", "cape verde islands", "cap vert", "cabo verde" },
        ["car"] = new[] { "car", "central african republic", "centrafrique", "republique centrafricaine" },
        ["benin"] = new[] { "benin", "benin" },
        ["chad"] = new[] { "chad", "tchad" },
        ["sudan"] = new[] { "sudan", "soudan", "\u0627\u0644\u0633\u0648\u062f\u0627\u0646" },
        ["southsudan"] = new[] { "southsudan", "south sudan", "soudan du sud" },
        ["libya"] = new[] { "libya", "libye", "libia", "\u0644\u064a\u0628\u064a\u0627" },
        ["mauritania"] = new[] { "mauritania", "mauritanie", "\u0645\u0648\u0631\u064a\u062a\u0627\u0646\u064a\u0627" },
        ["ethiopia"] = new[] { "ethiopia", "ethiopie", "etiopia" },
        ["uganda"] = new[] { "uganda", "ouganda" },
        ["tanzania"] = new[] { "tanzania", "tanzanie" },
        ["zambia"] = new[] { "zambia", "zambie" },
        ["namibia"] = new[] { "namibia", "namibie" },
        ["eswatini"] = new[] { "eswatini", "swaziland" },
        ["comoros"] = new[] { "comoros", "comores", "\u062c\u0632\u0631 \u0627\u0644\u0642\u0645\u0631" },
        ["mauritius"] = new[] { "mauritius", "maurice", "ile maurice" },
        ["gambia"] = new[] { "gambia", "gambie", "the gambia" },
        ["eritrea"] = new[] { "eritrea", "erythree" },
        ["somalia"] = new[] { "somalia", "somalie" },
        ["saotome"] = new[] { "saotome", "sao tome", "sao tome and principe", "sao tome et principe" },
        ["sierraleone"] = new[] { "sierraleone", "sierra leone" },
        ["burkinafaso"] = new[] { "burkinafaso", "burkina faso", "burkina" },
        ["spain"] = new[] { "spain", "espagne", "espana", "\u0627\u0633\u0628\u0627\u0646\u064a\u0627" },
        ["germany"] = new[] { "germany", "allemagne", "alemania", "\u0627\u0644\u0645\u0627\u0646\u064a\u0627" },
        ["italy"] = new[] { "italy", "italie", "italia", "\u0627\u064a\u0637\u0627\u0644\u064a\u0627" },
        ["england"] = new[] { "england", "angleterre", "inglaterra", "\u0627\u0646\u062c\u0644\u062a\u0631\u0627" },
        ["netherlands"] = new[] { "netherlands", "pays bas", "hollande", "holland", "paises bajos", "\u0647\u0648\u0644\u0646\u062f\u0627" },
        ["belgium"] = new[] { "belgium", "belgique", "belgica", "\u0628\u0644\u062c\u064a\u0643\u0627" },
        ["switzerland"] = new[] { "switzerland", "suisse", "suiza" },
        ["croatia"] = new[] { "croatia", "croatie", "croacia" },
        ["denmark"] = new[] { "denmark", "danemark", "dinamarca" },
        ["norway"] = new[] { "norway", "norvege", "noruega" },
        ["sweden"] = new[] { "sweden", "suede", "suecia" },
        ["poland"] = new[] { "poland", "pologne", "polonia" },
        ["scotland"] = new[] { "scotland", "ecosse", "escocia" },
        ["wales"] = new[] { "wales", "pays de galles", "gales" },
        ["ireland"] = new[] { "ireland", "irlande", "republic of ireland", "irlanda" },
        ["nireland"] = new[] { "nireland", "northern ireland", "irlande du nord" },
        ["austria"] = new[] { "austria", "autriche" },
        ["czechia"] = new[] { "czechia", "czech republic", "republique tcheque", "tchequie" },
        ["turkey"] = new[] { "turkey", "turquie", "turkiye", "turquia", "\u062a\u0631\u0643\u064a\u0627" },
        ["greece"] = new[] { "greece", "grece", "grecia" },
        ["hungary"] = new[] { "hungary", "hongrie", "hungria" },
        ["romania"] = new[] { "romania", "roumanie", "rumania" },
        ["bosnia"] = new[] { "bosnia", "bosnia herzegovina", "bosnia and herzegovina", "bosnie", "bosnie herzegovine" },
        ["serbia"] = new[] { "serbia", "serbie" },
        ["russia"] = new[] { "russia", "russie", "rusia" },
        ["slovakia"] = new[] { "slovakia", "slovaquie" },
        ["slovenia"] = new[] { "slovenia", "slovenie" },
        ["albania"] = new[] { "albania", "albanie" },
        ["nmacedonia"] = new[] { "nmacedonia", "north macedonia", "macedoine du nord" },
        ["georgia"] = new[] { "georgia", "georgie" },
        ["iceland"] = new[] { "iceland", "islande" },
        ["finland"] = new[] { "finland", "finlande" },
        ["cyprus"] = new[] { "cyprus", "chypre" },
        ["montenegro"] = new[] { "montenegro", "montenegro" },
        ["moldova"] = new[] { "moldova", "moldavie" },
        ["lithuania"] = new[] { "lithuania", "lituanie" },
        ["latvia"] = new[] { "latvia", "lettonie" },
        ["estonia"] = new[] { "estonia", "estonie" },
        ["belarus"] = new[] { "belarus", "bielorussie" },
        ["armenia"] = new[] { "armenia", "armenie" },
        ["azerbaijan"] = new[] { "azerbaijan", "azerbaidjan" },
        ["faroe"] = new[] { "faroe", "faroe islands", "iles feroe" },
        ["malta"] = new[] { "malta", "malte" },
        ["andorra"] = new[] { "andorra", "andorre" },
        ["sanmarino"] = new[] { "sanmarino", "san marino", "saint marin" },
        ["brazil"] = new[] { "brazil", "bresil", "brasil", "\u0627\u0644\u0628\u0631\u0627\u0632\u064a\u0644" },
        ["argentina"] = new[] { "argentina", "argentine", "\u0627\u0644\u0627\u0631\u062c\u0646\u062a\u064a\u0646" },
        ["chile"] = new[] { "chile", "chili" },
        ["colombia"] = new[] { "colombia", "colombie" },
        ["peru"] = new[] { "peru", "perou" },
        ["ecuador"] = new[] { "ecuador", "equateur" },
        ["bolivia"] = new[] { "bolivia", "bolivie" },
        ["mexico"] = new[] { "mexico", "mexique" },
        ["usa"] = new[] { "usa", "united states", "etats unis", "estados unidos", "usmnt" },
        ["jamaica"] = new[] { "jamaica", "jamaique" },
        ["haiti"] = new[] { "haiti", "haiti" },
        ["elsalvador"] = new[] { "elsalvador", "el salvador", "salvador" },
        ["trinidad"] = new[] { "trinidad", "trinidad and tobago", "trinite et tobago" },
        ["costarica"] = new[] { "costarica", "costa rica" },
        ["saudiarabia"] = new[] { "saudiarabia", "saudi arabia", "arabie saoudite", "arabia saudita", "\u0627\u0644\u0633\u0639\u0648\u062f\u064a\u0629" },
        ["qatar"] = new[] { "qatar", "\u0642\u0637\u0631" },
        ["uae"] = new[] { "uae", "united arab emirates", "emirats arabes unis", "eau", "\u0627\u0644\u0627\u0645\u0627\u0631\u0627\u062a" },
        ["jordan"] = new[] { "jordan", "jordanie", "\u0627\u0644\u0627\u0631\u062f\u0646" },
        ["iraq"] = new[] { "iraq", "irak", "\u0627\u0644\u0639\u0631\u0627\u0642" },
        ["syria"] = new[] { "syria", "syrie", "\u0633\u0648\u0631\u064a\u0627" },
        ["lebanon"] = new[] { "lebanon", "liban", "\u0644\u0628\u0646\u0627\u0646" },
        ["oman"] = new[] { "oman", "\u0639\u0645\u0627\u0646" },
        ["palestine"] = new[] { "palestine", "\u0641\u0644\u0633\u0637\u064a\u0646" },
        ["bahrain"] = new[] { "bahrain", "bahrein", "\u0627\u0644\u0628\u062d\u0631\u064a\u0646" },
        ["kuwait"] = new[] { "kuwait", "koweit", "\u0627\u0644\u0643\u0648\u064a\u062a" },
        ["yemen"] = new[] { "yemen", "\u0627\u0644\u064a\u0645\u0646" },
        ["japan"] = new[] { "japan", "japon", "\u0627\u0644\u064a\u0627\u0628\u0627\u0646" },
        ["skorea"] = new[] { "skorea", "south korea", "korea republic", "coree du sud", "corea del sur" },
        ["nkorea"] = new[] { "nkorea", "north korea", "korea dpr", "coree du nord" },
        ["china"] = new[] { "china", "chine", "china pr" },
        ["australia"] = new[] { "australia", "australie" },
        ["nzealand"] = new[] { "nzealand", "new zealand", "nouvelle zelande" },
        ["india"] = new[] { "india", "inde" },
        ["indonesia"] = new[] { "indonesia", "indonesie" },
        ["thailand"] = new[] { "thailand", "thailande" },
        ["malaysia"] = new[] { "malaysia", "malaisie" },
        ["singapore"] = new[] { "singapore", "singapour" },
        ["uzbekistan"] = new[] { "uzbekistan", "ouzbekistan" },
    };

    private static readonly (string Key, string[] Phrases)[] CompSrc =
    {
        ("caf-cl", new[] { "caf champions league", "ligue des champions caf", "\u062f\u0648\u0631\u064a \u0627\u0628\u0637\u0627\u0644 \u0627\u0641\u0631\u064a\u0642\u064a\u0627" }),
        ("ucl", new[] { "champions league", "ligue des champions", "ucl", "ldc", "liga de campeones", "\u062f\u0648\u0631\u064a \u0627\u0628\u0637\u0627\u0644" }),
        ("uel", new[] { "europa league", "ligue europa", "uel" }),
        ("uecl", new[] { "conference league" }),
        ("ligue1", new[] { "ligue 1" }),
        ("ligue2", new[] { "ligue 2" }),
        ("epl", new[] { "premier league", "epl" }),
        ("ligaportugal", new[] { "liga portugal", "primeira liga" }),
        ("ligamx", new[] { "liga mx", "futbol mexicano" }),
        ("laliga", new[] { "la liga", "laliga", "primera division", "liga" }),
        ("seriea", new[] { "serie a" }),
        ("bundesliga", new[] { "bundesliga" }),
        ("botola", new[] { "botola" }),
        ("worldcup", new[] { "coupe du monde", "world cup", "copa del mundo", "\u0643\u0627\u0633 \u0627\u0644\u0639\u0627\u0644\u0645" }),
        ("afcon", new[] { "afcon", "africa cup", "coupe d afrique" }),
        ("facup", new[] { "fa cup" }),
        ("coupedefrance", new[] { "coupe de france" }),
        ("copadelrey", new[] { "copa del rey" }),
        ("carabao", new[] { "carabao cup", "efl cup" }),
        ("nba", new[] { "nba" }),
        ("wnba", new[] { "wnba" }),
        ("nfl", new[] { "nfl" }),
        ("nhl", new[] { "nhl" }),
        ("mlb", new[] { "mlb" }),
        ("mls", new[] { "mls" }),
        ("ufc", new[] { "ufc" }),
        ("f1", new[] { "formula 1", "formule 1", "formula one", "f1" }),
        ("motogp", new[] { "motogp", "moto gp" }),
    };

    private static readonly Dictionary<string, string> Aliases = BuildAliases();
    private static readonly (string Key, string[] PaddedPhrases)[] Competitions = CompSrc
        .Select(c => (c.Key, c.Phrases.Select(p => " " + SportDetector.Fold(p) + " ").ToArray()))
        .ToArray();

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string Title, ParsedEvent Event)>> CacheMap = new(256, StringComparer.Ordinal);
    private static readonly LinkedList<(string Title, ParsedEvent Event)> CacheLru = new();

    /// <summary>
    /// Gets the current number of entries in the parse LRU cache (capped at 4,096).
    /// </summary>
    public static int CacheCount
    {
        get
        {
            lock (CacheLock)
            {
                return CacheMap.Count;
            }
        }
    }

    private static Dictionary<string, string> BuildAliases()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (canon, variants) in CountrySrc)
        {
            foreach (var v in variants)
            {
                map[TeamNorm(v)] = canon;
            }
        }

        foreach (var (canon, variants) in AliasSrc)
        {
            foreach (var v in variants)
            {
                map[TeamNorm(v)] = canon;
            }
        }

        return map;
    }

    private static IReadOnlyList<string> Words(string folded) => SportDetector.Tokens(folded);

    private static string TeamNorm(string raw)
    {
        var w = Words(SportDetector.Fold(raw))
            .Select(t => Synonym.TryGetValue(t, out var s) ? s : t)
            .ToList();
        if (w.Count >= 2 && w[0] == "man")
        {
            w[0] = "manchester";
        }

        var kept = w.Where(t => t.Length > 0 && !Noise.Contains(t)).ToList();
        return string.Join(" ", kept.Count > 0 ? kept : w);
    }

    /// <summary>
    /// Canonicalizes a team name (resolving aliases and stripping club status noise and accents).
    /// </summary>
    public static string CanonTeam(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var norm = TeamNorm(raw);
        return Aliases.TryGetValue(norm, out var canon) ? canon : norm;
    }

    /// <summary>
    /// Extracts the stable competition key for a title/header, or <c>null</c>.
    /// </summary>
    public static string? CompetitionOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var padded = " " + string.Join(" ", Words(SportDetector.Fold(text))) + " ";
        foreach (var (key, phrases) in Competitions)
        {
            foreach (var p in phrases)
            {
                if (padded.Contains(p, StringComparison.Ordinal))
                {
                    return key;
                }
            }
        }

        return null;
    }

    private static bool IsTeamLikeSide(string side)
    {
        if (string.IsNullOrWhiteSpace(side))
        {
            return false;
        }

        if (SportDetector.IsTeamLike(side))
        {
            return true;
        }

        var norm = TeamNorm(side);
        return norm.Length > 0 && Aliases.ContainsKey(norm);
    }

    private static (string Left, string Right)? TrySplitAtSeparator(string text)
    {
        foreach (Match m in SepAt.Matches(text))
        {
            var left = text[..m.Index].Trim();
            var right = text[(m.Index + m.Length)..].Trim();
            if (IsTeamLikeSide(left) && IsTeamLikeSide(right))
            {
                return (left, right);
            }
        }

        return null;
    }

    private static (string Left, string Right)? TrySplitDashSeparator(string text)
    {
        foreach (Match m in SepDash.Matches(text))
        {
            var left = text[..m.Index].Trim();
            var right = text[(m.Index + m.Length)..].Trim();
            if (IsTeamLikeSide(left) && IsTeamLikeSide(right))
            {
                return (left, right);
            }
        }

        return null;
    }

    /// <summary>
    /// Picks the line of a multi-line guide title that names the matchup, so a competition line above it
    /// ("Primeira Liga Soccer\nRio Ave FC vs. Benfica") does not end up in a team name.
    /// </summary>
    /// <param name="title">The title.</param>
    /// <returns>The matchup line, or <paramref name="title"/> when it has one line or no line names a matchup.</returns>
    internal static string MatchupLine(string title)
    {
        if (title.AsSpan().IndexOfAny('\r', '\n') < 0)
        {
            return title;
        }

        var lines = title.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.FirstOrDefault(line => SepStrong.IsMatch(line))
            ?? lines.FirstOrDefault(HasMatchSeparator)
            ?? title;
    }

    private static bool HasMatchSeparator(string text) =>
        SepStrong.IsMatch(text) || TrySplitAtSeparator(text) is not null || TrySplitDashSeparator(text) is not null;

    /// <summary>
    /// Parses a programme title into a normalized <see cref="ParsedEvent"/> (cached in a 4,096-entry LRU).
    /// </summary>
    public static ParsedEvent Parse(string? title)
    {
        var key = title ?? string.Empty;
        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(key, out var node))
            {
                CacheLru.Remove(node);
                CacheLru.AddFirst(node);
                return node.Value.Event;
            }
        }

        var parsed = ParseUncached(key);

        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(key, out var existing))
            {
                CacheLru.Remove(existing);
                CacheLru.AddFirst(existing);
                return existing.Value.Event;
            }

            if (CacheMap.Count >= MaxCacheEntries && CacheLru.Last is { } oldest)
            {
                CacheMap.Remove(oldest.Value.Title);
                CacheLru.RemoveLast();
            }

            var added = CacheLru.AddFirst((key, parsed));
            CacheMap[key] = added;
        }

        return parsed;
    }

    private static ParsedEvent ParseUncached(string title)
    {
        var s = Brackets.Replace(MatchupLine(title), " ").Trim();
        s = LivePrefix.Replace(s, string.Empty);

        string prev;
        do
        {
            prev = s;
            s = Trailing.Replace(s, string.Empty).Trim();
        }
        while (!string.Equals(s, prev, StringComparison.Ordinal));

        string? comp = null;
        for (var pass = 0; pass < 2; pass++)
        {
            var i = s.IndexOfAny(new[] { ':', '|' });
            if (i is >= 2 and <= 40)
            {
                var head = s[..i];
                var tail = s[(i + 1)..].Trim();
                if (!HasMatchSeparator(head) && HasMatchSeparator(tail))
                {
                    comp ??= CompetitionOf(head);
                    s = tail;
                }
            }
        }

        var parts = SepStrong.Split(s).Select(p => p.Trim()).ToList();
        if (parts.Count == 1)
        {
            if (TrySplitAtSeparator(s) is var split && split is not null)
            {
                var left = StripDashCompetitionPrefix(split.Value.Left, ref comp);
                parts = new List<string> { left, split.Value.Right };
            }
            else
            {
                var dashParts = SepDash.Split(s).Select(p => p.Trim()).ToList();
                if (dashParts.Count >= 3 && CompetitionOf(dashParts[0]) is not null)
                {
                    comp ??= CompetitionOf(dashParts[0]);
                    dashParts = dashParts.Skip(1).ToList();
                }

                if (dashParts.Count == 3 && IsSuffix(dashParts[2]))
                {
                    dashParts = dashParts.Take(2).ToList();
                }

                if (dashParts.Count == 2 && IsTeamLikeSide(dashParts[0]) && IsTeamLikeSide(dashParts[1]))
                {
                    parts = dashParts;
                }
            }
        }
        else if (parts.Count >= 3 && CompetitionOf(parts[0]) is not null)
        {
            comp ??= CompetitionOf(parts[0]);
            parts = parts.Skip(1).ToList();
        }
        else if (parts.Count == 2 && CompetitionOf(parts[0]) is not null)
        {
            if (TrySplitAtSeparator(parts[1]) is var atSub && atSub is not null)
            {
                comp ??= CompetitionOf(parts[0]);
                parts = new List<string> { atSub.Value.Left, atSub.Value.Right };
            }
            else
            {
                var dashSub = SepDash.Split(parts[1]).Select(p => p.Trim()).ToList();
                if (dashSub.Count == 2 && IsTeamLikeSide(dashSub[0]) && IsTeamLikeSide(dashSub[1]))
                {
                    comp ??= CompetitionOf(parts[0]);
                    parts = dashSub;
                }
            }
        }
        else if (parts.Count == 2)
        {
            parts[0] = StripDashCompetitionPrefix(parts[0], ref comp);
        }

        if (parts.Count == 3 && IsSuffix(parts[2]))
        {
            parts = parts.Take(2).ToList();
        }

        if (parts.Count == 2)
        {
            var a = CanonTeam(parts[0]);
            var b = CanonTeam(parts[1]);
            if (a.Length > 0 && b.Length > 0 && !string.Equals(a, b, StringComparison.Ordinal))
            {
                var pair = string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";
                return new ParsedEvent(comp, pair, true);
            }
        }

        var plain = string.Join(" ", Words(SportDetector.Fold(s)).Where(w => !QualityWords.Contains(w)));
        return new ParsedEvent(comp, $"t:{plain}", false);
    }

    private static string StripDashCompetitionPrefix(string segment, ref string? comp)
    {
        var dashMatch = SepDash.Match(segment);
        if (!dashMatch.Success)
        {
            return segment;
        }

        var head = segment[..dashMatch.Index].Trim();
        var tail = segment[(dashMatch.Index + dashMatch.Length)..].Trim();
        if (tail.Length > 0 && CompetitionOf(head) is { } found)
        {
            comp ??= found;
            return tail;
        }

        return segment;
    }

    /// <summary>
    /// Gets whether a segment following a second separator is a category/competition suffix rather than a team.
    /// </summary>
    public static bool IsSuffix(string part)
    {
        var trimmed = part.Trim();
        return Suffix.IsMatch(trimmed) || CompetitionOf(trimmed) is not null;
    }

    /// <summary>
    /// Determines whether two parsed events with millisecond start timestamps describe the same broadcast event.
    /// </summary>
    public static bool SameEvent(ParsedEvent a, long aStartMs, ParsedEvent b, long bStartMs)
    {
        if (!string.Equals(a.Key, b.Key, StringComparison.Ordinal) || a.Key == "t:")
        {
            return false;
        }

        if (a.Competition is not null && b.Competition is not null && !string.Equals(a.Competition, b.Competition, StringComparison.Ordinal))
        {
            return false;
        }

        var tol = a.IsMatch ? MatchToleranceMs : OtherToleranceMs;
        return Math.Abs(aStartMs - bStartMs) <= tol;
    }

    /// <summary>
    /// Determines whether two parsed events with UTC start timestamps describe the same broadcast event.
    /// </summary>
    public static bool SameEvent(ParsedEvent a, DateTime aStartUtc, ParsedEvent b, DateTime bStartUtc)
    {
        if (!string.Equals(a.Key, b.Key, StringComparison.Ordinal) || a.Key == "t:")
        {
            return false;
        }

        if (a.Competition is not null && b.Competition is not null && !string.Equals(a.Competition, b.Competition, StringComparison.Ordinal))
        {
            return false;
        }

        var tol = a.IsMatch ? MatchTolerance : OtherTolerance;
        return (aStartUtc - bStartUtc).Duration() <= tol;
    }

    /// <summary>
    /// Groups entries by event (each group ordered by ascending start time); singleton groups are preserved.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<SportEntry>> Groups(IEnumerable<SportEntry> entries)
    {
        var byKey = new Dictionary<string, List<(ParsedEvent Parsed, SportEntry Entry)>>(StringComparer.Ordinal);
        var keyOrder = new List<string>();

        foreach (var e in entries)
        {
            var p = Parse(e.Prog.Title);
            if (!byKey.TryGetValue(p.Key, out var bucket))
            {
                bucket = new List<(ParsedEvent, SportEntry)>();
                byKey[p.Key] = bucket;
                keyOrder.Add(p.Key);
            }

            bucket.Add((p, e));
        }

        var output = new List<IReadOnlyList<SportEntry>>();
        foreach (var key in keyOrder)
        {
            var clusters = new List<List<(ParsedEvent Parsed, SportEntry Entry)>>();
            foreach (var item in byKey[key].OrderBy(x => x.Entry.Prog.StartMs))
            {
                var home = clusters.FirstOrDefault(c =>
                    SameEvent(c[0].Parsed, c[0].Entry.Prog.StartMs, item.Parsed, item.Entry.Prog.StartMs));
                if (home is not null)
                {
                    home.Add(item);
                }
                else
                {
                    clusters.Add(new List<(ParsedEvent, SportEntry)> { item });
                }
            }

            foreach (var cluster in clusters)
            {
                output.Add(cluster.Select(x => x.Entry).ToList());
            }
        }

        return output;
    }

    /// <summary>
    /// Orders entries by quality, sports-channel flag, known channel number, channel title and id, one per channel.
    /// </summary>
    public static IReadOnlyList<SportEntry> OrderChannels(IEnumerable<SportEntry> entries) =>
        entries
            .OrderByDescending(e => e.Channel.Quality)
            .ThenByDescending(e => e.SportChannel)
            .ThenBy(e => e.Channel.Num == 0)
            .ThenBy(e => e.Channel.Num)
            .ThenBy(e => e.Channel.Title, StringComparer.Ordinal)
            .ThenBy(e => e.Channel.Id)
            .DistinctBy(e => e.Channel.Id)
            .ToList();

    private static IReadOnlyList<SportEntry> Others(IEnumerable<SportEntry> group, SportEntry self) =>
        OrderChannels(group.Where(e => e.Channel.Id != self.Channel.Id));

    /// <summary>
    /// Composite lookup key for <see cref="AlsoOnMap"/>.
    /// </summary>
    public static (long ChannelId, long StartMs) EntryKey(SportEntry e) => (e.Channel.Id, e.Prog.StartMs);

    /// <summary>
    /// Maps each entry that airs on multiple channels to the sorted list of other channels carrying the same event.
    /// </summary>
    public static IReadOnlyDictionary<(long ChannelId, long StartMs), IReadOnlyList<SportEntry>> AlsoOnMap(IEnumerable<SportEntry> entries)
    {
        var map = new Dictionary<(long ChannelId, long StartMs), IReadOnlyList<SportEntry>>();
        foreach (var group in Groups(entries))
        {
            if (group.Count < 2)
            {
                continue;
            }

            foreach (var e in group)
            {
                var others = Others(group, e);
                if (others.Count > 0)
                {
                    map[EntryKey(e)] = others;
                }
            }
        }

        return map;
    }

    /// <summary>
    /// Returns the other channels carrying the same event as <paramref name="entry"/>.
    /// </summary>
    public static IReadOnlyList<SportEntry> AlsoOn(SportEntry entry, IEnumerable<SportEntry> entries)
    {
        var p = Parse(entry.Prog.Title);
        var same = entries.Where(it =>
            ReferenceEquals(it, entry)
            || SameEvent(p, entry.Prog.StartMs, Parse(it.Prog.Title), it.Prog.StartMs));
        return Others(same, entry);
    }

    /// <summary>
    /// Keeps the first entry per event while preserving input order.
    /// </summary>
    public static IReadOnlyList<SportEntry> Collapse(IEnumerable<SportEntry> entries)
    {
        var kept = new Dictionary<string, List<(ParsedEvent Parsed, SportEntry Entry)>>(StringComparer.Ordinal);
        var output = new List<SportEntry>();
        foreach (var e in entries)
        {
            var p = Parse(e.Prog.Title);
            if (!kept.TryGetValue(p.Key, out var same))
            {
                same = new List<(ParsedEvent, SportEntry)>();
                kept[p.Key] = same;
            }

            if (!same.Any(k => SameEvent(k.Parsed, k.Entry.Prog.StartMs, p, e.Prog.StartMs)))
            {
                same.Add((p, e));
                output.Add(e);
            }
        }

        return output;
    }

    /// <summary>
    /// Formats a channel's "quality · language" badge label.
    /// </summary>
    public static string BadgesOf(SportChannel c)
    {
        var q = c.Quality switch
        {
            4 => "4K",
            3 => "FHD",
            2 => "HD",
            1 => "SD",
            _ => string.Empty,
        };

        var trimmedLang = c.Lang.Trim();
        var lang = (trimmedLang.Length > 0 ? trimmedLang : (c.Country ?? string.Empty)).ToUpperInvariant();
        return string.Join(" \u00b7 ", new[] { q, lang }.Where(x => x.Length > 0));
    }
}
