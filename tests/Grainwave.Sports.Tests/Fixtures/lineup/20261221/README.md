# Live TV lineup ground truth — 2026-12-21

Source: `lineup.json` in this directory, 2,393 channels from the live IPTV lineup captured 2026-12-21 (Eastern). `ground-truth.json` has one row per lineup channel in the same order, labelled by hand against the rules below.

## Kind counts

| kind | rows |
|---|---:|
| teamarr | 112 |
| team | 131 |
| matchup | 61 |
| network | 96 |
| none | 1,993 |
| **total** | **2,393** |

Team labels by group: `NBA TEAMS` 30/30, `NFL TEAMS` 32/32, `USA | NFL Teams 🏈` 37/39, `USA | NFL Teams Backup 🏈` 32/34.

## Labelling rules (first match wins)

0. **teamarr**: the group starts with `Live Sports`, the tvg-id starts with `teamarr-event-`, or the channel number is 7000-7999. `leagues` comes from the group suffix (NCAAM -> `ncaam`, NCAAW -> `ncaaw`, NCAAF -> `ncaaf`, La Liga -> `la-liga`).
1. Overrides: none.
2. **Placeholder**: names matching `SportPlaceholders` (`NO EVENT`, `NO GAME TODAY`, etc.) are `none`.
3. **network**: after dropping leading country tags (`[USA]`, `USA |`, ...), quality/resolution words (`HD`, `FHD`, `UHD`, `SD`, `4K`, `1080`, `RAW`, `BACKUP`) and punctuation other than `+`, the name equals a known national or regional sports network. League tokens are kept for this step, so `NFL Network`, `NBA TV`, `MLB Network`, `NHL Network`, `NFL RedZone` are networks. `+` is kept (`MSG+` is distinct from `MSG`). ABC, CBS, FOX, NBC and their local affiliates are never networks; streaming-only services (PursuitUP, Red Bull TV, WWE Network) and outdoor channels with no games (Hunt Channel, Sportsman Channel, World Fishing Network) are `none`. West time-shift feeds (`TNT WEST`, `TBS WEST`, `TRUTV WEST`, `USA NETWORK WEST`) map to the same slug as the main feed. `NFL REDZONE SUNDAY` maps to `nfl-redzone`. `SPORTSNET SOUTHWEST (ALTERNATE)` maps to `sportsnet-southwest-alternate`. `TEST 4K - TNT Sport Ultimate` is `none`.
4. **matchup**: the channel has league context and, after removing date/time fragments (and the `@` or `|` introducing them) and slot prefixes, the name has two sides joined by `vs`, `vs.`, `at` or `@`. `NCAAB` maps to `["ncaam","ncaaw"]`; `NCAAF` maps to `["ncaaf"]`. A group naming MEN's basketball narrows NCAAB to `["ncaam"]`, and a WOMEN's basketball group narrows it to `["ncaaw"]`. `linkExpected` is computed against `gateway-sports-schedule.json`: a dated name is `true` only for Dec 21 (Eastern) with a schedule game in the row's leagues containing both teams on Dec 21 America/New_York; an undated name is `true` only when exactly one Dec 21 game in the row's leagues contains both teams. Rows decided by hand because the schedule carries only team abbreviations are marked `(manual)` in `reason`.
5. **team** (pro leagues only: nfl, nba, wnba, nhl, mlb, mls): needs league context. Team names are ESPN `displayName` values. Inside a team group, exactly one team named by its nickname as whole words or by a location unique in the league is a `team`; multiple team nicknames are `none` (rows 1121, 1128); an ambiguous city alone would be `none` with reason `ambiguous` (none occurred in this capture). Row 1152 `NFL Teams: FOX Redskins (WBFF) Baltimore MD` maps through the alias Redskins -> Commanders to `Washington Commanders` (`reason` `alias Redskins->Commanders`).
6. Otherwise **none**.

`leagues` is empty when no league applies. For `teamarr` it is the group/name league suffix. For `matchup` it is the league context (`NCAAB` -> `ncaam` + `ncaaw`, narrowed by MEN's/WOMEN's group names). For `team` it is the single pro league. For `network` it is empty except league-specific networks (`nfl-network` and `nfl-redzone` -> `nfl`; `nba-tv` -> `nba`; `mlb-network` -> `mlb`; `nhl-network` -> `nhl`).

## Review fixes

1. Matchup rows 2097-2123 in `USA | NCAA MEN's BASKETBALL 🏀` use `leagues: ["ncaam"]`; the same group-context narrowing applies to any MEN's or WOMEN's basketball matchup group.
2. Row 1152 `NFL Teams: FOX Redskins (WBFF) Baltimore MD`: `team` is `Washington Commanders`, `leagues` `["nfl"]`, `reason` `alias Redskins->Commanders`.
3. Rows 643 (PursuitUP), 644 (Red Bull TV), 666 (WWE Network): `kind` `none`, `network` null, `leagues` `[]`, `reason` `streaming-only`.
4. Rows 607 (Hunt Channel), 651 (Sportsman Channel), 665 (World Fishing Network): `kind` `none`, `network` null, `leagues` `[]`, `reason` `outdoor channel, no games`.
5. Row 654: `network` `sportsnet-southwest-alternate`.
6. Every `network` row has `leagues: []`, except `nfl-network` and `nfl-redzone` `["nfl"]`, `nba-tv` `["nba"]`, `mlb-network` `["mlb"]`, `nhl-network` `["nhl"]`.
7. Every matchup row's `linkExpected` was recomputed from `gateway-sports-schedule.json` (Dec 21 America/New_York slate, both teams matched by nickname, short name or location words; abbreviated-only schedule rows decided by hand and marked `(manual)`).

## Network keys used

`acc-network`, `altitude-sports`, `altitude-sports-2`, `att-sportsnet-pittsburgh`, `bein-sports`, `bein-sports-4`, `bein-sports-5`, `bein-sports-6`, `bein-sports-7`, `bein-sports-8`, `bein-sports-espanol`, `bein-sports-la-liga`, `bein-sports-xtra`, `big-ten-network`, `big-ten-overflow-1`, `big-ten-overflow-2`, `big-ten-overflow-3`, `cbs-sports-network`, `espn`, `espn-deportes`, `espn2`, `espnews`, `espnu`, `fight-network`, `fox-deportes`, `fox-soccer-plus`, `fs1`, `fs2`, `golf-channel`, `marquee`, `masn`, `masn2`, `mavtv`, `mlb-network`, `monumental-sports-network`, `motorvision-tv`, `msg`, `msg-plus`, `msg-plus-2`, `msg2`, `msgsn`, `nba-tv`, `nbc-sports-bay-area`, `nbc-sports-bay-area-plus`, `nbc-sports-boston`, `nbc-sports-california`, `nbc-sports-california-plus`, `nbc-sports-chicago`, `nbc-sports-chicago-plus`, `nbc-sports-philadelphia`, `nbc-sports-philadelphia-plus`, `nbc-sports-washington`, `nbc-sports-washington-plus`, `nbcsn`, `nesn`, `nesn-plus`, `next-level-sports`, `nfl-network`, `nfl-redzone`, `nhl-network`, `pac-12-bay-area`, `pac-12-mountain`, `pac-12-network`, `pac-12-oregon`, `pac-12-washington`, `root-sports`, `sec-network`, `sny`, `space-city-home-network`, `space-city-home-network-alternate`, `spectrum-sportsnet-dodgers`, `spectrum-sportsnet-lakers`, `sportsnet-pittsburgh`, `sportsnet-southwest-alternate`, `stadium-1`, `tbs`, `tennis-channel`, `tnt`, `trutv`, `tudn`, `tvg`, `tvg2`, `usa-network`, `vsin`, `willow-cricket`, `willow-extra`, `yes`.
