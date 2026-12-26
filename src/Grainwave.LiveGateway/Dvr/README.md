# Gateway DVR

## Dispatcharr v0.34.1 Recordings API (Verified from Upstream Source)

Verified against `Dispatcharr/Dispatcharr` tag `v0.34.1`:
- `apps/channels/api_urls.py`
- `apps/channels/api_views.py` (`RecordingViewSet`, `RECORDING_PLAYBACK_AUTHENTICATORS`)
- `apps/channels/models.py` (`Recording`)
- `apps/channels/serializers.py` (`RecordingSerializer`)
- `apps/channels/dvr_access.py`

### Routes (mounted under `/api/channels/`)

| Method & Path | Purpose | Notes |
| --- | --- | --- |
| `GET /api/channels/recordings/` | List recordings | DRF `ModelViewSet`; may return a JSON array or DRF paginated `{results, next}`. |
| `POST /api/channels/recordings/` | Create/schedule a recording | Returns `201 Created` with serialized `Recording`. |
| `GET /api/channels/recordings/{id}/` | Retrieve one recording | Returns `404` if missing. |
| `PATCH /api/channels/recordings/{id}/` | Update recording times | Always send both `start_time` and `end_time` and omit `custom_properties` (`RecordingSerializer.validate` reads `data["start_time"]`, and sending `custom_properties` reapplies global offsets or drops fields). Reschedules a scheduled recording. |
| `POST /api/channels/recordings/{id}/stop/` | Stop an active recording and keep capture | Returns `200` (`{"success": true, "status": "stopped"}`), or `409` if already `completed`, `interrupted`, or `failed`. Sets `custom_properties.status = "stopped"` and `custom_properties.stopped_at`. |
| `DELETE /api/channels/recordings/{id}/` | Delete recording + files | Deletes DB row synchronously, stops active DVR client and removes files in background. Returns `204`. |
| `GET /api/channels/recordings/{id}/file/` | Stream completed file | Supports HTTP `Range` (`206` with `Content-Range`, `Content-Length`, `Accept-Ranges: bytes`). Returns `302` to `/api/channels/recordings/{id}/hls/index.m3u8` while recording is still in progress or the file is not yet ready. |
| `GET /api/channels/recordings/{id}/hls/{seg_path}` | In-progress HLS playlist & segments | For `.m3u8`: returns `application/x-mpegURL` with non-comment lines rewritten to absolute backend URLs (`/api/channels/recordings/{id}/hls/{seg}`). Returns `302` to `/api/channels/recordings/{id}/file/` once the HLS directory is gone and the completed file exists. For `.ts`: returns `video/mp2t` and refreshes Redis viewer heartbeat `dvr:hls_viewer:{pk}` (TTL 20 s). |

### Model & Serializer Fields

- `Recording` model (`apps/channels/models.py:1460-1470`):
  - `id` (integer PK)
  - `channel` (integer FK to `Channel`)
  - `start_time` (ISO-8601 datetime)
  - `end_time` (ISO-8601 datetime)
  - `task_id` (read-only string or null)
  - `custom_properties` (JSON object, nullable)
- `RecordingSerializer` (`apps/channels/serializers.py:849-948`):
  - `fields = "__all__"`, `read_only_fields = ["task_id"]`.
  - Strips server-owned `custom_properties` keys on write: `file_path`, `_hls_dir`, `file_name`, `file_url`, `output_file_url`.
  - If `custom_properties.program` is a JSON object, Dispatcharr applies global `dvr_pre_offset_minutes` and `dvr_post_offset_minutes`.
  - Rejects `end_time < now` and `end_time <= start_time` with `400`; clamps `start_time < now` to `now`.

### Authentication & Permissions

- `RECORDING_PLAYBACK_AUTHENTICATORS = [JWTAuthentication, ApiKeyAuthentication, QueryParamJWTAuthentication]` (`apps/channels/api_views.py:3669-3673`). All recording endpoints including `file/` and `hls/` accept `X-API-Key`.
- Provisioned `grainwave_*` users are created with `custom_properties.dvr_access = "none"` (`apps/channels/dvr_access.py`). Admins always receive `dvr_access = "manage"` and unscoped access.
- Therefore, all gateway DVR calls to Dispatcharr use the backend admin API key (`adminApiKeyFile`), never per-user keys. Per-user ownership and isolation are enforced by the gateway's SQLite `recordings_owner` table.

### Series / Recurring Rules (Not Exposed)

- Dispatcharr's `recurring-rules/` and `series-rules/` endpoints are admin-only and are **not** exposed to users by the gateway.

## Playback Counting & Segment Caps

- **Stream slots**: Completed recording file transfers (`/rec/{token}`) and in-progress DVR HLS sessions (`/rec/{token}/index.m3u8`) each hold one stream slot, counted against the user limit, optional group limit, and `GRAINWAVE_MAX_STREAMS` (in that order).
- **Idle release**: A DVR HLS session holds one slot per session token until it goes about 45 seconds without a playlist or segment request (`RecordingRelay.HlsIdleSeconds`, matching `HlsRelay.IdleSeconds = 45`, swept every 10 seconds), expires, or is cancelled.
- **Redirects stay counted**: When Dispatcharr responds to `/hls/index.m3u8` with a `302` to `/file/`, the relay checks that the target stays on the same backend origin and recording path and follows it server-side. The first request to observe the transition claims and detaches the HLS session's slot so the idle sweeper cannot drop it mid-download and frees it immediately when the transfer ends; concurrent requests on the same token acquire their own slot. A `302` from `/file/` to `/hls/index.m3u8` adopts the active slot into the DVR HLS session table.
- **Segment caps**: Short-lived DVR HLS segment fetches (`/rec/{token}/seg/{segment}`) do not take extra stream slots. They use separate concurrent-segment caps while reusing `StreamRegistration` for revocation and cancellation:
  - Per user: `max(4, streamLimit * 4)`
  - Per group (when grouped): `max(4, groupLimit * 4)`
  - Global: `max(16, GRAINWAVE_MAX_STREAMS * 4)`
- **Ending a session**: `DELETE` on either playlist URL cancels the session's transfers and frees its slot. The token cannot reopen that session; request playback again.
- **Capture stays uncounted**: Background recordings captured by Dispatcharr are intentionally excluded from stream and group limits; only client playback consumes slots.

## AAC Playback (`dvr_aac`)

`POST /api/v1/recordings/{id}/play?variant=aac` returns URLs whose audio ffmpeg re-encodes to stereo AAC-LC. Video is copied. An unknown `variant` is a `400`.

| Route | Output |
| --- | --- |
| `GET /rec/{token}/aac?start={seconds}` | Completed recording as fragmented MP4. No `Range` support; seek with `start` (`0` to 24 hours). |
| `GET /rec/{token}/aac/index.m3u8` | In-progress playlist pointing at the segment route below. |
| `GET /rec/{token}/aac/seg/{segment}` | One `.ts` segment, transcoded on its original timestamps. Other assets pass through. |

- **Slots**: Each file transfer and each AAC HLS session holds one stream slot and one `GRAINWAVE_MAX_AUDIO_TRANSCODES` slot. Source and AAC HLS sessions of one token are separate. With the audio cap at `0`, AAC routes answer `429`; there is no fallback to the source.
- **Segment transcodes**: One AAC HLS session runs at most two segment transcodes at once (`RecordingRelay.MaxSegmentTranscodesPerSession`). Further segment requests wait their turn.
- **Switching**: `/aac` answers `409 recording_in_progress` while Dispatcharr still serves HLS, and the AAC playlist answers `409 recording_completed` once only the file is left. Both free their slot before answering, so the client can request playback again right away.
- **Credentials**: ffmpeg never sees the backend URL or API key. Files reach it through a per-request proxy on `127.0.0.1` with a random path, segments through standard input, and its environment is an allowlist.
- **Failures**: Nothing is sent until ffmpeg produces output, so a failed start is a `502` (`503` if ffmpeg is missing). A failure after that breaks the connection.

## Padding & Stop (`dvr.padding`, `dvr.stop`)

- **Padding (`dvr.padding`)**: `POST /api/v1/recordings` accepts optional `padStartMinutes` and `padEndMinutes` (`0`–`60`, defaulting to `0`). `recordings_owner` stores the programme window and requested padding; `RecordingDto` returns programme times in `start`/`end` (falling back to Dispatcharr times on older rows), actual capture times in `recordStart`/`recordEnd`, and an optional create-only `notice` (`starts_late` or `padding_shortened`).
- **Clash trimming**: Overlapping programme windows return `409 recording_conflict`. Padding-only overlaps on the same channel are allowed unchanged. On different channels, padding is trimmed (moving scheduled neighbours more than 60 seconds from starting via `PATCH` after creating the new recording); a failed neighbour `PATCH` logs a warning and still answers `201`. The maximum duration check applies to the padded window before trimming.
- **Stop and keep (`dvr.stop`)**: `POST /api/v1/recordings/{id}/stop` stops an in-progress recording via Dispatcharr's `stop/` action and returns `200` with the updated `RecordingDto` (`status: "stopped"`, with `recordEnd` clamped to `custom_properties.stopped_at` when earlier). Calling it again on a stopped recording is `200`; scheduled, completed, or failed recordings return `409 recording_not_active`; non-owners get `404`. Active playback streams are left running.
