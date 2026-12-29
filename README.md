# Grainwave Live TV gateway

The gateway sits between the [Grainwave](https://github.com/ccoggle-ui/grainwave) apps and your servers. It checks each request against your Silo account, serves the guide and channels from Dispatcharr, relays streams and recordings, and runs the admin page. Clients never talk to Dispatcharr directly.

This guide covers running it with Docker Compose. The gateway is ASP.NET Core on .NET 10 and needs no config file, only environment variables.

## Before you start

- A Silo server the gateway can reach. Use the listener that serves `/api/v2`, not a media-server port.
- Dispatcharr 0.34 or newer, reachable from the Docker host.
- Docker with Compose.
- Optional: Teamarr, for sports event channels.

## Quick start

1. Create a Dispatcharr admin key for the gateway and save it to `/opt/grainwave-secrets/home-admin-api-key`. [Dispatcharr key](#dispatcharr-key) covers the user, the key and the file owner and mode.
2. Create `/opt/grainwave-secrets/backends.json` with one backend. Its `adminApiKeyFile` is `/secrets/home-admin-api-key`, the path the key has inside the container. Set `baseUrl` to your Dispatcharr API address. Set the owner to root, the group to 10001 and the mode to 640, as for the key file. [Backends file](#backends-file) explains each field.

   ```json
   [
     {
       "id": "home",
       "name": "Home",
       "baseUrl": "http://dispatcharr.lan:9191",
       "adminApiKeyFile": "/secrets/home-admin-api-key",
       "channelProfileId": 1
     }
   ]
   ```

3. Copy the example compose file and edit the `CHANGEME` values. The example already mounts `/opt/grainwave-secrets` at `/secrets` and sets `GRAINWAVE_BACKENDS_FILE` to `/secrets/backends.json`:

   ```sh
   cp compose.example.yaml compose.yaml
   ```

4. Start it:

   ```sh
   docker compose up -d
   ```

5. Check health through the public port. The path base is `/livetv` by default:

   ```sh
   curl http://127.0.0.1:8996/livetv/healthz
   ```

6. Open the admin page on the Docker host at `http://127.0.0.1:8997/admin`. Paste a Silo admin token, then enable the users who should get Live TV and pick their backend.

The compose example publishes the public API on port 8996 and the admin listener on `127.0.0.1:8997` only.

## Environment reference

Each variable is read from the environment at startup. A missing or invalid required value stops startup, and the error names the variable.

| Variable | Required | Default | Meaning |
|---|---|---|---|
| `GRAINWAVE_SILO_BASE_URL` | Yes | none | Base URL of the Silo server's `/api/v2` listener. Each request's token is checked there. Must be an absolute `http(s)` URL. |
| `GRAINWAVE_PATH_BASE` | No | `/livetv` | Prefix for the public API. Must start with `/`, must not be `/`, and cannot contain whitespace, a query or a fragment. |
| `GRAINWAVE_PUBLIC_URLS` | No | `http://0.0.0.0:8996` | Comma-separated listener URLs for the public API, health, info, source, guide, streams and recordings. |
| `GRAINWAVE_ADMIN_URLS` | No | `http://127.0.0.1:8997` | Comma-separated listener URLs for `/admin` and the admin API. Ports must differ from `GRAINWAVE_PUBLIC_URLS`. The default suits runs outside a container. The image sets `0.0.0.0`, and the host publish decides who can reach it. |
| `GRAINWAVE_LAN_BASE_URL` | No | unset | Base URL advertised to clients on your LAN in the info response. |
| `GRAINWAVE_STREAM_BASE_URL` | No | the request's base URL | Base URL written into the stream URLs that clients receive. Must be an absolute `http(s)` URL without a query. |
| `GRAINWAVE_DATA_DIR` | No | `data` (image: `/data`) | Persistent directory for `grainwave.db`, the logo cache, sports state, and the default key files. Mount a volume here. |
| `GRAINWAVE_DATA_KEY_FILE` | No | `$GRAINWAVE_DATA_DIR/data.key` | 32-byte AES-256-GCM key that encrypts stored Dispatcharr API keys and XC passwords. Created with mode 0600 on first run if missing. Losing it makes the stored secrets unreadable. Back it up. |
| `GRAINWAVE_SIGNING_KEY_FILE` | No | `$GRAINWAVE_DATA_DIR/stream-signing.key` | Key that signs stream and recording tokens. Created with mode 0600 on first run if missing. |
| `GRAINWAVE_BACKENDS_FILE` | No* | unset | Path to a JSON array of Dispatcharr backends. Without it the gateway starts with no backends, so it serves no channels. Format in [Backends file](#backends-file). |
| `GRAINWAVE_TEAMARR_URL` | No | unset | Base URL of Teamarr. When set, Teamarr's event channels join the sports schedule. Must be an absolute `http(s)` URL. |
| `GRAINWAVE_SOURCE_URL` | No | `https://github.com/ccoggle-ui/grainwave-gateway` | Where `/livetv/source` redirects, and the source URL the info response reports. Point it at the source for your build (see [Source offer](#source-offer-agpl-section-13)). |
| `GRAINWAVE_MAX_STREAMS` | No | `6` | Global cap on concurrent streams, from 1 to 64. A value that is not an integer stops startup. |
| `GRAINWAVE_MAX_TRANSCODES` | No | `2` | Cap on concurrent video-transcoded variants (`p720_60`, `p1080_30`, `p720_30`), from 0 to 64. Each one runs a video encoder on the Dispatcharr host. `0` refuses every video variant and serves the source. |
| `GRAINWAVE_MAX_AUDIO_TRANSCODES` | No | `6` | Cap on concurrent audio-transcoded (`aac`) streams, from 0 to 64. Tracked independently from `GRAINWAVE_MAX_TRANSCODES`. `0` refuses the `aac` variant and serves the source. |
| `GRAINWAVE_LIVE_PAUSE_SECONDS` | No | `0` | Live TV pause buffer length in seconds: `0` (off) or `60` to `7200`. Any other value stops startup. Applies only to backends with `livePause` set in the [backends file](#backends-file); `/api/v1/me` then advertises `live.pause` and `livePauseSeconds`. |
| `GRAINWAVE_FFMPEG_PATH` | No | `ffmpeg` | ffmpeg executable that re-encodes recording audio, by name on `PATH` or as a full path. The image includes it. |
| `GRAINWAVE_SPORTS_PRIORITY_LEAGUES` | No | `nfl,nba,college-football,mens-college-basketball` | Comma-separated league ids. Games from these leagues sort first in the sports schedule, ahead of the user's followed teams. |

\* Optional in the code, but the gateway serves no channels without it.

`GRAINWAVE_SPORTS_FIXTURE_DIR` is a test-only switch that makes sports requests read recorded fixtures. Leave it unset in production.

## Backends file

`GRAINWAVE_BACKENDS_FILE` points to a JSON array. Each entry describes one Dispatcharr server:

```json
[
  {
    "id": "home",
    "name": "Home",
    "baseUrl": "http://dispatcharr.lan:9191",
    "adminApiKeyFile": "/secrets/home-admin-api-key",
    "channelProfileId": 1
  }
]
```

- `id` must be unique. It is stored with each user's assignment.
- `baseUrl` must be an absolute `http(s)` URL. It is the Dispatcharr API address, usually port 9191.
- `adminApiKeyFile` is a file that holds the Dispatcharr API key. The gateway reads it at startup. Keep it out of the image and out of the repository.
- `channelProfileId` is the Dispatcharr channel profile (1 or higher) that the gateway's users see.
- `outputProfiles` (optional) maps a stream variant to the id of a Dispatcharr Output Profile (a transcode applied before delivery, Dispatcharr 0.25 or later). The variants are `p720_60`, `p1080_30`, `p720_30` (video transcodes), and `aac` (browser-compatible audio transcode). The gateway appends `?output_profile=<id>` to its own upstream request; a client never supplies the id. A variant with no entry is answered with the source stream.
- `livePause` (optional, default `false`) lets this backend's users pause live TV. Set it only where Dispatcharr holds `GRAINWAVE_LIVE_PAUSE_SECONDS` of HLS history and does not count a second connection to the same channel.
- `providers` (optional) lists the backend's upstream providers as `[{"id", "name", "m3uAccountIds"}]` so groups and users can be limited to an ordered subset of providers. Each `id` is unique within the backend and each `m3uAccountId` belongs to at most one provider.

Example, with video and audio variants:

```json
{
  "id": "home",
  "name": "Home",
  "baseUrl": "http://dispatcharr.lan:9191",
  "adminApiKeyFile": "/secrets/home-admin-api-key",
  "channelProfileId": 1,
  "outputProfiles": { "p720_60": 3, "p720_30": 5, "aac": 2 }
}
```

Backends come only from this file. The admin page cannot add or change them.

## Dispatcharr key

The gateway talks to Dispatcharr with an admin-level API key.

1. In Dispatcharr, create a user for the gateway, for example `grainwave-gateway`. Give it user level 10 (admin). Do not reuse a personal account.
2. Generate an API key for that user from Dispatcharr's account settings.
3. Save the key to a file on the Docker host, for example `/opt/grainwave-secrets/home-admin-api-key`. Set the owner to root, the group to 10001, and the mode to 640. The gateway runs as uid and gid 10001.
4. Mount the secrets directory read-only at `/secrets`, as shown in the compose example, and point `adminApiKeyFile` at it.

Do not print the key or paste it into logs or chat.

## Compose file

The example at [compose.example.yaml](compose.example.yaml) is the starting point. The parts you usually change:

```yaml
environment:
  GRAINWAVE_SILO_BASE_URL: "http://silo.lan:8095"
  GRAINWAVE_LAN_BASE_URL: "http://192.0.2.10:8996"
  GRAINWAVE_BACKENDS_FILE: "/secrets/backends.json"
  GRAINWAVE_TEAMARR_URL: "http://teamarr.lan:9195"   # optional
volumes:
  - grainwave-data:/data
  - /opt/grainwave-secrets:/secrets:ro
ports:
  - "8996:8996"
  - "127.0.0.1:8997:8997"
```

The container listens on all interfaces, and the host ports decide what is reachable. Keep the admin port published on `127.0.0.1` unless you only expose it on a private Docker network (for example, to the Silo container for the Grainwave Live TV plugin; see [Keep these ports off the internet and off the LAN](#keep-these-ports-off-the-internet-and-off-the-lan)). The example file `compose.example.yaml` stays conservative and publishes `127.0.0.1:8997:8997` for host-only access; drop that host port mapping if you switch to a private Docker network.

## Per-user provisioning

When an admin enables a Silo user on a backend, the gateway provisions that user in Dispatcharr:

- It creates a Dispatcharr user named `grainwave_<siloUserId>` with a random password. The user gets level 1, the backend's channel profile, and the stream limit the admin sets.
- It creates a random XC password and an API key for that user. It stores both encrypted with `GRAINWAVE_DATA_KEY_FILE`.
- Re-running the enable step for an existing user does not create a second Dispatcharr user.

When an admin disables the user, the gateway revokes the API key, clears the XC password, and bumps the user's revocation epoch. Active streams for that user end. Enabling the user again rotates both the XC password and the API key.

The gateway only touches users whose names start with `grainwave_`. It never grants user level 10, and it never edits existing non-Grainwave accounts.

## Teamarr (optional)

Set `GRAINWAVE_TEAMARR_URL` to add Teamarr's event channels to the sports schedule. Without it, sports come from the Dispatcharr guide and ESPN's public scoreboard.

## Public exposure

Only the public API should reach the internet, and only through a reverse proxy or tunnel with a path rule. Send just the Live TV path to the gateway and everything else to Silo.

Example `cloudflared` ingress. The gateway rule must come before the catch-all Silo rule:

```yaml
ingress:
  - hostname: silo.example.com
    path: ^/livetv(/.*)?$
    service: http://grainwave-gateway:8996
  - hostname: silo.example.com
    service: http://silo-server:8095
  - service: http_status:404
```

Set your proxy to bypass its cache for `/livetv/*`, so live and recorded responses are fetched fresh each time.

### Keep these ports off the internet and off the LAN

- **8997**, the gateway admin listener. It can enable users and read the audit log.
- **9191**, Dispatcharr's API. Only the gateway needs to reach it.
- **9195**, Teamarr's API.

Never publish any of these to a public address, the LAN, or a VPN address. The admin page is for trusted operators on the Docker host.

If you run the Silo plugin "Grainwave Live TV" (repo `silo-plugin-grainwave`), connect the gateway and Silo containers on a private Docker network so the plugin can reach `http://grainwave-gateway:8997` without publishing port 8997 on the host or LAN. Give the plugin a dedicated Silo admin API key rather than reusing a personal token.

### Cloudflare and video

Cloudflare's self-serve terms limit using its proxied network to serve video and other large media. Live channels and recordings are video, so read the current terms before you route streams through a proxied hostname.

If that is a problem, use one of these:

- A DNS-only record that points at a public address you control. Forward only the public port (8996) to the gateway.
- A small VPS you run as the public entry point. It reverse-proxies `/livetv` to the gateway over a private link, such as WireGuard.

## Source offer (AGPL section 13)

The gateway is licensed `AGPL-3.0-or-later`. Clients can request its source at `/livetv/source`, which redirects to `GRAINWAVE_SOURCE_URL`. If you run a modified gateway for other people, set `GRAINWAVE_SOURCE_URL` to a public URL for your modified source.

## Endpoints

Public listener (paths include `GRAINWAVE_PATH_BASE`, `/livetv` by default):

| Path | Purpose |
|---|---|
| `GET /healthz` | Health check. |
| `GET /api/v1/info` | Version, feature list and advertised URLs. Public. |
| `GET /source` | Redirect to the source URL. |
| `GET /api/v1/me` | The caller's gateway status, effective `streamLimit` (`min(user, group)` when grouped), fixed `groupStreamLimit` cap (or `null`), and `live.pause` / `livePauseSeconds` when live pause is enabled. |
| `GET /api/v1/channels`, `/guide`, `/now`, `/search` | Channels, guide window, current programmes, search. |
| `POST /api/v1/streams/{channelId}`, `GET /stream/{token}.ts` | Issue a signed stream URL, then relay the stream. `?variant=p720_60` asks for a transcoded version (the response says which variant it carries, `source` when none is available). Advertised as the `stream_variants` feature. |
| `POST /api/v1/streams/{channelId}?format=hls`, `GET /hls/{token}/index.m3u8`, `GET /hls/{token}/{n}.ts` | An HLS session for a device that cannot play progressive MPEG-TS, such as a Google Cast receiver, or for live pause. Optional JSON body `{"replaces": "<token>"}` hands over a running `.ts` stream's slot (keeping its variant; the old stream is cancelled after 15 seconds, or as soon as the HLS session ends). An invalid token, or any `replaces` while live pause is off, gets `400 replaces_invalid`. The token lasts 8 hours, unpaused sessions hold one stream slot until 45 seconds without a request, and responses carry `Access-Control-Allow-Origin: *`. Advertised as `stream_hls`. |
| `POST /hls/{token}/pause`, `POST /hls/{token}/resume`, `DELETE /hls/{token}` | Keep a paused HLS session alive upstream (fetching the playlist every 4 seconds up to `livePauseSeconds + 300` seconds and suspending the 45-second idle rule), resume with the 45-second idle rule restarted, or end the session (`DELETE /hls/{token}` and `DELETE /hls/{token}/index.m3u8`) and release its slot before answering. `DELETE` with `?return=1` within the 15-second hand-over instead gives the slot back to the replaced `.ts` stream if it is still running, and that stream can be replaced again. Pause and resume return `404` when live pause is off. Advertised as `live.pause`. |
| `GET /api/v1/logos/{backendId}/{logoId}` | Cached channel logos. |
| `/api/v1/sports/*` | Schedule, live scores, calendar and game details. |
| `GET /api/v1/sports/teams`, `GET /api/v1/sports/teams/{league}/{teamId}` | The team catalogue, and one team with its channels and games. `teamId` is the ESPN team id. Advertised as `sports.teams`. |
| `/api/v1/me/favorites`, `channel-order`, `follows`, `reminders` | Per-user sync. |
| `/api/v1/recordings`, `GET /rec/{token}` | Recording list, scheduling (with optional `padStartMinutes` / `padEndMinutes`, `0`–`60`), deletion, playback and relay. Advertised as `dvr` and `dvr.padding`. |
| `POST /api/v1/recordings/{id}/stop` | Stop an in-progress recording and keep what was captured. Returns the updated recording (`409 recording_not_active` if not running). Advertised as `dvr.stop`. |
| `POST /api/v1/recordings/{id}/play?variant=aac`, `GET /rec/{token}/aac`, `GET /rec/{token}/aac/index.m3u8` | The recording with its audio re-encoded to AAC-LC, for browsers. Completed recordings play as fragmented MP4 (`kind` is `fmp4`, `?start=` seeks in seconds), in-progress ones as HLS. Advertised as `dvr_aac`. |
| `DELETE /rec/{token}/index.m3u8`, `DELETE /rec/{token}/aac/index.m3u8` | End a recording HLS session and free its stream slot at once. |

Admin listener (`GRAINWAVE_ADMIN_URLS`; all `/admin/api/*` requests require a Silo admin token and `X-Grainwave-Admin: 1`, plus a matching `Origin` if sent):

| Path | Purpose |
|---|---|
| `GET /admin` | The admin page. |
| `GET /admin/api/users` | List users with group, effective-limit, and provider-list fields. Sets a collection `ETag` covering user timestamps, group assignments, and provider lists. |
| `PUT /admin/api/users/{siloUserId}` | Enable or disable a user, set backend, username, stream limit, and optionally group. Supports `If-Match` and tri-state `groupId`. Validates the effective provider list against the target backend and recordings (`400 invalid_providers`, `409 recordings_conflict`, `503 backend_unavailable`). |
| `PUT /admin/api/users/{siloUserId}/group` | Assign or clear a user's stream group (`groupId` is required: string id to assign, or `null` to clear). Supports `If-Match`. Returns `404` (`not_found`) if the user does not exist, `400` (`invalid_providers`) if the new group's list is unknown to the user's backend, or `409` (`recordings_conflict`) if recordings conflict. |
| `PUT /admin/api/users/{siloUserId}/providers` | Set or clear a user's own ordered provider list (`{"providers": ["id", ...]}` or `{"providers": null}`). Requires `If-Match` (`428 precondition_required`). Returns `200` with the user and `ETag`, or `400 invalid_providers`, `404 not_found`, `412 precondition_failed`, `409 recordings_conflict` (with `recordings`), or `503 backend_unavailable`. |
| `GET /admin/api/groups`, `POST /admin/api/groups` | List stream groups (with `providers`) or create one (`name`, `streamLimit` 1–64). Returns `409` (`group_name_taken`) on duplicate names (case-insensitive). |
| `PUT /admin/api/groups/{groupId}`, `DELETE /admin/api/groups/{groupId}` | Update (`name`, `streamLimit`) or delete a stream group. `DELETE` returns `409` (`group_has_members`) while users or `defaultGroupId` reference it. |
| `PUT /admin/api/groups/{groupId}/providers` | Set or clear a group's ordered provider list (`{"providers": ["id", ...]}` or `{"providers": null}`). Requires `If-Match` (`428 precondition_required`). Returns `200` with the group and `ETag`, or `400 invalid_providers`, `404 group_not_found`, `412 precondition_failed`, `409 recordings_conflict` (with `recordings`), or `503 backend_unavailable`. |
| `GET /admin/api/settings`, `PUT /admin/api/settings` | Read or update gateway auto-enable settings. Rejects a `defaultGroupId` whose provider list `defaultBackendId` does not know with `400 invalid_providers`. |
| `GET /admin/api/backends` | Backend status: configured `providers` (`[{"id","name"}]`, `[]` when none), catalog and guide age, stale flags, parse errors. |
| `GET /admin/api/audit` | Recent admin actions (including optional `reportedActor`). |

Admin API notes:

- **`GET /admin/api/users` fields**: In addition to `siloUserId`, `username`, `enabled`, `backendId`, `dispatcharrUserId`, `dispatcharrUsername`, `hasCredentials`, `streamLimit`, `revocationEpoch`, `createdAt`, and `updatedAt`, each user returns `syncPending` (`true` while Dispatcharr profile or metadata sync is pending), `groupId`, `groupName`, `groupStreamLimit`, `effectiveStreamLimit` (`min(streamLimit, groupStreamLimit)` when grouped, otherwise `streamLimit`), `providers` (own ordered provider ids, or `null` to inherit), `effectiveProviders` (active ordered provider ids, or `null` for all providers; an unreadable stored list surfaces as `[]`), and `providerSource` (`"user"`, `"group"`, or `"default"`).
- **`GET /admin/api/groups` fields**: Each group returns `id`, `name`, `streamLimit`, `providers` (ordered provider ids, `null` for all providers, or `[]` when unreadable), `memberCount`, `enabledMemberCount`, `createdAt`, and `updatedAt`. `POST /groups`, `PUT /groups/{groupId}`, and `PUT /groups/{groupId}/providers` return the group's quoted `updatedAt` in `ETag`.
- **`If-Match` on user and group writes**: `PUT /admin/api/users/{siloUserId}` and `PUT /admin/api/users/{siloUserId}/group` accept optional `If-Match` using the user row's `updatedAt` value (returned in `ETag`). `PUT /admin/api/users/{siloUserId}/providers` and `PUT /admin/api/groups/{groupId}/providers` require `If-Match` (`428 precondition_required` when absent). Comparison is strong (weak ETags never match); a stale tag returns `412` (`precondition_failed`).
- **Tri-state `groupId` on `PUT /admin/api/users/{siloUserId}`**: Omit `groupId` to leave the group unchanged, pass `null` to clear it, or pass a group id string to assign it (`400` `group_not_found` if it does not exist). The group change commits in the same transaction as the user update.
- **Non-disruptive metadata edits**: On an already-enabled user with valid credentials, a `PUT` that only changes `streamLimit`, `username`, or `groupId` does not write pending revocations, cancel active streams, fail the user closed, or rotate Dispatcharr credentials. Group-only edits do not call Dispatcharr. If Dispatcharr metadata sync fails during a `streamLimit` or `username` edit, the gateway keeps the local row update and returns `syncPending: true`.
- **`X-Grainwave-Actor` header**: Admin callers (such as the Silo plugin) may pass this optional header to record the acting user or system label. The gateway strips control characters, trims it to 128 characters, and stores it in `audit.reported_actor`. It is informational only and is never used for authentication or authorization.

Stream and recording URLs carry a signed token instead of a bearer token. Tokens expire after five minutes.

## Stream limits

`ActiveStreamRegistry` checks and registers every live stream (TS and HLS) and recording playback session under one lock in this order, so the most specific failing limit sets the `429` JSON `reason`:

1. Per-user limit (`streamLimit`) → `user_limit_reached`
2. Per-group limit (when the user belongs to a group) → `group_limit_reached`
3. Gateway total (`GRAINWAVE_MAX_STREAMS`, default `6`) → `global_limit_reached`
4. Matching transcode cap:
   - Video transcode cap (`GRAINWAVE_MAX_TRANSCODES`, default `2`, `p720_60`/`p1080_30`/`p720_30` only) → `transcode_limit_reached`
   - Audio transcode cap (`GRAINWAVE_MAX_AUDIO_TRANSCODES`, default `6`, `aac` only) → `audio_transcode_limit_reached`

Video and audio transcode slots are tracked independently: `aac` streams never consume video transcode slots, and video variants never consume audio transcode slots. Both still count against the per-user, per-group, and global stream limits.

TS, HLS, and DVR playback routes recheck group membership and limits after registering (up to 3 attempts) to avoid races with concurrent admin edits. A stream released later frees the count for the group it was admitted under.

For live pause, opening an HLS session issued with `{"replaces": "<token>"}` takes over the running `.ts` stream's slot in one step without changing user, group, global, or transcode counts (if opening upstream fails, the slot returns to the `.ts` stream while it is still running). The `.ts` stream may then run for up to 15 more seconds without a slot of its own; if the HLS session ends sooner for any reason, the `.ts` stream is cancelled at once, unless `DELETE` with `?return=1` gave its slot back. When a user's new stream would hit `user_limit_reached` or `group_limit_reached` and that same user has a paused HLS session, their longest-paused session is ended and its slot is reused; another user's session or an unpaused session is never evicted.

On `GET /api/v1/me`, `streamLimit` reports `min(user.streamLimit, groupStreamLimit)` when the user is in a group (otherwise `user.streamLimit`). `groupStreamLimit` is the group's fixed cap (or `null` when ungrouped), not the number of free slots currently available.

DVR HLS segment limits and redirect handling are documented in [src/Grainwave.LiveGateway/Dvr/README.md](src/Grainwave.LiveGateway/Dvr/README.md).

## Auto-enable

Auto-enable provisions new Silo users on their first Live TV request when no gateway row exists yet. Configure it through `GET/PUT /admin/api/settings`:

| Field | Default | Notes |
|---|---|---|
| `autoEnable` | `false` | Turns automatic provisioning on or off. |
| `defaultStreamLimit` | `1` | Per-user stream limit (`1`–`64`) for newly provisioned users. |
| `defaultBackendId` | `null` | Backend id to assign. Required when `autoEnable` is `true` and must match a configured backend. |
| `defaultGroupId` | `null` | Optional stream group id to assign. Must exist when set. |
| `autoEnableAfterSiloUserId` | `0` | Cutoff id (`>= 0`). Only numeric Silo user ids strictly greater than this value qualify. |

Cutoff and row rules:

- Auto-enable runs inside the `LiveTvUser` authorization policy only when the Silo user id parses as a non-negative integer strictly greater than `autoEnableAfterSiloUserId` and no row exists in the gateway store.
- Existing rows—including disabled ones—are never modified or re-enabled.
- Provisioning runs under the per-user admin lock and records an audit row with action `user.auto_enable` and actor `system`.
- Settings are cached for 30 seconds (cleared immediately by `PUT /admin/api/settings`). Below-cutoff or non-numeric ids are negatively cached for 5 minutes (up to 4,096 entries).
- If Dispatcharr is unreachable or provisioning is not configured during auto-enable, the request returns `503` with code `backend_unavailable`. (If `defaultBackendId` is missing or no longer configured, auto-enable is skipped and the request returns `403` `livetv_not_enabled`.)

## Known limits

- Background recordings captured by Dispatcharr do not count toward stream or group limits; only client playback (live channels and recording playback) consumes slots.
- Two family members watching the same channel use two stream slots (and two group slots if they share a group).
- All stream, group, and DVR segment limits are tracked in memory per gateway process. One gateway instance is deployed; limits are not shared across multiple processes.
- Only one gateway may manage a Dispatcharr server, because two would remove each other's copies.
- `groupStreamLimit` on `/api/v1/me` (and `GET /admin/api/users`) is a fixed cap, not live remaining availability.

## Recordings

- The gateway needs Dispatcharr 0.34 or newer. The recording API was checked against 0.34.1. Details are in [src/Grainwave.LiveGateway/Dvr/README.md](src/Grainwave.LiveGateway/Dvr/README.md).
- Each user can hold up to 50 scheduled or completed recordings. Overlapping recordings by the same user are refused with 409.
- Users can delete only their own recordings.
- Series rules are admin-only in Dispatcharr, so Grainwave does not expose them.

## Tests

From the repository root, with the .NET 10 SDK installed:

```sh
dotnet test Grainwave.LiveGateway.sln
```
