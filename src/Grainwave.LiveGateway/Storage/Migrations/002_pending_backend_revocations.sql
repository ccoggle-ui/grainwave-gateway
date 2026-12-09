-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE IF NOT EXISTS pending_backend_revocations (
    silo_user_id         TEXT NOT NULL,
    backend_id           TEXT NOT NULL,
    dispatcharr_user_id  INTEGER NOT NULL,
    dispatcharr_username TEXT NULL,
    created_at           TEXT NOT NULL,
    updated_at           TEXT NOT NULL,
    PRIMARY KEY (silo_user_id, backend_id)
);

CREATE INDEX IF NOT EXISTS idx_pending_backend_revocations_user
    ON pending_backend_revocations(silo_user_id);
