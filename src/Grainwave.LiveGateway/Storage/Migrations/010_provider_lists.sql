-- SPDX-License-Identifier: AGPL-3.0-or-later

ALTER TABLE users
    ADD COLUMN provider_list TEXT NULL;

-- The effective list last pushed to Dispatcharr: NULL = the backend's default profile, '?' = unknown.
ALTER TABLE users
    ADD COLUMN synced_provider_list TEXT NULL;

ALTER TABLE stream_groups
    ADD COLUMN provider_list TEXT NULL;

ALTER TABLE recordings_owner
    ADD COLUMN source_channel_id INTEGER NULL;

CREATE TABLE IF NOT EXISTS provider_copies (
    backend_id        TEXT NOT NULL,
    source_channel_id INTEGER NOT NULL,
    stream_key        TEXT NOT NULL,
    copy_channel_id   INTEGER NOT NULL,
    state             TEXT NOT NULL CHECK (state IN ('active', 'retired')),
    updated_at        TEXT NOT NULL,
    PRIMARY KEY (backend_id, source_channel_id, stream_key),
    UNIQUE (backend_id, copy_channel_id)
);

CREATE INDEX IF NOT EXISTS idx_provider_copies_backend_state
    ON provider_copies(backend_id, state);
