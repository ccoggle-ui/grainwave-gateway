-- SPDX-License-Identifier: AGPL-3.0-or-later

CREATE TABLE pending_backend_revocations_new (
    silo_user_id         TEXT NOT NULL,
    backend_id           TEXT NOT NULL,
    dispatcharr_user_id  INTEGER NULL,
    dispatcharr_username TEXT NULL,
    created_at           TEXT NOT NULL,
    updated_at           TEXT NOT NULL,
    PRIMARY KEY (silo_user_id, backend_id)
);

INSERT INTO pending_backend_revocations_new (
    silo_user_id,
    backend_id,
    dispatcharr_user_id,
    dispatcharr_username,
    created_at,
    updated_at)
SELECT silo_user_id,
       backend_id,
       dispatcharr_user_id,
       dispatcharr_username,
       created_at,
       updated_at
FROM pending_backend_revocations;

DROP TABLE pending_backend_revocations;

ALTER TABLE pending_backend_revocations_new RENAME TO pending_backend_revocations;

CREATE INDEX IF NOT EXISTS idx_pending_backend_revocations_user
    ON pending_backend_revocations(silo_user_id);
