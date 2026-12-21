-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE IF NOT EXISTS sports_teams (
    league             TEXT NOT NULL,
    espn_id            TEXT NOT NULL,
    display_name       TEXT NOT NULL,
    short_display_name TEXT NOT NULL,
    abbreviation       TEXT NOT NULL,
    location           TEXT NOT NULL,
    nickname           TEXT NOT NULL,
    color              TEXT NULL,
    alt_color          TEXT NULL,
    logo               TEXT NULL,
    fetched_at         TEXT NOT NULL,
    PRIMARY KEY (league, espn_id)
);

CREATE TABLE IF NOT EXISTS sports_team_catalog_state (
    id         INTEGER PRIMARY KEY CHECK (id = 1),
    revision   INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NULL
);

INSERT OR IGNORE INTO sports_team_catalog_state (id, revision, updated_at)
VALUES (1, 0, NULL);
