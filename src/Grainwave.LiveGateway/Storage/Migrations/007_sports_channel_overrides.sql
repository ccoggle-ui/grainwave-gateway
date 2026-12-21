-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE IF NOT EXISTS sports_channel_overrides (
    backend_id TEXT PRIMARY KEY,
    revision   INTEGER NOT NULL DEFAULT 0,
    document   TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    updated_by TEXT NULL
);
