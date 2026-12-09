-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE IF NOT EXISTS users (
    silo_user_id         TEXT PRIMARY KEY,
    username             TEXT NOT NULL DEFAULT '',
    enabled              INTEGER NOT NULL DEFAULT 0,
    backend_id           TEXT NOT NULL DEFAULT '',
    dispatcharr_user_id  INTEGER NULL,
    dispatcharr_username TEXT NULL,
    api_key_enc          BLOB NULL,
    xc_password_enc      BLOB NULL,
    stream_limit         INTEGER NOT NULL DEFAULT 1,
    revocation_epoch     INTEGER NOT NULL DEFAULT 0,
    created_at           TEXT NOT NULL,
    updated_at           TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS favorites (
    silo_user_id TEXT NOT NULL,
    channel_id   TEXT NOT NULL,
    position     INTEGER NOT NULL,
    PRIMARY KEY (silo_user_id, channel_id),
    FOREIGN KEY (silo_user_id) REFERENCES users(silo_user_id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_favorites_user_position
    ON favorites(silo_user_id, position);

CREATE TABLE IF NOT EXISTS channel_order (
    silo_user_id TEXT NOT NULL,
    channel_id   TEXT NOT NULL,
    position     INTEGER NOT NULL,
    PRIMARY KEY (silo_user_id, channel_id),
    FOREIGN KEY (silo_user_id) REFERENCES users(silo_user_id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_channel_order_user_position
    ON channel_order(silo_user_id, position);

CREATE TABLE IF NOT EXISTS follows (
    silo_user_id TEXT NOT NULL,
    team_key     TEXT NOT NULL,
    league       TEXT NOT NULL,
    PRIMARY KEY (silo_user_id, team_key, league),
    FOREIGN KEY (silo_user_id) REFERENCES users(silo_user_id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS reminders (
    silo_user_id TEXT NOT NULL,
    kind         TEXT NOT NULL,
    ref_id       TEXT NOT NULL,
    channel_id   TEXT NOT NULL,
    start_utc    TEXT NOT NULL,
    title        TEXT NOT NULL,
    PRIMARY KEY (silo_user_id, kind, ref_id),
    FOREIGN KEY (silo_user_id) REFERENCES users(silo_user_id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_reminders_user_start
    ON reminders(silo_user_id, start_utc);

CREATE TABLE IF NOT EXISTS recordings_owner (
    dispatcharr_recording_id TEXT PRIMARY KEY,
    backend_id               TEXT NOT NULL,
    silo_user_id             TEXT NOT NULL,
    FOREIGN KEY (silo_user_id) REFERENCES users(silo_user_id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_recordings_owner_user
    ON recordings_owner(silo_user_id);

CREATE TABLE IF NOT EXISTS audit (
    id     INTEGER PRIMARY KEY AUTOINCREMENT,
    ts     TEXT NOT NULL,
    actor  TEXT NOT NULL,
    action TEXT NOT NULL,
    target TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_audit_id_desc
    ON audit(id DESC);
