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
- **Capture stays uncounted**: Background recordings captured by Dispatcharr are intentionally excluded from stream and group limits; only client playback consumes slots.
