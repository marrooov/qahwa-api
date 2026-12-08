# Qahwa API

Qahwa is a .NET 10 modular monolith for the Qahwa social gaming API. Identity, Profiles, Social, Messaging, Gaming (rooms, FIFO matchmaking, authoritative Chess and Dominoes), Progression (match settlement, XP/levels/Elo, read APIs), Notifications, Admin and the email-OTP password flows are implemented — the Phase 1–9 scope is complete.

## Solution layout

```text
src/
  Qahwa.Api/             ASP.NET Core composition root, HTTP infrastructure, SignalR
  Qahwa.BuildingBlocks/  Shared technical primitives only
  Qahwa.Infrastructure/  EF Core mappings and SQL migration runner
  Modules/               Identity, Profiles, Social, Messaging, Gaming, Progression,
                          Notifications, Admin
tests/
  Qahwa.UnitTests/          Unit coverage for shared/infrastructure behavior
  Qahwa.IntegrationTests/   Disposable PostgreSQL 16 + WebApplicationFactory coverage
  Qahwa.ArchitectureTests/  Module-boundary rules
database/
  init/01_schema.sql        Canonical fresh-database schema
  migrations/               Ordered upgrade scripts and migration history support
postman/
  Qahwa API.postman_collection.json      Ready-made requests for every phase
  Qahwa Local.postman_environment.json   Local environment (tokens are written here)
```

`Qahwa.Api` is the only composition root. Modules must not reference another module; `Qahwa.BuildingBlocks` contains no business entities or persistence. The architecture test project enforces these boundaries.

## Prerequisites

- .NET SDK 10.0.x
- Docker Desktop for PostgreSQL and integration tests
- Visual Studio 2026 (or newer) with the .NET 10 workload, or the .NET CLI

Open `Qahwa.slnx` in Visual Studio. The launch profiles serve HTTP at `http://localhost:5148` and HTTPS at `https://localhost:7100` (with HTTP also available at port 5148).

## Configuration

The application connection-string contract is `ConnectionStrings:Qahwa`, supplied as the environment variable `ConnectionStrings__Qahwa`.

Docker Compose reads `.env` for its own interpolation only; it does **not** configure `dotnet run`. Copy `.env.example` to `.env` for Compose, then use User Secrets or an explicit environment variable for the API:

```powershell
Copy-Item .env.example .env
docker compose up -d postgres
dotnet user-secrets --project src/Qahwa.Api set "ConnectionStrings:Qahwa" "Host=localhost;Port=5433;Database=qahwa;Username=qahwa_app;Password=<your-app-password>"
dotnet run --project src/Qahwa.Api
```

`.env` is ignored. `.env.example` contains local-development placeholders only. Never use the bootstrap database role from application configuration.

Optional JWT settings are `Jwt:Issuer`, `Jwt:Audience`, and `Jwt:SigningKey` (`Jwt__Issuer`, `Jwt__Audience`, and `Jwt__SigningKey` in environment variables). If any JWT settings are provided, startup validates the complete set and signing-key length. CORS is configured with `Cors:AllowedOrigins`; native Flutter clients are not treated as browser origins.

## Database lifecycle

`database/init/01_schema.sql` is the canonical script for a fresh PostgreSQL 16 database. EF Core maps the schema but does not generate or apply migrations.

For an existing database, add immutable ordered scripts under `database/migrations/`; `qahwa_schema_migrations` records their version and checksum. The migration runner is deliberately separate from initialization. Do not delete or reuse database volumes when testing.

On startup the API applies pending scripts when `Database:ApplyMigrationsOnStartup` is `true` (the default) and always verifies applied checksums. Transient connection failures retry with exponential backoff; a genuinely pending script, a history table the application role cannot read, or exhausted retries log `CRITICAL` remediation and stop the host. The database itself is never created by the API.

The runner is written for the least-privileged application identity (`qahwa_app` has `USAGE` on schema `qahwa`, no DDL rights): an already-migrated database is verified with **reads only**, because PostgreSQL checks ACLs before object existence — an unconditional `CREATE ... IF NOT EXISTS` would fail with `42501` even when every object is present. DDL runs only when `qahwa_schema_migrations` does not exist yet, and that path requires owner rights. Remediation when `42501` is reported: run `database/migrations/*.sql` (including `0000_create_migration_history.sql`) as the schema owner, or `GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa_schema_migrations TO qahwa_app;`, or set `Database:ApplyMigrationsOnStartup=false` and manage migrations out-of-band.

## API surface

- `GET /health/live` checks process liveness without PostgreSQL.
- `GET /health/ready` performs an inexpensive connectivity check without leaking database details.
- OpenAPI JSON is generated in Development at `/openapi/v1.json`; Swagger UI is at `/swagger`.
- SignalR is hosted at `/hubs/qahwa` and requires authentication.

The pipeline uses centralized ProblemDetails, SQLSTATE-safe constraint mapping, configured forwarded headers, authentication before authorization, and separate anonymous/authenticated rate-limit policies.

## Identity vertical slice

The Identity module exposes these endpoints:

- `POST /api/auth/register` — creates a user plus offline presence, level-1 statistics, and Chess/Domino ratings atomically.
- `POST /api/auth/login` — accepts a username or email and returns a JWT/opaque refresh-token pair.
- `POST /api/auth/refresh` — rotates a refresh token. Reusing a rotated or revoked token revokes its entire session.
- `POST /api/auth/logout`, `GET /api/auth/me`, `GET /api/auth/sessions`, and `DELETE /api/auth/sessions/{id}` require a valid JWT. Session deletion deliberately returns 404 for another user’s session.

Passwords use Argon2id PHC strings with a new 16-byte salt per password, 64 MiB memory, 3 iterations, 2 parallel lanes, and a 32-byte derived key. Refresh tokens are random 48-byte Base64Url values; only their lowercase SHA-256 digest is persisted. JWTs contain `sub`, `username`, `sid`, `jti`, `iat`, and `exp`, with zero clock skew.

```powershell
$body = @{ username='qahwa_user'; email='user@example.test'; password='CorrectHorseBatteryStaple!' } | ConvertTo-Json
Invoke-RestMethod http://localhost:5148/api/auth/register -Method Post -ContentType application/json -Body $body
$login = Invoke-RestMethod http://localhost:5148/api/auth/login -Method Post -ContentType application/json -Body (@{ identifier='qahwa_user'; password='CorrectHorseBatteryStaple!' } | ConvertTo-Json)
Invoke-RestMethod http://localhost:5148/api/auth/me -Headers @{ Authorization = "Bearer $($login.accessToken)" }
$next = Invoke-RestMethod http://localhost:5148/api/auth/refresh -Method Post -ContentType application/json -Body (@{ refreshToken=$login.refreshToken } | ConvertTo-Json)
Invoke-RestMethod http://localhost:5148/api/auth/logout -Method Post -Headers @{ Authorization = "Bearer $($next.accessToken)" }
```

SignalR connections at `/hubs/qahwa?access_token=<jwt>` validate the session ID, write `user_connections`, join personal group `user:<userId>`, and update the `user_presence` projection. On the final disconnect, the connection row is removed and presence is returned to offline.

## Messaging vertical slice (Phase 5)

All Messaging endpoints require `[Authorize]` and the `auth` rate-limit policy:

- `POST /api/conversations` (`{ "username": "..." }`) — idempotently creates or returns a 1:1 direct conversation (`conversation_type = 0`, canonical 73-char `direct_pair_key`). Requires an active friendship and no `blocked_users` row (`403` otherwise).
- `GET /api/conversations` — returns the caller's inbox ordered by `last_message_at DESC` with peer summary, `unreadCount`, and `lastMessagePreview` (masked to `null` if deleted for everyone or hidden for the caller).
- `GET /api/conversations/{id}` — returns conversation details and participants (`404` if missing or caller is not a participant).
- `POST /api/conversations/group` — returns `501 Not Implemented` (`ProblemDetails`).
- `POST /api/conversations/{id}/messages` (`{ "idempotencyKey": "...", "content": "...", "messageType": 0 }`) — sends a message (`1..4000` chars) with idempotency via `(sender_id, idempotency_key)` (`200` on same-conversation replay, `409` on cross-conversation reuse or blocked pair), atomically updates `last_message_id` / `last_message_at`, and increments `unread_count` for the recipient only.
- `GET /api/conversations/{id}/messages?before=<messageId>&limit=<1..50>` — keyset-paginated history (`id DESC`) excluding `deleted_for_everyone_at` and `message_hidden_for` rows for the caller.
- `DELETE /api/conversations/{id}/messages/{messageId}` — sender-only soft delete (`deleted_for_everyone_at`, `403` for non-sender).
- `POST /api/conversations/{id}/messages/{messageId}/hide` & `DELETE .../hide` — per-user hide/unhide via `message_hidden_for`.
- `POST /api/conversations/{id}/read` (`{ "lastReadMessageId": "..." }`) — monotonically advances caller's `last_read_message_id`, resets caller's `unread_count = 0`, and stamps `delivered_at` / `read_at` on unread incoming messages.

```bash
# Create/get 1:1 conversation
curl -s -X POST http://localhost:5148/api/conversations \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"username":"bob"}'

# Send idempotent message
curl -s -X POST http://localhost:5148/api/conversations/$CONV_ID/messages \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d "{\"idempotencyKey\":\"$(uuidgen)\",\"content\":\"Hello!\",\"messageType\":0}"

# Mark read
curl -s -X POST http://localhost:5148/api/conversations/$CONV_ID/read \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d "{\"lastReadMessageId\":\"$MSG_ID\"}"
```

Post-commit SignalR events dispatched to `user:<userId>` groups:

- `messageCreated`: `{ conversationId, message, unreadCount }` (sent to recipient)
- `messageDeleted`: `{ conversationId, messageId, deletedAt }` (sent to both participants)
- `messageRead`: `{ conversationId, readerUserId, lastReadMessageId, readAt, unreadCount }` (sent to both participants)

## Social vertical slice (Phase 4 completion)

All Social endpoints require `[Authorize]` and the `auth` rate-limit policy:

- `POST /api/social/friends/requests` (`{ "username": "..." }`) — `201`; self-target `400`; duplicate/blocked/already-friends `409`.
- `POST /api/social/friends/requests/{id}/accept|reject|cancel` — role-checked (`403` for the wrong side), idempotent-state `409`.
- `GET /api/social/friends`, `GET /api/social/friends/requests?direction=incoming|outgoing|all`.
- `DELETE /api/social/friends/{username}` — `204` (or `404` if not friends).
- `POST /api/social/blocks` (`{ "username": "..." }`), `DELETE /api/social/blocks/{username}` (or `?username=`), `GET /api/social/blocks`.

Every send/accept/reject/block runs in a transaction holding
`pg_advisory_xact_lock(hashtextextended('qahwa:friendship:' || low || ':' || high, 0))` with the
canonical UUID pair order. Blocking deletes the friendship and cancels pending requests in both
directions, then prevents new requests.

`POST /api/profiles/me/avatar` (multipart field `file`): 2 MB request limit, decoded to 256×256
WebP with EXIF/IPTC/XMP stripped, uploaded through `IAvatarStorage`, and `avatar_key` +
`avatar_version` updated in one transaction. Without R2 configuration the endpoint returns
`501 ProblemDetails` (`R2__AccountId`, `R2__BucketName`, `R2__AccessKeyId`, `R2__SecretAccessKey`).

## Rooms and Matches (Phase 6)

All Gaming endpoints require `[Authorize]` and the `auth` rate-limit policy. Mutations are HTTP
only; the hub is not a game transport.

| Method | Path | Notes |
|---|---|---|
| `POST` | `/api/rooms` | `{ gameType, visibility, settings? }`; `gameType = 1` (Chess) or `2` (Domino); host seats at 0 |
| `GET` | `/api/rooms?gameType=&limit=&offset=` | Public waiting rooms, no room codes, pure read |
| `GET` | `/api/rooms/{id}` | Participants only |
| `POST` | `/api/rooms/join` | `{ roomCode }` (private rooms) |
| `POST` | `/api/rooms/{id}/join` | Public rooms; private rooms → `404` |
| `POST` | `/api/rooms/{id}/ready` | `{ ready }` toggles or sets readiness |
| `POST` | `/api/rooms/{id}/leave` | Waiting rooms only |
| `DELETE` | `/api/rooms/{id}` | Host only, not while in progress |
| `POST` | `/api/rooms/{id}/start` | Host only, two ready participants |
| `GET` | `/api/matches/{id}` | Stored + computed live clocks |
| `GET` | `/api/matches/{id}/moves` | SAN history, `move_number ASC` |
| `POST` | `/api/matches/{id}/moves` | `{ "move": "e4" }` — SAN or UCI |
| `POST` | `/api/matches/{id}/draw/offer|accept|decline` | Opponent-only accept/decline |
| `POST` | `/api/matches/{id}/resign` | Opponent wins |

### `settings` time-control contract

```json
{ "timeControl": { "initialMs": 300000, "incrementMs": 0 } }
```

Defaults: 5 minutes, no increment. `initialMs` is clamped to `10000..3600000`, `incrementMs` to
`0..60000`. The server owns both clocks; clients never send time.

### `409` error codes (`ProblemDetails.extensions.code`)

`ALREADY_IN_ROOM`, `ROOM_FULL`, `ROOM_EXPIRED`, `ROOM_NOT_JOINABLE`, `ROOM_IN_PROGRESS`,
`USER_BLOCKED`, `HOST_ONLY` (403), `START_PRECONDITIONS`, `MATCH_NOT_ACTIVE`, `WRONG_TURN`,
`MATCH_TIMEOUT`, `CONCURRENT_MOVE`, `DRAW_ALREADY_OFFERED`, `DRAW_OFFER_PENDING`. `400` codes:
`ILLEGAL_MOVE`, `NO_DRAW_OFFER`. Non-participants always receive `404` (`ROOM_NOT_FOUND` /
`MATCH_NOT_FOUND`).

### Curl walkthrough (Scholar's mate)

```bash
# Host (White) creates a public 5-minute room
curl -s -X POST http://localhost:5148/api/rooms \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" \
  -d '{"gameType":1,"visibility":1,"settings":{"timeControl":{"initialMs":300000,"incrementMs":0}}}'

# Guest (Black) joins by id, both ready, host starts
curl -s -X POST http://localhost:5148/api/rooms/$ROOM_ID/join -H "Authorization: Bearer $BOB"
curl -s -X POST http://localhost:5148/api/rooms/$ROOM_ID/ready -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" -d '{"ready":true}'
curl -s -X POST http://localhost:5148/api/rooms/$ROOM_ID/ready -H "Authorization: Bearer $BOB"   -H "Content-Type: application/json" -d '{"ready":true}'
curl -s -X POST http://localhost:5148/api/rooms/$ROOM_ID/start -H "Authorization: Bearer $ALICE"

# Server-validated moves
for m in e4 e5 Qh5 Nc6 Bc4 Nf6 Qxf7#; do
  case $m in e4|Qh5|Bc4|Qxf7#) T=$ALICE;; *) T=$BOB;; esac
  curl -s -X POST http://localhost:5148/api/matches/$MATCH_ID/moves \
    -H "Authorization: Bearer $T" -H "Content-Type: application/json" -d "{\"move\":\"$m\"}"
 done

# Final state: status = 2 (Completed), isSettled = true — the MatchEnded domain event
# settles the match (XP ledger, Elo, match_results gate) before this response is written
curl -s http://localhost:5148/api/matches/$MATCH_ID -H "Authorization: Bearer $ALICE"
```

### SignalR

`/hubs/qahwa?access_token=<jwt>`. Server methods: `JoinRoom(Guid)`, `JoinMatch(Guid)` (validated
against PostgreSQL; unauthorized joins throw), `Ping`. Reconnect repopulates `active_room_id` and
re-joins the groups. Post-commit server events:

- `roomStateUpdated`: `{ roomId, status, matchId, participantIds }`
- `matchStarted`: `{ matchId, whitePlayerId, blackPlayerId, initialFen, whiteTimeRemainingMs, blackTimeRemainingMs }`
- `movePlayed`: `{ matchId, moveNumber, san, newFen, whiteRemainingMs, blackRemainingMs, nextTurnUserId, isCheck, serverTimeUtc }`
- `drawOffered`: `{ matchId, offeredByUserId }`; `drawResolved`: `{ matchId, accepted, resolvedByUserId }`
- `matchEnded`: `{ matchId, terminationReason, winnerUserId, endedAt }`

`GamingCleanupWorker` sweeps every 5 seconds (`Gaming:CleanupIntervalSeconds`) for expired clocks
(termination `5`) and expired waiting rooms (`status = 4`). Gaming never writes `match_results`;
Progression owns settlement (Phase 7, see below).

## Progression (Phase 7)

Settlement is atomic and idempotent: one `READ COMMITTED` transaction locks `game_matches`, then
`player_statistics`/`game_ratings` (ascending `user_id`), computes XP/Elo/level in memory, and uses
`INSERT INTO match_results ... ON CONFLICT (match_id) DO NOTHING RETURNING match_id` as the gate —
exactly one settlement wins a race, everything after it commits together, and retries are safe.
Winner/termination are re-derived from the durable outcome bridge in `game_rooms.settings.outcome`
(never trusted from the event payload).

- XP: win 50 / draw 20 / loss 10; matches `< 15s` or `< 4 moves` settle with 0 XP and no rating
  change (counters still increment). Elo: fixed `K = 32`, exact zero-sum, no floor.
- Consumption: `MatchEndedSettlementHandler` settles inline after every match end;
  `ProgressionSettlementSweeper` re-polls `status = 2 AND is_settled = false` every
  `Progression:SettlementSweepIntervalSeconds` (default 10) so a restart never orphans a match.

```powershell
curl -s http://localhost:5148/api/progression/me -H "Authorization: Bearer $ALICE"
curl -s http://localhost:5148/api/progression/levels -H "Authorization: Bearer $ALICE"
curl -s "http://localhost:5148/api/progression/leaderboard?gameType=1&limit=20" -H "Authorization: Bearer $ALICE"
curl -s http://localhost:5148/api/progression/me/transactions -H "Authorization: Bearer $ALICE"
curl -s http://localhost:5148/api/matches/$MATCH_ID/result -H "Authorization: Bearer $ALICE"  # 404 non-participant, 409 not settled
```

Post-commit SignalR events on `user:{id}`: `matchSettled`
`{ matchId, winnerUserId, loserUserId, isDraw, terminationReason, isAntiAbuse, p1RatingBefore/After,
p2RatingBefore/After, p1XpAwarded, p2XpAwarded }` and `levelUp` `{ userId, oldLevel, newLevel, title }`.

## Dominoes & Matchmaking (Phase 8)

### Domino match play (`gameType = 2`)

Domino rooms use the same room lifecycle as Chess. Play is authoritative and
hidden-information safe: `domino_game_states` is **never** serialized to a client. Every read and
mutation is projected through `DominoPlayerViewDto` (`ToPlayerView(viewerUserId)`), which contains
only the caller's own hand, the opponent's **tile count**, the boneyard **count**, the open board
chain and the two open ends.

| Method | Path | Notes |
|---|---|---|
| `POST` | `/api/matches/{id}/moves` | `{ "move": "play:3-5:left" }` — `play:<a>-<b>:<left\|right>`, or `pass` (draws from the boneyard first, then passes) |
| `GET` | `/api/matches/{id}/domino` | Caller-specific `DominoPlayerViewDto`; non-participants `404` |

`DominoMoveResponse` returns the resulting view, `nextTurnUserId`, and — when the match ended —
`matchEnded`, `terminationReason` (`2` domino out, `3` blocked pips) and `winnerUserId`. Turn
timeouts use `Gaming:DominoTurnTimeoutMs` (default 60 s, clamped 10 s–1 h, or the room's
`settings.turnTimeoutMs`) and are enforced by `GamingCleanupWorker`. Settlement is the same atomic
`IMatchSettlementService` path as Chess; Gaming still never writes `match_results`.

```bash
# Domino room → join → ready → start, then play a tile
curl -s -X POST http://localhost:5148/api/rooms \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" \
  -d '{"gameType":2,"visibility":1,"settings":{"turnTimeoutMs":60000}}'
curl -s http://localhost:5148/api/matches/$MATCH_ID/domino -H "Authorization: Bearer $ALICE"
curl -s -X POST http://localhost:5148/api/matches/$MATCH_ID/moves \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" -d '{"move":"play:6-6:left"}'
```

### Matchmaking (`/api/matchmaking`)

| Method | Path | Notes |
|---|---|---|
| `POST` | `/api/matchmaking/join` | `{ gameType: 1\|2 }`; `200` with `{ matched: true, roomId, matchId }` when a pair forms, `202` with queue position when queued, `409 ALREADY_IN_QUEUE` / `ALREADY_IN_ROOM` |
| `DELETE` | `/api/matchmaking/leave` | `204`, idempotent |
| `GET` | `/api/matchmaking/status` | Queue position, or the active matchmaking room/match |

Pairing runs in one transaction holding
`pg_advisory_xact_lock(hashtextextended('qahwa:matchmaking:<gameType>', 0))`, so concurrent joins
can never double-pair the same waiter. Order is FIFO by `joined_at`, but a pair only forms inside
an Elo window that widens with waiting time: `Gaming:MatchmakingBaseEloWindow` (default `100`)
plus `Gaming:MatchmakingEloWindowStep` (default `50`) per
`Gaming:MatchmakingEloWindowStepSeconds` (default `15`) waited, capped at
`Gaming:MatchmakingMaxEloWindow` (default `1000`). Blocked pairs (`blocked_users`, either
direction) are never matched and stale queue rows are pruned. The winning transaction creates the
room (`visibility = 2`), both participants, the match and the initial Chess/Domino state; real-time
events are dispatched **after** commit.

```bash
curl -s -X POST http://localhost:5148/api/matchmaking/join \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" -d '{"gameType":2}'
curl -s http://localhost:5148/api/matchmaking/status -H "Authorization: Bearer $ALICE"
curl -s -X DELETE http://localhost:5148/api/matchmaking/leave -H "Authorization: Bearer $ALICE"
```

### Post-commit SignalR events (Phase 8)

- `matchFound` → `user:{id}`: `{ roomId, matchId, gameType, opponentUserId }`
- `dominoMovePlayed` → `match:{id}`: `{ matchId, moveNumber, playerId, moveNotation, boardChain, leftOpenEnd, rightOpenEnd, boneyardCount, playerOneTileCount, playerTwoTileCount, nextTurnUserId, serverTimeUtc }` — counts only, never hidden tile values

`matchStarted`, `matchEnded`, `matchSettled` and `levelUp` are shared with Chess.

### Progression read addition

`GET /api/progression/users/{username}` returns another player's public statistics and per-game
ratings (`200`). An unknown username **or a block in either direction** answers
`404 USER_NOT_FOUND`, so the endpoint cannot be used to probe accounts.

```bash
curl -s http://localhost:5148/api/progression/users/bob -H "Authorization: Bearer $ALICE"
```

### Migrations

`database/migrations/0001_matchmaking_queue.sql` adds `qahwa.matchmaking_queue` (`user_id` PK →
`users` `ON DELETE CASCADE`, `game_type` check `IN (1,2)`, `joined_at` default `NOW()`,
`ix_matchmaking_queue_game_joined` on `(game_type, joined_at ASC)`, full DML grant to
`qahwa_app`). Fresh databases still come only from `database/init/01_schema.sql`; existing
databases apply pending scripts in filename order and record `version`, `script_name`, SHA-256
`checksum` and `applied_at` in `qahwa_schema_migrations` (a changed checksum fails fast).

## Notifications, OTP, Admin & Daily Bonus (Phase 9)

`Qahwa.Modules.Notifications` persists the five notification types from post-commit domain events
(friend request/accepted, room invite, match result, level up). Handlers never notify a user about
their own action, and a notification failure never fails the originating request.

### Notifications

```bash
curl -s "http://localhost:5148/api/notifications?limit=20" -H "Authorization: Bearer $ALICE"
curl -s "http://localhost:5148/api/notifications?before=$NOTIFICATION_ID&limit=20" -H "Authorization: Bearer $ALICE"
curl -s http://localhost:5148/api/notifications/unread-count -H "Authorization: Bearer $ALICE"
curl -s -X POST http://localhost:5148/api/notifications/$NOTIFICATION_ID/read -H "Authorization: Bearer $ALICE"
curl -s -X POST http://localhost:5148/api/notifications/read-all -H "Authorization: Bearer $ALICE"
```

`GET` returns `{ items, unreadCount, hasMore }` using `id < before` keyset paging (limit clamped
`1..50`); items carry `actorUsername`/`actorAvatarKey`. Single read is idempotent and `404` for
another user's row; `read-all` returns `200 { updated }`. Post-commit SignalR events on
`user:{id}`: `notificationCreated`, `notificationRead`, `notificationReadAll`.

### Email OTP and passwords

```bash
# Request / confirm email verification (authenticated)
curl -s -X POST http://localhost:5148/api/auth/verification/email/request -H "Authorization: Bearer $ALICE"
curl -s -X POST http://localhost:5148/api/auth/verification/email/confirm \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" -d '{"code":"123456"}'

# Forgot / reset (anonymous; forgot always answers 202)
curl -s -X POST http://localhost:5148/api/auth/password/forgot \
  -H "Content-Type: application/json" -d '{"identifier":"alice"}'
curl -s -X POST http://localhost:5148/api/auth/password/forgot/confirm \
  -H "Content-Type: application/json" \
  -d '{"identifier":"alice","code":"123456","newPassword":"New-P@ssw0rd-123"}'

# Change password (authenticated; revokes every other session)
curl -s -X POST http://localhost:5148/api/auth/password/change \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" \
  -d '{"currentPassword":"Old-P@ssw0rd-123","newPassword":"New-P@ssw0rd-123"}'
```

Codes are six digits, expire after 10 minutes, allow one live code per purpose with a 60-second
resend cooldown (`429 OTP_RESEND_COOLDOWN`) and a five-attempt lockout. Only the SHA-256 hash is
stored. Password reset revokes every session/refresh token and aborts live SignalR transports;
password change revokes every other session and keeps the caller's current one.

### Room invites

```bash
curl -s -X POST http://localhost:5148/api/rooms/$ROOM_ID/invite \
  -H "Authorization: Bearer $ALICE" -H "Content-Type: application/json" -d '{"username":"bob"}'
```

`202 Accepted` when the invitee is a real, unblocked user not already in a Waiting/Ready,
non-matchmaking room that is not full; the invitee receives a type-3 notification.

### Admin (config-gated)

Set `Admin:Usernames` to the operator usernames. Every endpoint requires the `admin` policy and
the `auth` rate limit; other authenticated users receive `403`.

```bash
curl -s http://localhost:5148/api/admin/stats -H "Authorization: Bearer $ADMIN"
curl -s "http://localhost:5148/api/admin/users?query=ali&limit=20" -H "Authorization: Bearer $ADMIN"
curl -s -X POST http://localhost:5148/api/admin/users/$USER_ID/verify-email -H "Authorization: Bearer $ADMIN"
curl -s -X POST http://localhost:5148/api/admin/users/$USER_ID/xp \
  -H "Authorization: Bearer $ADMIN" -H "Content-Type: application/json" \
  -d '{"delta":100,"reason":"support goodwill"}'
```

XP adjustment is advisory-locked per user, appends `xp_transactions` (`source_type = 5`),
recomputes the level, rejects a negative resulting balance (`400 INSUFFICIENT_XP`) and writes an
`[Audit]` log line.

### Daily bonus

```bash
curl -s -X POST http://localhost:5148/api/progression/daily-bonus -H "Authorization: Bearer $ALICE"
```

Awards `Progression:DailyBonusXp` (default 25, clamped 0–1000) once per UTC day; replay returns
`409` with `code = ALREADY_CLAIMED` and `nextAvailableAt`. Success also pushes
`dailyBonusClaimed { xpAwarded, totalXp, playerLevel }`.

### Phase 9 configuration

| Key | Default | Purpose |
|---|---|---|
| `Database:ApplyMigrationsOnStartup` | `true` | Apply pending `database/migrations/*.sql`, then verify checksums |
| `Email:DevOutboxPath` | `%TEMP%/qahwa-email-outbox` | Development file outbox when SMTP is disabled |
| `Email:Smtp:Host` / `Port` / `Username` / `Password` / `From` | empty / 587 / empty / empty / `no-reply@qahwa.local` | SMTP transport |
| `Email:Smtp:Enabled` | `false` | Select SMTP; Production without it returns `503 EMAIL_NOT_CONFIGURED` |
| `Admin:Usernames` | `[]` | Usernames granted the `admin` policy (case-insensitive) |
| `Progression:DailyBonusXp` | `25` | Once-per-UTC-day XP award, clamped 0–1000 |

Omit secrets from `appsettings.json`; supply SMTP credentials via User Secrets or environment
variables (`Email__Smtp__Password`).

## Using the API with Postman

### Import and start

1. Start the stack: `docker compose up -d postgres`, then `dotnet run --project src/Qahwa.Api` (API on `http://localhost:5148`, Swagger at `/swagger`).
2. Postman → **Import** → select both files:
   - `postman/Qahwa API.postman_collection.json` (64 requests, every phase)
   - `postman/Qahwa Local.postman_environment.json`
3. In the top-right environment picker choose **Qahwa Local**.

### Environment variables

| Variable | Set by | Purpose |
|---|---|---|
| `baseUrl` | you | `http://localhost:5148` |
| `username`, `displayName`, `email`, `password`, `newPassword` | you | Register/login/password flows (password ≥ 12 chars) |
| `accessToken`, `refreshToken`, `sessionId` | Login / Refresh test scripts | Bearer auth is attached automatically to every authenticated request |
| `userId`, `profileUsername` | **Me** test script | Admin targets (`/api/admin/users/{id}/...`) |
| `friendUsername` | you | The *other* account used for friends/conversations/invites |
| `requestId`, `conversationId`, `messageId`, `roomId`, `roomCode`, `matchId`, `notificationId` | per-request test scripts | Ids captured from responses; copy manually when a script does not set them |

### Authentication flow

1. **Authentication → Register** (`201`; `409` if the username already exists).
2. **Authentication → Login** (`200`) — its test script stores `accessToken`, `refreshToken`, `sessionId`, `userId`.
3. **Authentication → Me** returns your profile and refreshes `userId` / `profileUsername`.
4. **Authentication → Refresh** rotates both tokens — use it instead of login when the access token has expired. Replaying a rotated refresh token revokes the whole session (`401`).
5. **Authentication → Logout** (`204`) invalidates the session.

Every request that needs auth carries `Authorization: Bearer {{accessToken}}`; you never paste tokens by hand.

To play a two-player flow (friend requests, conversations, chess, matchmaking, invites) you need a second account: **Duplicate** the environment, name it `Qahwa Local – Player 2`, change `username`/`email`/`password`/`friendUsername`, register and log in there, and keep that environment selected while driving the other player. Matchmaking only pairs two *different* accounts — the second joiner immediately receives `matchId`.

### Recommended walkthrough

| # | Requests | Expect |
|---|---|---|
| 1 | Health → Live, Ready | `200`, `200` |
| 2 | Authentication → Register, Login, Me | `201`, `200`, `200` |
| 3 | Profiles → Update my profile, Search, Public profile | `200`, `200`, `200` |
| 4 | Social → Send friend request *(Player 2)*, Incoming requests, Accept *(Player 1)*, Friends | `201`, `200`, `200`, `200` |
| 5 | Messaging → Create conversation, Send message, History, Mark read | `201`, `201`, `200`, `200` |
| 6 | Rooms & Chess → Create room, List, Join *(P2)*, Ready ×2, Start, Get match, Play move, Moves, Resign / Result | `201`, `200`, `200`, `200`, `200`, `200` |
| 7 | Dominoes & Matchmaking → Create domino room (or Join queue twice), Domino player view, Play tile | `201`, `200`, `200` |
| 8 | Progression → My progression, Levels, Leaderboard, XP ledger, **Claim daily bonus** ×2 | `200`, then `409 ALREADY_CLAIMED` |
| 9 | Notifications → List, Unread count, Mark one read, Mark all read, Invite friend to my room | `200`, `200`, `204`, `200`, `202` |
| 10 | OTP & Passwords → Request code, read the 6-digit code, Confirm, Forgot, Reset, Change | `202`, `204`, `202`, `204`, `204` |
| 11 | Admin → Stats *(allow-listed user only)*, Search users, Force-verify, Adjust XP | `200` — `403` for anyone else; `400` for a delta outside ±10000 |

**Reading OTP codes in development.** With SMTP disabled the code is written to the file outbox `%TEMP%\qahwa-email-outbox\<timestamp>-<guid>.eml`:

```powershell
Get-Content (Get-ChildItem "$env:TEMP\qahwa-email-outbox" |
  Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
```

Codes are 6 digits, live 10 minutes, allow 5 attempts and have a 60-second resend cooldown (`429 OTP_RESEND_COOLDOWN`).

**Enabling admin endpoints.** Start the API with an allow-list entry:

```powershell
$env:Admin__Usernames__0 = 'your_admin_username'
dotnet run --project src/Qahwa.Api
```

### Errors, limits, and what Postman cannot do

- Failures are RFC 7807 `ProblemDetails`; the stable business code is in `extensions.code` (`ALREADY_IN_ROOM`, `WRONG_TURN`, `OTP_INVALID`, `ALREADY_CLAIMED`, ...). The collection's test scripts assert the success codes, so a regression shows up immediately.
- Rate limits: `anon` 30/min (register, login, refresh, public profile), `auth` 120/min — a `429` means the window is exhausted; wait a minute.
- Real-time traffic is SignalR over WebSocket at `/hubs/qahwa`, which Postman does not speak. Use the browser console or your Flutter client for events — see [SignalR](#signalr) above and the Flutter section below:

```js
const { HubConnectionBuilder, LogLevel } = signalR;  // @microsoft/signalr
const hub = new HubConnectionBuilder()
  .withUrl('http://localhost:5148/hubs/qahwa', { accessTokenFactory: () => accessToken })
  .configureLogging(LogLevel.Information).build();
hub.on('matchSettled', e => console.log('matchSettled', e));
hub.on('notificationCreated', e => console.log('notification', e));
await hub.start();
await hub.invoke('JoinRoom', roomId);   // then JoinMatch(matchId)
```

## Using the API from Flutter

### Dependencies and base URL

```yaml
dependencies:
  http: ^1.2.0
  signalr_netcore: ^1.4.4        # ASP.NET Core SignalR client for Dart/Flutter
  flutter_secure_storage: ^9.2.2
```

| Target | `baseUrl` |
|---|---|
| Android emulator | `http://10.0.2.2:5148` |
| iOS simulator | `http://localhost:5148` |
| Physical device | `http://<your-machine-LAN-IP>:5148` |
| Deployed API | `https://api.example.com` |

```dart
const baseUrl = String.fromEnvironment('BASE_URL', defaultValue: 'http://10.0.2.2:5148');
// flutter run --dart-define=BASE_URL=http://192.168.1.20:5148
```

Flutter is a native client: no CORS headers are needed (`Cors:AllowedOrigins` only gates browsers).

### Authentication

`POST /api/auth/register` (`{ username, displayName?, email, password }` → `201`), then
`POST /api/auth/login` (`{ identifier, password, deviceName? }` → `200`) which returns
`accessToken`, `refreshToken`, `sessionId` and `user`. Store both tokens (secure storage) and send
`Authorization: Bearer <accessToken>` on every call; on `401` rotate with
`POST /api/auth/refresh` (`{ refreshToken }`) and retry the original request exactly once, otherwise
log out. A reused refresh token revokes the whole session.

```dart
class Api {
  Api(this.base, this.store);
  final String base;
  final TokenStore store;
  final _http = http.Client();

  Future<Map<String, dynamic>> send(String method, String path,
      {Object? body, bool retry = true}) async {
    final uri = Uri.parse('$base$path');
    final token = await store.accessToken;
    final res = await _http.send(http.Request(method, uri)
      ..headers['Content-Type'] = 'application/json'
      ..headers['Authorization'] = 'Bearer $token'
      ..body = jsonEncode(body ?? const {}));

    if (res.statusCode == 401 && retry) {
      await _refresh();                        // POST /api/auth/refresh
      return send(method, path, body: body, retry: false);
    }
    return jsonDecode(await res.stream.bytesToString());
  }

  Future<void> _refresh() async =>
      send('POST', '/api/auth/refresh',
          body: {'refreshToken': await store.refreshToken}, retry: false);
}
```

Typical calls: `GET /api/profiles/me`, `GET /api/social/friends`,
`POST /api/conversations`, `GET /api/notifications`, `GET /api/progression/me`,
`POST /api/progression/daily-bonus` (`409 ALREADY_CLAIMED` twice a day is normal),
`POST /api/matchmaking/join` with `{ "gameType": 2 }`.

### SignalR (real-time)

```dart
import 'package:signalr_netcore/signalr_client.dart';

final httpOptions = HttpConnectionOptions(
  accessTokenFactory: () async => await store.accessToken, // adds ?access_token=
);
final connection = HubConnectionBuilder()
    .withUrl('$baseUrl/hubs/qahwa', options: httpOptions)
    .withAutomaticReconnect()
    .build();

connection.on('matchSettled', (args) => setState(() => applyResult(args!.first)));
connection.on('notificationCreated', (args) => refreshBadge());
connection.onclose((error) => recoverRealtime());   // re-fetch over REST, then restart()

await connection.start();
await connection.invoke('JoinRoom', args: [roomId]);
await connection.invoke('JoinMatch', args: [matchId]);
```

Subscribe before `start()`; server events are dispatched **after the database commit**, so a REST
response and its event always agree. The hub validates the JWT session on connect, joins you to
`user:{id}` automatically, and `JoinRoom`/`JoinMatch` are validated against PostgreSQL (a bad id
throws).

| Event | Group | Payload highlights |
|---|---|---|
| `matchFound` | `user:{id}` | `{ roomId, matchId, gameType, opponentUserId }` |
| `roomStateUpdated` | `room:{id}` | `{ roomId, status, matchId, participantIds }` |
| `matchStarted` | `match:{id}` / `room:{id}` | `{ whitePlayerId, blackPlayerId, initialFen, clocks }` |
| `movePlayed` / `dominoMovePlayed` | `match:{id}` | move, clocks, next turn (domino sends counts, never hidden tiles) |
| `drawOffered` / `drawResolved` | `match:{id}` | draw lifecycle |
| `matchEnded` | `match:{id}` | `{ terminationReason, winnerUserId, endedAt }` |
| `matchSettled`, `levelUp`, `dailyBonusClaimed` | `user:{id}` | XP, Elo, level, rating before/after |
| `messageCreated`, `messageRead`, `messageDeleted` | `user:{id}` | chat inbox updates + `unreadCount` |
| `notificationCreated`, `notificationRead`, `notificationReadAll` | `user:{id}` | badge counts |
| `sessionRevoked` | `user:{id}` | password reset / forced logout — drop the tokens and go to login |

On `onclose`/`onreconnecting`, re-fetch state over REST (rooms, match, inbox) and re-invoke
`JoinRoom`/`JoinMatch`; the server repopulates groups from PostgreSQL on reconnect.

### Making moves

Chess — `POST /api/matches/{id}/moves` with `{ "move": "e2e4" }` (UCI) or `{ "move": "e4" }` (SAN).
Illegal or out-of-turn moves return `400 ILLEGAL_MOVE` / `409 WRONG_TURN`.

```dart
// Dominoes (gameType = 2): read your private hand first
final view = await api.send('GET', '/api/matches/$matchId/domino');
await api.send('POST', '/api/matches/$matchId/moves', body: {'move': 'play:3-5:left'});
await api.send('POST', '/api/matches/$matchId/moves', body: {'move': 'pass'});
```

`GET /api/matches/{id}/domino` returns only your own tiles, the opponent's **tile count**, the
boneyard count and the open ends — the server never serializes hidden state. Play is
`play:<leftPips>-<rightPips>:<left|right>` (pips `0..6`, case-insensitive) or `pass`, and turn
timeouts come from the room's `settings.turnTimeoutMs`.

### Error handling

```dart
// ProblemDetails: { title, status, detail, code, traceId }
if (status >= 400) {
  final code = body['code'] ?? body['extensions']?['code'];
  if (code == 'ALREADY_CLAIMED') {
    showNextAvailableAt(body['nextAvailableAt']);   // daily bonus
  } else if (code == 'OTP_RESEND_COOLDOWN') {
    startResendCountdown(60);
  } else if (code == 'WRONG_TURN' || code == 'MATCH_TIMEOUT') {
    refreshMatchState();
  } else if (code == 'ALREADY_IN_ROOM') {
    reopenWaitingRoom();
  }
}
if (status == 429) backOff();   // anon 30/min, auth 120/min
```

## Build and test

```powershell
dotnet restore Qahwa.slnx
dotnet build Qahwa.slnx --no-restore
dotnet test Qahwa.slnx --no-build
```

Integration tests start a fresh disposable `postgres:16` Testcontainers instance and load `database/init/01_schema.sql`; they never target the Compose development volume. Docker must be running for that test project.

Run the SQL verification scripts only against a disposable database:

```powershell
./database/verify/Compare-SpecSql.ps1
```

## Remaining phases

The Phase 1–9 scope is complete. Future work is product-level rather than foundational: richer
notification preferences, additional games, and operational hardening.
