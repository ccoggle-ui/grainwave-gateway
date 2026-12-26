-- SPDX-License-Identifier: AGPL-3.0-or-later

ALTER TABLE recordings_owner
    ADD COLUMN programme_start TEXT NULL;

ALTER TABLE recordings_owner
    ADD COLUMN programme_end TEXT NULL;

ALTER TABLE recordings_owner
    ADD COLUMN pad_start_minutes INTEGER NULL;

ALTER TABLE recordings_owner
    ADD COLUMN pad_end_minutes INTEGER NULL;
