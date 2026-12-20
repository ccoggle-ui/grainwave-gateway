-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE IF NOT EXISTS stream_groups (
    id           TEXT PRIMARY KEY,
    name         TEXT NOT NULL UNIQUE COLLATE NOCASE,
    stream_limit INTEGER NOT NULL CHECK (stream_limit BETWEEN 1 AND 64),
    created_at   TEXT NOT NULL,
    updated_at   TEXT NOT NULL
);

ALTER TABLE users
    ADD COLUMN group_id TEXT NULL REFERENCES stream_groups(id) ON DELETE RESTRICT;

CREATE INDEX IF NOT EXISTS idx_users_group_id
    ON users(group_id);

CREATE TABLE IF NOT EXISTS gateway_settings (
    id                             INTEGER PRIMARY KEY CHECK (id = 1),
    auto_enable                    INTEGER NOT NULL DEFAULT 0,
    default_stream_limit           INTEGER NOT NULL DEFAULT 1 CHECK (default_stream_limit BETWEEN 1 AND 64),
    default_backend_id             TEXT NULL,
    default_group_id               TEXT NULL REFERENCES stream_groups(id) ON DELETE RESTRICT,
    auto_enable_after_silo_user_id INTEGER NOT NULL DEFAULT 0 CHECK (auto_enable_after_silo_user_id >= 0),
    updated_at                     TEXT NOT NULL
);

INSERT OR IGNORE INTO gateway_settings (
    id,
    auto_enable,
    default_stream_limit,
    default_backend_id,
    default_group_id,
    auto_enable_after_silo_user_id,
    updated_at)
VALUES (1, 0, 1, NULL, NULL, 0, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));

ALTER TABLE audit
    ADD COLUMN reported_actor TEXT NULL;
