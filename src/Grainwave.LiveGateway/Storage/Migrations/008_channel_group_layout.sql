-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE IF NOT EXISTS channel_group_layouts (
    backend_id        TEXT PRIMARY KEY,
    revision          INTEGER NOT NULL DEFAULT 0 CHECK (revision >= 0),
    next_synthetic_id INTEGER NOT NULL DEFAULT -1 CHECK (next_synthetic_id <= -1),
    document_json     TEXT NOT NULL,
    updated_at        TEXT NOT NULL
);
