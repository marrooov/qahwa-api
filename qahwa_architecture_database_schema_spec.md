# Qahwa (El Qahwa) — Master Architecture & Database Schema Specification

> **Revision 2.1 — Phase 2 foundation:** Qahwa now targets .NET 10, EF Core 10, and PostgreSQL 16. `Qahwa.Api` is the composition root. The implemented MVP module boundaries are Identity, Profiles, Social, Messaging, Gaming (room management and Chess), and Progression; Notifications and Domino remain future module candidates rather than empty projects. The canonical fresh schema is `qahwa-api/database/init/01_schema.sql`; future upgrades are ordered immutable SQL scripts in `qahwa-api/database/migrations/`, recorded in `qahwa_schema_migrations`. EF Core performs ordinary reads and writes; no EF migrations or Dapper dependency are introduced for the foundation. ProblemDetails, SQLSTATE-safe constraint handling, health checks, CORS/rate limiting, optional validated JWT, separate OpenAPI/Swagger UI, SignalR hosting, architecture tests, and PostgreSQL-backed schema contract tests are part of this revision.

> **Revision 2.2 — Phase 3 Identity and real-time auth:** The Identity vertical slice provides registration, login, refresh rotation, logout, current-profile and session management endpoints. Passwords are stored as Argon2id PHC strings using a random 16-byte salt, 64 MiB memory, 3 iterations, 2 lanes, and a 32-byte key. Refresh credentials are random opaque values; only lowercase SHA-256 hex digests are stored. A refresh token is single-use: reuse of rotated/revoked credentials revokes the complete parent session and all active refresh tokens. Access JWTs contain `sub`, `username`, `sid`, `jti`, `iat`, and `exp`, use the shared clock, and validate with zero clock skew. SignalR validates the session ID, creates/removes `user_connections`, and maintains the canonical `user_presence` projection. This revision does not change the canonical SQL DDL block in §3.

> **Revision 2.4 — Phase 5 Messaging vertical slice:** The Messaging module implements 1:1 direct conversations (`conversation_type = 0` with canonical 73-char `direct_pair_key`, `501` for group conversations), idempotent message sending (`ux_messages_sender_idempotency` returning `200` on same-conversation replay and `409` on cross-conversation reuse or blocked-pair sends), atomic `unread_count` and `conversations.last_message_id` updates, keyset pagination (`before`, `limit`), `message_hidden_for` anti-join visibility and inbox preview masking (invariant #10), sender-only `deleted_for_everyone_at` soft deletion, monotonic `last_read_message_id` read receipts, and post-commit SignalR dispatch (`messageCreated`, `messageDeleted`, `messageRead`) to personal `user:<userId>` groups. This revision does not change the canonical SQL DDL block in §3.

> **Revision 2.5 — Phase 6 Rooms & Authoritative Chess:** The Gaming module implements private/public rooms (`room_code`, TTL, seat locking, host transfer), the authoritative chess match loop behind an internal `IChessEngine` (Gera.Chess 1.2.0), server-owned clocks with timeout forfeit, draw offers/resignation, a unified cleanup worker, and post-commit SignalR events to `room:<id>` / `match:<id>` groups with server-validated joins. Phase 4 is completed with social writes (advisory-locked friend requests, block cascade) and the avatar pipeline (2 MB cap, 256×256 WebP, EXIF stripped, R2-gated). Gaming **never** writes `match_results`; settlement is Phase 7. See §5. This revision does not change the canonical SQL DDL block in §3.

> **Revision 2.6 — Phase 7 Progression (match settlement, XP, levels, Elo):** The Progression module implements the invariant #8 settlement procedure as an atomic, idempotent engine: ordered `FOR UPDATE` locks (`game_matches` → `player_statistics` → `game_ratings`, ascending `user_id`), the `INSERT ... ON CONFLICT (match_id) DO NOTHING RETURNING match_id` gate as the **first persistent write**, immutable XP ledger rows (win 50 / draw 20 / loss 10, `0` under anti-abuse `< 15s OR < 4 moves`), SQL-side `player_statistics`/`game_ratings` arithmetic, fixed-K = 32 zero-sum Elo (`delta2 = -delta1`, `MidpointRounding.AwayFromZero`, no rating floor), and level derivation from `level_definitions`. Consumption happens through an `IDomainEventHandler<MatchEndedDomainEvent>` plus a restart-safe sweeper over `status = 2 AND is_settled = false`; read surface is `/api/progression/{me,levels,leaderboard,me/transactions}` and `GET /api/matches/{id}/result`, with post-commit `matchSettled`/`levelUp` SignalR events. Because `game_matches` carries no outcome columns, Gaming now persists the outcome into `game_rooms.settings.outcome` in the match-end transaction (§5.8 bridge). See §6. This revision does not change the canonical SQL DDL block in §3.

> **Revision 2.7 — Phase 8 Dominoes & Matchmaking:** The Gaming module implements authoritative Double-Six dominoes (`game_type = 2`) with `DominoEngine.ToPlayerView(state, viewerUserId)` as the only serialization path: clients receive their own hand, the opponent's tile *count*, the boneyard *count*, the open board chain and both open ends — never hidden tile values or boneyard order. Domino match play reuses the room lifecycle, server-owned turn timeouts (`Gaming:DominoTurnTimeoutMs`, clamped 10 s–1 h) swept by the unified cleanup worker, and the Phase 7 atomic, idempotent settlement bridge, so Gaming still never writes `match_results`. FIFO matchmaking (`POST/DELETE/GET /api/matchmaking/{join,leave,status}`) serializes pairing with `pg_advisory_xact_lock(hashtextextended('qahwa:matchmaking:<gameType>', 0))`, excludes blocked pairs in either direction, prunes stale queue rows, and pairs only inside an Elo window that expands with queue time (`MatchmakingBaseEloWindow` 100 + 50 per 15 s, capped at 1000) before creating room, participants, match and initial game state in one transaction and dispatching `matchFound`/`matchStarted` post-commit. Schema growth ships as the ordered migration `database/migrations/0001_matchmaking_queue.sql` (idempotent DDL, `(game_type, joined_at ASC)` index, full DML grant to `qahwa_app`) recorded with a SHA-256 checksum in `qahwa_schema_migrations`; `database/init/01_schema.sql` is untouched. Progression gains `GET /api/progression/users/{username}` (public statistics, `404 USER_NOT_FOUND` for unknown users *and* for blocks in either direction). See §7. This revision does not change the canonical SQL DDL block in §3.

> **Revision 2.8 — Phase 9 Notifications, Email OTP, Admin & Daily Bonus:** The Notifications module consumes post-commit domain events from Social (`FriendRequestSentDomainEvent`, `FriendRequestAcceptedDomainEvent`), Gaming (`RoomInvitedDomainEvent`) and Progression (`LevelUpDomainEvent`, plus the existing `MatchEndedDomainEvent`) to persist the five `notifications` types; handlers skip self-notifications, derive Type 4 from the `game_rooms.settings.outcome` bridge, and can never fail the primary operation. `GET /api/notifications` uses `id < before` keyset paging (limit 1–50) with actor identity joined from `users`; `unread-count`, idempotent owner-scoped single read (`404` for another user) and `read-all` (`200 { updated }`) are backed by post-commit `notificationCreated` / `notificationRead` / `notificationReadAll` pushes to `user:{id}`. Identity adds 6-digit email OTP (`verification_codes`, lowercase SHA-256 hash only, 10-minute expiry, 60-second resend cooldown with `429 OTP_RESEND_COOLDOWN`, five-attempt lockout, revoke-before-insert under `ux_verification_codes_active`), anti-enumerating password forgot (`202` always) and reset/change flows that revoke sessions and refresh tokens and abort live SignalR transports. `IEmailSender` selects SMTP when `Email:Smtp:Enabled`, a development file outbox otherwise, and fails with `503 EMAIL_NOT_CONFIGURED` in Production without SMTP. A config-based `admin` policy (`Admin:Usernames`, case-insensitive) gates stats, user search, force-verify and ledger-backed XP adjustment (advisory-locked, `[-10000,10000]`, `400 INSUFFICIENT_XP`). Progression adds the once-per-UTC-day `POST /api/progression/daily-bonus` (`Progression:DailyBonusXp`, default 25, clamped 0–1000, advisory-locked, `409 ALREADY_CLAIMED`, post-commit `dailyBonusClaimed`). Startup now applies pending migrations when `Database:ApplyMigrationsOnStartup` (default true) and always verifies checksums, retrying transient connection failures and failing fast with `CRITICAL` remediation on SQLSTATE `42501`. `POST /api/rooms/{id}/invite` (`202`) publishes `RoomInvitedDomainEvent` for Waiting/Ready non-matchmaking rooms. This revision does not change the canonical SQL DDL block in §3.

> **Purpose:** This document serves as the single source of truth for AI IDE agents (Cursor, GitHub Copilot, Cline, Claude Code) implementing the **Qahwa** backend in **ASP.NET Core (.NET 8/10 LTS)** and **PostgreSQL 16**.

---

## 1. Project Context & Strict Constraints

**Qahwa** is a Flutter-based social gaming and real-time communication platform inspired by Plato. Players communicate in 1:1 chats, manage friends, track real-time presence, play server-authoritative multiplayer **Chess** and **Dominoes**, and progress through a global XP/Level system and game-specific Elo ratings.

### Strict Engineering Rules (DO NOT VIOLATE)
1. **Zero Firebase / Zero Nakama:** Do NOT use Firebase Auth, Firestore, FCM, or Nakama.
2. **Architecture:** Build as a **Modular Monolith** (no microservices). Modules live under `src/Modules/<ModuleName>` and communicate via interfaces or in-process domain events—never by directly querying another module's tables.
3. **Server-Authoritative Engines:** Never trust the Flutter client for user IDs, friend checks, Chess move legality, Domino tile hands, match results, XP gains, or rating adjustments.
4. **Hidden-Information Security (Dominoes):** Never serialize `domino_game_states` directly to SignalR clients. Always project through a viewer-specific DTO (`ToPlayerView(Guid viewerUserId)`) that strips the opponent's tiles and boneyard contents.
5. **Single Multiplexed SignalR Hub:** Route all real-time events (Presence, 1:1 Chat, Read Receipts, Rooms, Matchmaking, Chess, Dominoes) through `/hubs/qahwa`.
6. **Immutability:** `match_results` and `xp_transactions` are append-only ledgers protected against updates/deletes at both the application and PostgreSQL trigger levels.
7. **Storage:** Never store binary avatar images in PostgreSQL. Process images server-side via `SixLabors.ImageSharp` ($256\times256$ WebP, EXIF stripped) and upload to **Cloudflare R2** (S3-compatible), storing only `avatar_key` and `avatar_version` in `users`.

---

## 2. Technology Stack & Solution Layout

* **Backend Framework:** ASP.NET Core Web API (C#), Controllers + SignalR
* **Database:** PostgreSQL 16 (`Npgsql.EntityFrameworkCore.PostgreSQL` for ordinary reads and writes; introduce Dapper only for a demonstrated performance or query-complexity need)
* **Auth & Security:** Argon2id password hashing (`Konscious.Security.Cryptography.Argon2`), signed JWT access tokens (15m), SHA-256 hashed opaque refresh tokens (30d) with rotation & family reuse detection
* **Validation:** `FluentValidation`
* **Local Docker PostgreSQL:** (`docker-compose.yml`)
  * Host: `localhost`, Port: `5432`, Container: `qahwa-postgres`, Volume: `qahwa-api_qahwa_pgdata`
  * Initialization superuser: `qahwa_bootstrap` — runs `database/init/*.sql` on an **empty** volume only; never used by application code
  * Application connection: Database `qahwa`, User `qahwa_app`, Password from `QAHWA_APP_PASSWORD` (development default `QahwaAppDevPassword123!`; must be overridden in production)
  * Schema owner: `qahwa_admin` (`NOLOGIN` — owns schema `qahwa` and every object; cannot be connected to)
  * Healthcheck: `pg_isready -U qahwa_bootstrap -d qahwa`; init directory mounted `:ro`

### Solution Structure
```text
qahwa-api/                                     # repository root
├── qahwa_architecture_database_schema_spec.md # this document (§3 mirrors database/init/01_schema.sql)
├── docs/
│   ├── ARCHITECTURE_AND_SCHEMA.md
│   └── DATABASE_REVIEW.md                     # Review: gap analysis, security, contracts, executed results
└── qahwa-api/                                 # backend project (own git repo)
    ├── docker-compose.yml                     # bootstrap creds, :ro init mount, healthcheck, env secrets
    ├── database/
    │   ├── init/
    │   │   └── 01_schema.sql                  # Canonical DDL — SINGLE SOURCE OF TRUTH (§3 is byte-identical)
    │   └── verify/                            # verify_schema, verify_fk_indexes, test_security,
    │                                          # test_trigger, test_constraints, test_transactions,
    │                                          # Compare-SpecSql.ps1
    └── src/
        ├── Qahwa.Api/                  # Entry point, Controllers, QahwaHub, Middleware, Rate Limiting
        ├── Qahwa.SharedKernel/         # BaseEntity, Result<T>, IDomainEvent, Guard clauses
        ├── Qahwa.Infrastructure/       # QahwaDbContext, EF Migrations, R2 Storage, In-Memory State
        └── Modules/                    # (Class libraries or folders within Modular Monolith)
        ├── Identity/               # Registration, Login, Argon2id, JWT, Token Rotation, Sessions
        ├── Profiles/               # Profile DTOs, ImageSharp WebP pipeline, R2 avatar lifecycle
        ├── Social/                 # Friendships, Friend Requests, Blocking enforcement
        ├── Messaging/              # 1:1 Conversations, Idempotent messages, Delivery/Read receipts
        ├── Presence/               # Multi-device SignalR connection tracking (Online/InGame)
        ├── Notifications/          # Persistent notification feed & real-time push
        ├── Rooms/                  # Unified lobbies, Invites, Ready checks, Matchmaking Queue
        ├── Chess/                  # Authoritative FEN/SAN validator, clocks, draw offers
        ├── Domino/                 # Authoritative Double-Six engine, private hand projection
        └── Progression/            # Atomic match settlement, XP ledger, Levels & Elo ratings
```

---

## 3. Complete PostgreSQL 16 Schema (DDL)

The SQL block below is **byte-identical to `qahwa-api/database/init/01_schema.sql`**, which is the single source of truth. To change the schema: edit `01_schema.sql`, re-sync this block, then run `qahwa-api/database/verify/Compare-SpecSql.ps1` to assert byte-equivalence (it exits non-zero on drift). The script is executed by the PostgreSQL Docker entrypoint as a psql script (it contains psql meta-commands for environment-based role passwords) — derive EF Core entity configurations from it, but never initialize the database from this markdown file.

> **Review status:** hardened per `docs/DATABASE_REVIEW.md` — 3-role least-privilege model, identity-authorized ledger triggers, 67 CHECK constraints (all enum domains), 42 FKs all index-backed, join-table message visibility, split presence tables, settlement/registration/friendship concurrency contracts. Verified by 72 executed assertions (see `docs/DATABASE_REVIEW.md` §7).

**Document revisions**

| Rev | Date | Change |
|-----|------|--------|
| 1.0 | 2026-11-25 | Initial spec: single-owner DDL, GUC-based ledger trigger (`qahwa.admin_override`), `messages.hidden_for_user_ids UUID[]`, presence columns on `users`, no role model, partial enum coverage |
| 2.1–2.6 | 2026-11-25 → 2026-12-04 | Foundation, Identity/realtime auth, Social + avatars, Messaging, Rooms & authoritative Chess, Progression (settlement, XP/levels/Elo). See the revision summaries above. |
| 2.7 | 2026-12-08 | **Phase 8 Dominoes & Matchmaking:** authoritative domino engine with hidden-information `ToPlayerView` projection, domino match play + `GET /api/matches/{id}/domino`, FIFO matchmaking with advisory-locked pairing and an Elo window that expands with queue time, migration `0001_matchmaking_queue.sql` (checksum-recorded, `qahwa_app` DML grant), `GET /api/progression/users/{username}` with bidirectional block masking. §3 DDL unchanged. |
| 2.0 | 2026-11-25 | **Database review:** three-role model (`qahwa_bootstrap` / `qahwa_admin` NOLOGIN owner / `qahwa_app` least-privilege); ledger triggers authorize `current_user` identity (`SECURITY INVOKER`, `search_path=pg_catalog`) with row + TRUNCATE triggers; CHECK constraints on every enum domain; every FK index-backed (audited); `message_hidden_for` replaces the `UUID[]` column; `user_presence` + `user_connections` move presence off `users`; composite immediate FK for `conversations.last_message_id`; `revoked_at` + NOW()-free active-code unique index; `expires_at > created_at`; match-result draw XOR decisive; atomic registration (user + presence + statistics + ratings); settlement idempotency gate + ordered locking; friendship advisory locks; explicit 78-statement grant matrix; hardened `docker-compose.yml` (bootstrap creds, `:ro` mount, healthcheck, env secrets); verification suite under `database/verify/` |

```sql
-- =============================================================================
-- Qahwa — Canonical PostgreSQL 16 Initialization Script
-- =============================================================================
-- This file is the SINGLE SOURCE OF TRUTH for the Qahwa database schema.
-- The DDL embedded in qahwa_architecture_database_schema_spec.md is generated
-- from (and must remain byte-identical to) this file.
-- Verify with: database/verify/Compare-SpecSql.ps1
--
-- Execution context
--   * Fresh volume: runs automatically via /docker-entrypoint-initdb.d as the
--     bootstrap superuser (POSTGRES_USER=qahwa_bootstrap, POSTGRES_DB=qahwa).
--   * Existing (empty) volume: run manually ONCE as a superuser/owner:
--         QAHWA_APP_PASSWORD=<value> psql -U <superuser> -d <db> -v ON_ERROR_STOP=1 -f database/init/01_schema.sql
--     (PostgreSQL Docker init scripts only execute on an empty data directory.)
--
-- Role model
--   qahwa_bootstrap  LOGIN SUPERUSER  — Docker init / administrative entry point only.
--   qahwa_admin      NOLOGIN          — owns schema qahwa and every object in it.
--   qahwa_app        LOGIN            — the only identity used by the ASP.NET Core app.
--
-- Secrets: the application password is read from the QAHWA_APP_PASSWORD
-- environment variable (compose supplies a development default). Production
-- deployments must override it via the environment / secret store.
-- =============================================================================

\set ON_ERROR_STOP on

-- Application role password: development default first, then let the
-- QAHWA_APP_PASSWORD environment variable override it when present (psql >= 15).
\set qahwa_app_password 'QahwaAppDevPassword123!'
\getenv qahwa_app_password QAHWA_APP_PASSWORD
SELECT :'qahwa_app_password' <> '' AS qahwa_has_app_pwd \gset
\if :qahwa_has_app_pwd
\else
\set qahwa_app_password 'QahwaAppDevPassword123!'
\endif

-- -----------------------------------------------------------------------------
-- 1. Roles (cluster-wide; requires superuser — bootstrap runs this section)
-- -----------------------------------------------------------------------------
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_admin') THEN
        CREATE ROLE qahwa_admin NOLOGIN;
    END IF;
END
$$;

-- Create qahwa_app with the environment-supplied password (idempotent).
SELECT CASE
           WHEN EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_app')
               THEN 'SELECT 1 AS qahwa_app_role_exists;'
           ELSE 'CREATE ROLE qahwa_app LOGIN PASSWORD ' || quote_literal(:'qahwa_app_password') || ';'
       END AS qahwa_app_role_ddl \gset
:qahwa_app_role_ddl

-- Defense in depth: never let the application role accumulate privileges.
ALTER ROLE qahwa_app NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
ALTER ROLE qahwa_app SET search_path = qahwa, public;

-- -----------------------------------------------------------------------------
-- 2. Schema + database-level grants (bootstrap = database owner)
-- -----------------------------------------------------------------------------
CREATE SCHEMA IF NOT EXISTS qahwa AUTHORIZATION qahwa_admin;
REVOKE ALL ON SCHEMA qahwa FROM PUBLIC;
GRANT USAGE ON SCHEMA qahwa TO qahwa_app;

DO $$
DECLARE db text := current_database();
BEGIN
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', db);
    EXECUTE format('GRANT CONNECT, TEMP ON DATABASE %I TO qahwa_app', db);
END
$$;

-- Default privileges for every object qahwa_admin creates in the future.
-- Only SELECT is automatic; INSERT/UPDATE/DELETE are granted explicitly below.
ALTER DEFAULT PRIVILEGES FOR ROLE qahwa_admin IN SCHEMA qahwa
    GRANT SELECT ON TABLES TO qahwa_app;
ALTER DEFAULT PRIVILEGES FOR ROLE qahwa_admin IN SCHEMA qahwa
    GRANT USAGE, SELECT ON SEQUENCES TO qahwa_app;

-- Trigram extension for username search (superuser/owner scope).
CREATE EXTENSION IF NOT EXISTS pg_trgm;

-- -----------------------------------------------------------------------------
-- 3. All application objects are created as qahwa_admin (the owner)
-- -----------------------------------------------------------------------------
SET ROLE qahwa_admin;

-- ============================ IDENTITY & PROFILES ============================

CREATE TABLE qahwa.users (
    id                   UUID        PRIMARY KEY,
    username             TEXT        NOT NULL,
    normalized_username  TEXT        NOT NULL,
    display_name         TEXT        NOT NULL,
    email                TEXT        NOT NULL,
    normalized_email     TEXT        NOT NULL,
    email_verified       BOOLEAN     NOT NULL DEFAULT FALSE,
    password_hash        TEXT        NOT NULL,
    avatar_key           TEXT        NULL,
    avatar_version       INT         NOT NULL DEFAULT 1,
    created_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_users_normalized_username UNIQUE (normalized_username),
    CONSTRAINT uq_users_normalized_email    UNIQUE (normalized_email),
    CONSTRAINT ck_users_username_len    CHECK (length(username) BETWEEN 3 AND 24),
    CONSTRAINT ck_users_norm_username_len CHECK (length(normalized_username) BETWEEN 3 AND 24),
    CONSTRAINT ck_users_display_name_len CHECK (length(display_name) BETWEEN 1 AND 40),
    CONSTRAINT ck_users_email_len       CHECK (length(email) BETWEEN 1 AND 255),
    CONSTRAINT ck_users_norm_email_len  CHECK (length(normalized_email) BETWEEN 1 AND 255),
    CONSTRAINT ck_users_password_hash   CHECK (length(password_hash) > 0),
    CONSTRAINT ck_users_avatar_key      CHECK (avatar_key IS NULL OR length(avatar_key) <= 255),
    CONSTRAINT ck_users_avatar_version  CHECK (avatar_version >= 1)
);
-- Normalization contract (application-enforced, documented in DATABASE_REVIEW.md):
--   normalized_username = upper(username), normalized_email = upper(email).
-- Not enforced by CHECK to avoid locale/casefolding mismatches.

CREATE INDEX ix_users_username_trgm ON qahwa.users USING GIN (normalized_username gin_trgm_ops);

COMMENT ON COLUMN qahwa.users.avatar_version IS 'Bumped on every avatar upload for CDN cache busting.';

CREATE TABLE qahwa.user_sessions (
    id             UUID        PRIMARY KEY,
    user_id        UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    device_name    TEXT        NULL,
    ip_address     INET        NULL,
    user_agent     TEXT        NULL,
    is_revoked     BOOLEAN     NOT NULL DEFAULT FALSE,
    revoked_at     TIMESTAMPTZ NULL,
    created_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_active_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_user_sessions_device_name CHECK (device_name IS NULL OR length(device_name) <= 100),
    CONSTRAINT ck_user_sessions_user_agent  CHECK (user_agent IS NULL OR length(user_agent) <= 255),
    CONSTRAINT ck_user_sessions_revoked_at  CHECK (is_revoked OR revoked_at IS NULL)
);

CREATE INDEX ix_user_sessions_user_id ON qahwa.user_sessions (user_id);
CREATE INDEX ix_user_sessions_last_active ON qahwa.user_sessions (last_active_at) WHERE is_revoked = FALSE;

CREATE TABLE qahwa.refresh_tokens (
    id                   UUID        PRIMARY KEY,
    session_id           UUID        NOT NULL REFERENCES qahwa.user_sessions(id) ON DELETE CASCADE,
    token_hash           CHAR(64)    NOT NULL,
    replaced_by_token_id UUID        NULL REFERENCES qahwa.refresh_tokens(id),
    expires_at           TIMESTAMPTZ NOT NULL,
    used_at              TIMESTAMPTZ NULL,
    revoked_at           TIMESTAMPTZ NULL,
    created_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_refresh_tokens_hash UNIQUE (token_hash),
    CONSTRAINT ck_refresh_tokens_expiry CHECK (expires_at > created_at)
);

CREATE INDEX ix_refresh_tokens_session_id ON qahwa.refresh_tokens (session_id);
CREATE INDEX ix_refresh_tokens_replaced_by ON qahwa.refresh_tokens (replaced_by_token_id);

CREATE TABLE qahwa.verification_codes (
    id           UUID        PRIMARY KEY,
    user_id      UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    purpose      SMALLINT    NOT NULL,
    code_hash    CHAR(64)    NOT NULL,
    attempt_count SMALLINT   NOT NULL DEFAULT 0,
    expires_at   TIMESTAMPTZ NOT NULL,
    consumed_at  TIMESTAMPTZ NULL,
    revoked_at   TIMESTAMPTZ NULL,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_verification_codes_purpose CHECK (purpose IN (1, 2)),
    CONSTRAINT ck_verification_codes_attempts CHECK (attempt_count >= 0)
);
COMMENT ON COLUMN qahwa.verification_codes.purpose IS '1=EmailVerification, 2=PasswordReset';
COMMENT ON COLUMN qahwa.verification_codes.revoked_at IS 'Set explicitly when superseded/expired; keeps the active-code unique index NOW()-free.';

-- One live code per (user, purpose). Expired codes are transitioned to
-- revoked_at by the application before a replacement is issued.
CREATE UNIQUE INDEX ux_verification_codes_active
    ON qahwa.verification_codes (user_id, purpose)
    WHERE consumed_at IS NULL AND revoked_at IS NULL;

CREATE INDEX ix_verification_codes_user_id ON qahwa.verification_codes (user_id);

CREATE TABLE qahwa.user_presence (
    user_id         UUID        PRIMARY KEY REFERENCES qahwa.users(id) ON DELETE CASCADE,
    presence_status SMALLINT    NOT NULL DEFAULT 0,
    last_seen_at    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_user_presence_status CHECK (presence_status IN (0, 1, 2))
);
COMMENT ON COLUMN qahwa.user_presence.presence_status IS '0=Offline, 1=Online, 2=InGame';

-- ================================ SOCIAL =====================================

CREATE TABLE qahwa.friendships (
    user_low_id  UUID NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    user_high_id UUID NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_low_id, user_high_id),
    CONSTRAINT ck_friendships_canonical_order CHECK (user_low_id < user_high_id)
);

CREATE INDEX ix_friendships_user_high ON qahwa.friendships (user_high_id);

CREATE TABLE qahwa.friend_requests (
    id           UUID        PRIMARY KEY,
    requester_id UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    addressee_id UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    status       SMALLINT    NOT NULL DEFAULT 0,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    responded_at TIMESTAMPTZ NULL,
    CONSTRAINT ck_friend_requests_no_self CHECK (requester_id <> addressee_id),
    CONSTRAINT ck_friend_requests_status  CHECK (status IN (0, 1, 2, 3)),
    CONSTRAINT ck_friend_requests_responded CHECK (responded_at IS NULL OR responded_at >= created_at)
);
COMMENT ON COLUMN qahwa.friend_requests.status IS '0=Pending, 1=Accepted, 2=Rejected, 3=Cancelled';

-- Prevents duplicate pending requests between the same pair (either direction).
CREATE UNIQUE INDEX ux_friend_requests_active_pair
    ON qahwa.friend_requests (LEAST(requester_id, addressee_id), GREATEST(requester_id, addressee_id))
    WHERE status = 0;

CREATE INDEX ix_friend_requests_addressee ON qahwa.friend_requests (addressee_id, created_at DESC);
CREATE INDEX ix_friend_requests_requester ON qahwa.friend_requests (requester_id, created_at DESC);

CREATE TABLE qahwa.blocked_users (
    blocker_id UUID NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    blocked_id UUID NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (blocker_id, blocked_id),
    CONSTRAINT ck_blocked_users_no_self CHECK (blocker_id <> blocked_id)
);

CREATE INDEX ix_blocked_users_blocked_id ON qahwa.blocked_users (blocked_id);

-- ================================ PRESENCE ==================================

-- Connection-level source of truth for presence (multi-device). The user is
-- online while at least one active connection row exists; user_presence is the
-- denormalized per-user projection updated transactionally alongside it.
CREATE TABLE qahwa.user_connections (
    connection_id  VARCHAR(128) PRIMARY KEY,
    user_id        UUID         NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    session_id     UUID         NULL REFERENCES qahwa.user_sessions(id) ON DELETE CASCADE,
    active_room_id UUID         NULL,  -- FK to qahwa.game_rooms added after that table exists
    connected_at   TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);

CREATE INDEX ix_user_connections_user_id ON qahwa.user_connections (user_id);
CREATE INDEX ix_user_connections_session_id ON qahwa.user_connections (session_id);
CREATE INDEX ix_user_connections_active_room ON qahwa.user_connections (active_room_id);

-- ========================== MESSAGING & NOTIFICATIONS ========================

CREATE TABLE qahwa.conversations (
    id                UUID        PRIMARY KEY,
    conversation_type SMALLINT    NOT NULL DEFAULT 0,
    direct_pair_key   TEXT        NULL,
    last_message_id   UUID        NULL,  -- FK added after qahwa.messages exists
    last_message_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_conversations_direct_pair UNIQUE (direct_pair_key),
    CONSTRAINT ck_conversations_type CHECK (conversation_type IN (0, 1)),
    CONSTRAINT ck_conversations_pair_key CHECK (
        (conversation_type = 0 AND direct_pair_key IS NOT NULL AND length(direct_pair_key) = 73)
        OR (conversation_type = 1 AND direct_pair_key IS NULL)
    )
);
COMMENT ON COLUMN qahwa.conversations.conversation_type IS '0=Direct, 1=Group';
COMMENT ON COLUMN qahwa.conversations.direct_pair_key IS 'Application-maintained: "lowUuid:highUuid" (73 chars), canonical UUID order.';

CREATE TABLE qahwa.conversation_participants (
    conversation_id      UUID        NOT NULL REFERENCES qahwa.conversations(id) ON DELETE CASCADE,
    user_id              UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    last_read_message_id UUID        NULL,
    last_read_at         TIMESTAMPTZ NULL,
    unread_count         INT         NOT NULL DEFAULT 0,
    joined_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (conversation_id, user_id),
    CONSTRAINT ck_conv_participants_unread CHECK (unread_count >= 0)
);

CREATE INDEX ix_conv_participants_user_id ON qahwa.conversation_participants (user_id);

CREATE TABLE qahwa.messages (
    id                       UUID        PRIMARY KEY,
    conversation_id          UUID        NOT NULL REFERENCES qahwa.conversations(id) ON DELETE CASCADE,
    sender_id                UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE RESTRICT,
    idempotency_key          UUID        NOT NULL,
    message_type             SMALLINT    NOT NULL DEFAULT 0,
    content                  TEXT        NOT NULL,
    metadata                 JSONB       NULL,
    delivered_at             TIMESTAMPTZ NULL,
    read_at                  TIMESTAMPTZ NULL,
    deleted_for_everyone_at  TIMESTAMPTZ NULL,
    created_at               TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_messages_type CHECK (message_type IN (0, 1, 2)),
    CONSTRAINT ck_messages_content_max  CHECK (length(content) <= 4000),
    CONSTRAINT ck_messages_content_text CHECK (message_type <> 0 OR length(content) >= 1),
    CONSTRAINT ck_messages_metadata CHECK (metadata IS NULL OR jsonb_typeof(metadata) = 'object')
);
COMMENT ON COLUMN qahwa.messages.message_type IS '0=Text, 1=GameInviteCard, 2=SystemNotice';

CREATE UNIQUE INDEX ux_messages_sender_idempotency ON qahwa.messages (sender_id, idempotency_key);
-- UNIQUE so it also serves as the FK target for conversations.last_message_id
-- and supports keyset pagination (conversation_id, id DESC).
CREATE UNIQUE INDEX ux_messages_conv_id ON qahwa.messages (conversation_id, id);

-- Deferred until messages exists: enforces that last_message_id belongs to the
-- same conversation (composite FK). Application-maintained denormalization.
ALTER TABLE qahwa.conversations
    ADD CONSTRAINT fk_conversations_last_message
    FOREIGN KEY (id, last_message_id)
    REFERENCES qahwa.messages (conversation_id, id);

-- Per-user message visibility: replaces the former hidden_for_user_ids UUID[].
-- A participant's message list excludes rows in this table for the viewer.
CREATE TABLE qahwa.message_hidden_for (
    message_id UUID NOT NULL REFERENCES qahwa.messages(id) ON DELETE CASCADE,
    user_id    UUID NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    PRIMARY KEY (message_id, user_id)
);

CREATE INDEX ix_message_hidden_for_user ON qahwa.message_hidden_for (user_id);

CREATE TABLE qahwa.notifications (
    id         UUID        PRIMARY KEY,
    user_id    UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    type       SMALLINT    NOT NULL,
    actor_id   UUID        NULL REFERENCES qahwa.users(id) ON DELETE SET NULL,
    payload    JSONB       NOT NULL DEFAULT '{}'::jsonb,
    is_read    BOOLEAN     NOT NULL DEFAULT FALSE,
    read_at    TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_notifications_type CHECK (type BETWEEN 1 AND 5),
    CONSTRAINT ck_notifications_payload CHECK (jsonb_typeof(payload) = 'object')
);
COMMENT ON COLUMN qahwa.notifications.type IS '1=FriendRequest, 2=FriendAccepted, 3=GameInvite, 4=MatchResult, 5=LevelUp';

CREATE INDEX ix_notifications_user_unread ON qahwa.notifications (user_id, created_at DESC) WHERE is_read = FALSE;
CREATE INDEX ix_notifications_user_all    ON qahwa.notifications (user_id, created_at DESC);
CREATE INDEX ix_notifications_actor       ON qahwa.notifications (actor_id);

-- ======================= ROOMS, CHESS, DOMINOES, MATCHES =====================

CREATE TABLE qahwa.game_rooms (
    id          UUID        PRIMARY KEY,
    room_code   TEXT        NOT NULL,
    game_type   SMALLINT    NOT NULL,
    visibility  SMALLINT    NOT NULL,
    status      SMALLINT    NOT NULL DEFAULT 0,
    host_user_id UUID       NOT NULL REFERENCES qahwa.users(id),
    max_players SMALLINT    NOT NULL DEFAULT 2,
    settings    JSONB       NOT NULL DEFAULT '{}'::jsonb,
    expires_at  TIMESTAMPTZ NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_game_rooms_room_code UNIQUE (room_code),
    CONSTRAINT ck_game_rooms_room_code_len CHECK (length(room_code) BETWEEN 1 AND 8),
    CONSTRAINT ck_game_rooms_game_type  CHECK (game_type IN (1, 2)),
    CONSTRAINT ck_game_rooms_visibility CHECK (visibility IN (0, 1, 2)),
    CONSTRAINT ck_game_rooms_status     CHECK (status IN (0, 1, 2, 3, 4)),
    CONSTRAINT ck_game_rooms_max_players CHECK (max_players >= 1),
    CONSTRAINT ck_game_rooms_settings   CHECK (jsonb_typeof(settings) = 'object'),
    CONSTRAINT ck_game_rooms_expiry     CHECK (expires_at > created_at)
);
COMMENT ON COLUMN qahwa.game_rooms.game_type  IS '1=Chess, 2=Domino';
COMMENT ON COLUMN qahwa.game_rooms.visibility IS '0=Private, 1=Public, 2=Matchmaking';
COMMENT ON COLUMN qahwa.game_rooms.status     IS '0=Waiting, 1=Ready, 2=InProgress, 3=Completed, 4=Expired';

CREATE INDEX ix_game_rooms_public_waiting
    ON qahwa.game_rooms (game_type, created_at DESC)
    WHERE visibility = 1 AND status = 0;

CREATE INDEX ix_game_rooms_host_user ON qahwa.game_rooms (host_user_id);
CREATE INDEX ix_game_rooms_expires
    ON qahwa.game_rooms (expires_at)
    WHERE status IN (0, 1, 2);

CREATE TABLE qahwa.room_participants (
    room_id    UUID        NOT NULL REFERENCES qahwa.game_rooms(id) ON DELETE CASCADE,
    user_id    UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    seat_index SMALLINT    NOT NULL,
    is_ready   BOOLEAN     NOT NULL DEFAULT FALSE,
    joined_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (room_id, user_id),
    CONSTRAINT uq_room_participants_seat UNIQUE (room_id, seat_index),
    CONSTRAINT ck_room_participants_seat CHECK (seat_index >= 0)
);
COMMENT ON COLUMN qahwa.room_participants.seat_index IS '0=White/Seat1, 1=Black/Seat2';

CREATE INDEX ix_room_participants_user ON qahwa.room_participants (user_id);

-- Presence source-of-truth link (declared here because game_rooms must exist).
ALTER TABLE qahwa.user_connections
    ADD CONSTRAINT fk_user_connections_active_room
    FOREIGN KEY (active_room_id) REFERENCES qahwa.game_rooms(id) ON DELETE SET NULL;

CREATE TABLE qahwa.game_matches (
    id                   UUID        PRIMARY KEY,
    room_id              UUID        NOT NULL REFERENCES qahwa.game_rooms(id),
    game_type            SMALLINT    NOT NULL,
    player_one_id        UUID        NOT NULL REFERENCES qahwa.users(id),
    player_two_id        UUID        NOT NULL REFERENCES qahwa.users(id),
    status               SMALLINT    NOT NULL DEFAULT 1,
    current_turn_user_id UUID        NULL REFERENCES qahwa.users(id),
    move_count           INT         NOT NULL DEFAULT 0,
    is_settled           BOOLEAN     NOT NULL DEFAULT FALSE,
    started_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    ended_at             TIMESTAMPTZ NULL,
    CONSTRAINT ck_game_matches_type CHECK (game_type IN (1, 2)),
    CONSTRAINT ck_game_matches_status CHECK (status IN (1, 2, 3)),
    CONSTRAINT ck_game_matches_distinct_players CHECK (player_one_id <> player_two_id),
    CONSTRAINT ck_game_matches_end_time CHECK (ended_at IS NULL OR ended_at >= started_at),
    CONSTRAINT ck_game_matches_move_count CHECK (move_count >= 0)
);
COMMENT ON COLUMN qahwa.game_matches.game_type IS '1=Chess, 2=Domino';
COMMENT ON COLUMN qahwa.game_matches.status    IS '1=Active, 2=Completed, 3=Aborted';
COMMENT ON COLUMN qahwa.game_matches.is_settled IS 'Mutable settlement gate; match_results insert is the first idempotency gate.';

CREATE INDEX ix_game_matches_room_id ON qahwa.game_matches (room_id);
CREATE INDEX ix_game_matches_p1_started ON qahwa.game_matches (player_one_id, started_at DESC);
CREATE INDEX ix_game_matches_p2_started ON qahwa.game_matches (player_two_id, started_at DESC);
CREATE INDEX ix_game_matches_current_turn
    ON qahwa.game_matches (current_turn_user_id)
    WHERE current_turn_user_id IS NOT NULL;

CREATE TABLE qahwa.chess_game_states (
    match_id              UUID        PRIMARY KEY REFERENCES qahwa.game_matches(id) ON DELETE CASCADE,
    current_fen           TEXT        NOT NULL,
    white_time_remaining_ms INT       NOT NULL,
    black_time_remaining_ms INT       NOT NULL,
    last_move_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    draw_offered_by_user_id UUID      NULL REFERENCES qahwa.users(id),
    is_check              BOOLEAN     NOT NULL DEFAULT FALSE,
    CONSTRAINT ck_chess_fen_len CHECK (length(current_fen) BETWEEN 1 AND 100),
    CONSTRAINT ck_chess_times CHECK (white_time_remaining_ms >= 0 AND black_time_remaining_ms >= 0)
);

CREATE INDEX ix_chess_draw_offered_by ON qahwa.chess_game_states (draw_offered_by_user_id);

CREATE TABLE qahwa.domino_game_states (
    match_id            UUID        PRIMARY KEY REFERENCES qahwa.game_matches(id) ON DELETE CASCADE,
    rule_set            TEXT        NOT NULL DEFAULT 'BlockDoubleSix',
    player_one_hand     JSONB       NOT NULL,
    player_two_hand     JSONB       NOT NULL,
    boneyard            JSONB       NOT NULL,
    board_chain         JSONB       NOT NULL DEFAULT '[]'::jsonb,
    left_open_end       SMALLINT    NULL,
    right_open_end      SMALLINT    NULL,
    consecutive_passes  SMALLINT    NOT NULL DEFAULT 0,
    CONSTRAINT ck_domino_rule_set_len CHECK (length(rule_set) BETWEEN 1 AND 32),
    CONSTRAINT ck_domino_hands CHECK (jsonb_typeof(player_one_hand) = 'array'
                                   AND jsonb_typeof(player_two_hand) = 'array'
                                   AND jsonb_typeof(boneyard) = 'array'
                                   AND jsonb_typeof(board_chain) = 'array'),
    CONSTRAINT ck_domino_open_ends CHECK (
        (left_open_end IS NULL OR left_open_end BETWEEN 0 AND 6)
        AND (right_open_end IS NULL OR right_open_end BETWEEN 0 AND 6)),
    CONSTRAINT ck_domino_passes CHECK (consecutive_passes >= 0)
);

CREATE TABLE qahwa.match_moves (
    id             UUID        PRIMARY KEY,
    match_id       UUID        NOT NULL REFERENCES qahwa.game_matches(id) ON DELETE CASCADE,
    move_number    INT         NOT NULL,
    player_id      UUID        NOT NULL REFERENCES qahwa.users(id),
    move_notation  TEXT        NOT NULL,
    state_snapshot TEXT        NULL,
    played_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_match_moves_number UNIQUE (match_id, move_number),
    CONSTRAINT ck_match_moves_number CHECK (move_number >= 0),
    CONSTRAINT ck_match_moves_notation CHECK (length(move_notation) BETWEEN 1 AND 32),
    CONSTRAINT ck_match_moves_snapshot CHECK (state_snapshot IS NULL OR length(state_snapshot) <= 120)
);

CREATE INDEX ix_match_moves_player ON qahwa.match_moves (player_id);

CREATE TABLE qahwa.match_results (
    match_id          UUID        PRIMARY KEY REFERENCES qahwa.game_matches(id) ON DELETE RESTRICT,
    winner_id         UUID        NULL REFERENCES qahwa.users(id),
    loser_id          UUID        NULL REFERENCES qahwa.users(id),
    is_draw           BOOLEAN     NOT NULL DEFAULT FALSE,
    termination_reason SMALLINT   NOT NULL,
    duration_seconds  INT         NOT NULL,
    p1_rating_before  INT         NOT NULL,
    p1_rating_after   INT         NOT NULL,
    p2_rating_before  INT         NOT NULL,
    p2_rating_after   INT         NOT NULL,
    p1_xp_awarded     INT         NOT NULL,
    p2_xp_awarded     INT         NOT NULL,
    recorded_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    -- Exactly one of: draw (no winner/loser) or decisive (both set, distinct).
    CONSTRAINT ck_match_results_outcome CHECK (
        (is_draw AND winner_id IS NULL AND loser_id IS NULL)
        OR ((NOT is_draw) AND winner_id IS NOT NULL AND loser_id IS NOT NULL AND winner_id <> loser_id)
    ),
    CONSTRAINT ck_match_results_termination CHECK (termination_reason BETWEEN 1 AND 8),
    CONSTRAINT ck_match_results_duration CHECK (duration_seconds >= 0),
    CONSTRAINT ck_match_results_xp CHECK (p1_xp_awarded >= 0 AND p2_xp_awarded >= 0)
);
COMMENT ON COLUMN qahwa.match_results.termination_reason IS
    '1=Checkmate, 2=DominoOut, 3=BlockedPips, 4=Resignation, 5=Timeout, 6=DisconnectForfeit, 7=DrawAgreement, 8=Stalemate';
COMMENT ON COLUMN qahwa.match_results.winner_id IS
    'Membership in game_matches(player_one_id, player_two_id) is validated transactionally during settlement (see DATABASE_REVIEW.md §6.3).';

CREATE INDEX ix_match_results_winner ON qahwa.match_results (winner_id);
CREATE INDEX ix_match_results_loser  ON qahwa.match_results (loser_id);

-- ============================ PROGRESSION ===================================

CREATE TABLE qahwa.player_statistics (
    user_id           UUID        PRIMARY KEY REFERENCES qahwa.users(id) ON DELETE CASCADE,
    player_level      INT         NOT NULL DEFAULT 1,
    total_xp          BIGINT      NOT NULL DEFAULT 0,
    total_wins        INT         NOT NULL DEFAULT 0,
    total_losses      INT         NOT NULL DEFAULT 0,
    total_draws       INT         NOT NULL DEFAULT 0,
    total_games_played INT        NOT NULL DEFAULT 0,
    updated_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_player_statistics_level CHECK (player_level >= 1),
    CONSTRAINT ck_player_statistics_xp CHECK (total_xp >= 0),
    CONSTRAINT ck_player_statistics_counts CHECK (
        total_wins >= 0 AND total_losses >= 0 AND total_draws >= 0 AND total_games_played >= 0)
);

CREATE TABLE qahwa.game_ratings (
    user_id     UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    game_type   SMALLINT    NOT NULL,
    rating      INT         NOT NULL DEFAULT 1200,
    peak_rating INT         NOT NULL DEFAULT 1200,
    wins        INT         NOT NULL DEFAULT 0,
    losses      INT         NOT NULL DEFAULT 0,
    draws       INT         NOT NULL DEFAULT 0,
    games_played INT        NOT NULL DEFAULT 0,
    updated_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, game_type),
    CONSTRAINT ck_game_ratings_type CHECK (game_type IN (1, 2)),
    CONSTRAINT ck_game_ratings_peak CHECK (peak_rating >= rating),
    CONSTRAINT ck_game_ratings_counts CHECK (
        wins >= 0 AND losses >= 0 AND draws >= 0 AND games_played >= 0)
);
COMMENT ON COLUMN qahwa.game_ratings.game_type IS '1=Chess, 2=Domino';

CREATE INDEX ix_game_ratings_leaderboard ON qahwa.game_ratings (game_type, rating DESC);

CREATE TABLE qahwa.xp_transactions (
    id          UUID        PRIMARY KEY,
    user_id     UUID        NOT NULL REFERENCES qahwa.users(id) ON DELETE CASCADE,
    match_id    UUID        NULL REFERENCES qahwa.game_matches(id) ON DELETE RESTRICT,
    source_type SMALLINT    NOT NULL,
    xp_delta    INT         NOT NULL,
    xp_after    BIGINT      NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT ck_xp_transactions_source CHECK (source_type BETWEEN 1 AND 5),
    CONSTRAINT ck_xp_transactions_non_negative_match_xp CHECK (source_type = 5 OR xp_delta >= 0),
    CONSTRAINT ck_xp_transactions_after CHECK (xp_after >= 0)
);
COMMENT ON COLUMN qahwa.xp_transactions.source_type IS '1=MatchWin, 2=MatchDraw, 3=MatchLoss, 4=DailyBonus, 5=AdminAdjustment';

-- Idempotency: at most one match-sourced XP row per (user, match).
CREATE UNIQUE INDEX ux_xp_transactions_user_match
    ON qahwa.xp_transactions (user_id, match_id)
    WHERE match_id IS NOT NULL;

CREATE INDEX ix_xp_transactions_user_created ON qahwa.xp_transactions (user_id, created_at DESC);
CREATE INDEX ix_xp_transactions_match_id     ON qahwa.xp_transactions (match_id);

CREATE TABLE qahwa.level_definitions (
    level              INT      PRIMARY KEY,
    required_total_xp  BIGINT   NOT NULL UNIQUE,
    title              TEXT     NULL,
    CONSTRAINT ck_level_definitions_level CHECK (level >= 1),
    CONSTRAINT ck_level_definitions_xp CHECK (required_total_xp >= 0),
    CONSTRAINT ck_level_definitions_title CHECK (title IS NULL OR length(title) <= 40)
);

-- Seed initial level curve (Levels 1-20)
INSERT INTO qahwa.level_definitions (level, required_total_xp, title) VALUES
(1, 0, 'Newcomer'),
(2, 100, 'Visitor'),
(3, 250, 'Regular'),
(4, 500, 'Tea Sipper'),
(5, 850, 'Table Host'),
(6, 1300, 'Strategist'),
(7, 1850, 'Tactician'),
(8, 2500, 'Veteran'),
(9, 3300, 'Challenger'),
(10, 4250, 'Café Master'),
(11, 5350, 'Grand Regular'),
(12, 6600, 'Virtuoso'),
(13, 8000, 'Elite'),
(14, 9600, 'Champion'),
(15, 11400, 'Legend'),
(16, 13400, 'Mythic'),
(17, 15600, 'Sovereign'),
(18, 18000, 'Immortal'),
(19, 20600, 'Grandmaster'),
(20, 23500, 'Sultan of Qahwa');

-- ================= IMMUTABLE LEDGER PROTECTION ==============================
-- Two mechanisms:
--   1. Privileges: qahwa_app only receives SELECT/INSERT on these tables.
--   2. Defense-in-depth triggers below (also block qahwa_app, and block
--      TRUNCATE which the row trigger cannot see).

CREATE OR REPLACE FUNCTION qahwa.prevent_immutable_modification()
RETURNS TRIGGER
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = pg_catalog
AS $$
BEGIN
    -- Owners (qahwa_admin via SET ROLE) and superusers may perform controlled
    -- administrative modifications; everyone else (notably qahwa_app) is rejected.
    IF current_user = 'qahwa_admin' OR pg_has_role(current_user, 'qahwa_admin', 'MEMBER') THEN
        RETURN CASE TG_OP WHEN 'DELETE' THEN OLD ELSE NEW END;
    END IF;
    RAISE EXCEPTION 'modifications to immutable ledger table % are forbidden for role %',
        TG_TABLE_NAME, current_user
        USING ERRCODE = 'insufficient_privilege';
END;
$$;

CREATE OR REPLACE FUNCTION qahwa.prevent_immutable_truncate()
RETURNS TRIGGER
LANGUAGE plpgsql
SECURITY INVOKER
SET search_path = pg_catalog
AS $$
BEGIN
    IF current_user = 'qahwa_admin' OR pg_has_role(current_user, 'qahwa_admin', 'MEMBER') THEN
        RETURN NULL;
    END IF;
    RAISE EXCEPTION 'TRUNCATE is forbidden on immutable ledger table % for role %',
        TG_TABLE_NAME, current_user
        USING ERRCODE = 'insufficient_privilege';
END;
$$;

CREATE TRIGGER trg_immutable_match_results
    BEFORE UPDATE OR DELETE ON qahwa.match_results
    FOR EACH ROW EXECUTE FUNCTION qahwa.prevent_immutable_modification();

CREATE TRIGGER trg_immutable_match_results_truncate
    BEFORE TRUNCATE ON qahwa.match_results
    FOR EACH STATEMENT EXECUTE FUNCTION qahwa.prevent_immutable_truncate();

CREATE TRIGGER trg_immutable_xp_transactions
    BEFORE UPDATE OR DELETE ON qahwa.xp_transactions
    FOR EACH ROW EXECUTE FUNCTION qahwa.prevent_immutable_modification();

CREATE TRIGGER trg_immutable_xp_transactions_truncate
    BEFORE TRUNCATE ON qahwa.xp_transactions
    FOR EACH STATEMENT EXECUTE FUNCTION qahwa.prevent_immutable_truncate();

-- ===================== EXPLICIT TABLE GRANT MATRIX ===========================
-- qahwa_admin is the owner; grants below are the complete, explicit permission
-- set for qahwa_app. Immutable ledgers never receive UPDATE/DELETE/TRUNCATE.

-- Identity & profiles
GRANT SELECT, INSERT, UPDATE ON qahwa.users TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.user_sessions TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.refresh_tokens TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.verification_codes TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.user_presence TO qahwa_app;

-- Social & presence
GRANT SELECT, INSERT, DELETE ON qahwa.friendships TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.friend_requests TO qahwa_app;
GRANT SELECT, INSERT, DELETE ON qahwa.blocked_users TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.user_connections TO qahwa_app;

-- Messaging & notifications
GRANT SELECT, INSERT, UPDATE ON qahwa.conversations TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.conversation_participants TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.messages TO qahwa_app;
GRANT SELECT, INSERT, DELETE ON qahwa.message_hidden_for TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.notifications TO qahwa_app;

-- Gaming
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.game_rooms TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa.room_participants TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.game_matches TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.chess_game_states TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.domino_game_states TO qahwa_app;
GRANT SELECT, INSERT ON qahwa.match_moves TO qahwa_app;       -- append-only by design
GRANT SELECT, INSERT ON qahwa.match_results TO qahwa_app;     -- IMMUTABLE ledger
GRANT SELECT, INSERT ON qahwa.xp_transactions TO qahwa_app;   -- IMMUTABLE ledger

-- Progression
GRANT SELECT, INSERT, UPDATE ON qahwa.player_statistics TO qahwa_app;
GRANT SELECT, INSERT, UPDATE ON qahwa.game_ratings TO qahwa_app;
GRANT SELECT ON qahwa.level_definitions TO qahwa_app;         -- admin-managed seed data

-- Sequence privileges (no sequences exist today; required for future objects).
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA qahwa TO qahwa_app;

RESET ROLE;

-- =============================================================================
-- End of schema. Run database/verify/verify_schema.sql to validate.
-- =============================================================================
```

---

## 4. Mandatory Implementation Invariants for IDE Agents

When generating C# Entities, EF Core Configurations, Services, and Controllers, strictly follow these rules:

1. **UUID Generation:** Generate all primary keys in C# using `Guid.CreateVersion7()` (.NET 9/10) or sequential UUIDs so B-Tree index fragmentation is avoided.
2. **User Registration Initialization (atomic):** Creating a `User` must insert the following in **one transaction** — any failure rolls back all rows:
   * `users` row (no `ON CONFLICT` — a duplicate account must surface as an error)
   * `user_presence` row (`presence_status = 0`)
   * `player_statistics` row (`player_level = 1, total_xp = 0`)
   * `game_ratings` rows for both `GameType.Chess (1)` and `GameType.Domino (2)` initialized at `rating = 1200, peak_rating = 1200` (`ON CONFLICT DO NOTHING` so the initialization is retry-safe)
3. **Canonical Friendship Ordering:** Whenever querying or inserting into `friendships`, always order `user_low_id` and `user_high_id` using `string.CompareOrdinal(a.ToString(), b.ToString()) < 0` (matching PostgreSQL's `UUID` `<` operator).
4. **Direct Conversation Key:** Always format `direct_pair_key` as `$"{lowId}:{highId}"` using the canonical UUID order above (asserted as exactly 73 characters by `ck_conversations_pair_key`).
5. **Refresh Token Security:** Never store raw refresh tokens in PostgreSQL. Compute `SHA256` hex string (`64` chars) before querying or saving `refresh_tokens.token_hash`. If `used_at != null` on an incoming refresh token, immediately mark the parent `user_sessions.is_revoked = true` and revoke all tokens in that session.
6. **Match Settlement Anti-Abuse:** Matches lasting `< 15 seconds` or having `< 4` total moves in `match_moves` must settle with `xp_awarded = 0` and `rating_after = rating_before` to prevent win-trading exploits (the `match_results` row is still written — it is the audit trail).
7. **Database Roles:** The application connects **only** as `qahwa_app` (least privilege, no DDL, no `DELETE` on `users`, no `UPDATE`/`DELETE`/`TRUNCATE` on `match_results` or `xp_transactions`). Never connect as `qahwa_bootstrap` (init-only superuser) or `SET ROLE qahwa_admin` from application code. Account deletion is an administrative flow outside the request path (see `docs/DATABASE_REVIEW.md` §6.6).
8. **Match Settlement Idempotency & Locking:** The **first** statement of settlement is `INSERT INTO match_results (...) ... ON CONFLICT (match_id) DO NOTHING RETURNING match_id` — no returned row means a result already exists, so stop. Then: validate `winner_id`/`loser_id` are the match participants transactionally; lock `player_statistics` and `game_ratings` rows in **ascending `user_id` order** (`FOR UPDATE`); apply all arithmetic with SQL-side expressions (`rating = rating + :delta`), never read-modify-write; rely on `ux_xp_transactions_user_match` for XP idempotency; flip `game_matches.is_settled` last (it is a mutable convenience flag, **not** the gate). Run under `READ COMMITTED` with retry on deadlock/serialization failures. Full contract: `docs/DATABASE_REVIEW.md` §6.3.
9. **Ledger Immutability:** Never `UPDATE` or `DELETE` `match_results` / `xp_transactions` (spec rule #6). The database enforces this twice: table privileges (`SELECT, INSERT` only for `qahwa_app`) and `SECURITY INVOKER` triggers that authorize on the `qahwa_admin` **identity** — there is deliberately no GUC-based override; do not attempt to add one.
10. **Message Visibility:** Per-user hiding is a row in `message_hidden_for (message_id, user_id)` — never an array column, never a column on `messages`. Message queries anti-join this table for the viewer; "unhide" is a `DELETE`.
11. **Presence:** The source of truth is `user_connections` (one row per SignalR connection); `user_presence` is the denormalized per-user projection updated in the **same transaction** as connection changes. Never write presence fields onto `users`.
12. **Enum Authority:** C# `enum` values must match the mappings documented in `COMMENT ON COLUMN` statements in §3 (also tabulated in `docs/DATABASE_REVIEW.md` §5). The database `CHECK` constraints are authoritative — treat PostgreSQL error `23514` on these columns as a programming bug, not a user input error.
13. **Indexes Follow Foreign Keys:** Any new FK column must ship with a supporting index, and must not duplicate an index a unique prefix already covers. Run `qahwa-api/database/verify/verify_fk_indexes.sql` after every schema change (it fails if any FK lacks a supporting index).
14. **Schema Changes Flow Through One File:** Edit `qahwa-api/database/init/01_schema.sql` only; re-sync this §3 block byte-for-byte and verify with `qahwa-api/database/verify/Compare-SpecSql.ps1`. Schema initialization happens solely via `01_schema.sql` (Docker init on an empty volume, or a documented one-shot manual run) — never by hand-executing this markdown. After changes, re-run the full suite in `qahwa-api/database/verify/` against a **disposable** container/volume (never the development volume).

## 5. Phase 6 — Rooms & Authoritative Chess (Gaming)

### 5.1 Scope

Gaming owns room lifecycle, authoritative chess rules, clocks, draw/resign flows, the cleanup
worker, and the `room:*`/`match:*` real-time fan-out. Matchmaking (`visibility = 2`) and Domino
(`game_type = 2`) were outside Phase 6; both shipped in Phase 8 (Revision 2.7, §7). Every mutation is an HTTP
POST/DELETE; the hub only joins validated groups and answers `Ping`.

### 5.2 Room endpoints

| Method | Path | Rules |
|---|---|---|
| `POST` | `/api/rooms` | `{ gameType, visibility, settings? }`; `gameType` 1 (Chess) or 2 (Domino, since Rev 2.7); unique `room_code` (1–8 chars, retry on `23505`); `expires_at = now + Gaming:RoomTtlMinutes` (default 30 min); host joins at `seat_index = 0`; `max_players = 2`; `409 ALREADY_IN_ROOM` if already waiting or in a match |
| `GET` | `/api/rooms?gameType=&limit=&offset=` | Pure read (no UPDATE). Public waiting rooms, `expires_at > now()`, blocked users excluded, default limit 20, never exposes `roomCode` |
| `GET` | `/api/rooms/{id}` | Participants only; anyone else → `404` |
| `POST` | `/api/rooms/join` | `{ roomCode }` for private rooms |
| `POST` | `/api/rooms/{id}/join` | Public rooms only; private rooms return `404` (code required) |
| `POST` | `/api/rooms/{id}/ready` | `{ ready? }`; toggles/assigns `is_ready`; room becomes `Ready (1)` when both seats are ready |
| `POST` | `/api/rooms/{id}/leave` | Waiting rooms only; host transfers to the remaining participant, or the room becomes `Expired (4)` when empty |
| `DELETE` | `/api/rooms/{id}` | Host only; forbidden while `status = 2` (InProgress) |
| `POST` | `/api/rooms/{id}/start` | Host only; exactly 2 ready participants; creates match + chess state + `active_room_id` atomically |
| `POST` | `/api/rooms/{id}/invite` | Since Rev 2.8: `{ username }`; caller must be a participant (`404`), room Waiting/Ready and not matchmaking (`409`), invitee exists (`404`), not self (`400`), not blocked (`409`), not already in room (`409 ALREADY_IN_ROOM`), room not full (`409`); returns `202` and publishes `RoomInvitedDomainEvent` post-commit (no row written here) |

All room mutations acquire `SELECT ... FOR UPDATE` on the `game_rooms` row inside their
transaction. Non-participants addressing a room by id always receive `404`.

### 5.3 Match endpoints

| Method | Path | Rules |
|---|---|---|
| `POST` | `/api/matches/{id}/moves` | Participant, active, on turn; clock checked **first**; `400 ILLEGAL_MOVE`; `409 WRONG_TURN`, `MATCH_NOT_ACTIVE`, `MATCH_TIMEOUT`, `CONCURRENT_MOVE` |
| `GET` | `/api/matches/{id}` | Participants only; returns stored clocks, `lastMoveAt`, `serverTimeUtc`, plus computed live clocks; lazy timeout check |
| `GET` | `/api/matches/{id}/moves` | `move_number ASC`, SAN + FEN snapshot |
| `POST` | `/api/matches/{id}/draw/offer` | Sets `draw_offered_by_user_id`; `409 DRAW_ALREADY_OFFERED` / `DRAW_OFFER_PENDING` |
| `POST` | `/api/matches/{id}/draw/accept` | Opponent only (`400 NO_DRAW_OFFER`); terminates with `7` |
| `POST` | `/api/matches/{id}/draw/decline` | Opponent only; clears the offer |
| `POST` | `/api/matches/{id}/resign` | Active match → `Completed (2)`, termination `4`, opponent wins |

Every mutation locks `game_matches` (and its `chess_game_states` row) `FOR UPDATE` before
reading status or turn ownership. `match_moves` inserts catch `uq_match_moves_number` → `409
CONCURRENT_MOVE`. A move clears the pending draw offer. When the engine reports a terminal state,
the same transaction sets `status = 2`, `ended_at`, and `is_settled = false`, and clears
`user_connections.active_room_id` for both players.

### 5.4 Time-control contract (`game_rooms.settings`)

```json
{ "timeControl": { "initialMs": 300000, "incrementMs": 0 } }
```

`initialMs` defaults to `300000` (5 minutes), clamped to `10000..3600000`; `incrementMs`
defaults to `0`, clamped to `0..60000`. Both clocks start at `initialMs`. On a move the server
computes `elapsed = now - last_move_at`, deducts it from the mover's clock, adds the increment,
and sets `last_move_at = now`. A mover is timed out when `elapsed >= remaining` (inclusive
boundary), which ends the match with termination `5` before the move is validated. Clients never
submit time.

### 5.5 Termination mapping

| Code | Source |
|---|---|
| `1` Checkmate | engine (checkmate) |
| `4` Resignation | `POST /resign` |
| `5` Timeout | clock check, lazy GET check, cleanup worker |
| `6` DisconnectForfeit | reserved (not emitted in Phase 6) |
| `7` DrawAgreement | accepted draw, insufficient material, 50-move rule, threefold repetition |
| `8` Stalemate | engine (stalemate) |

Threefold repetition is detected from the FEN snapshots in `match_moves.state_snapshot` (Gera
rebuilds the board from FEN, so move history is not kept in memory).

### 5.6 Cleanup worker and disconnect policy

`GamingCleanupWorker` runs every `Gaming:CleanupIntervalSeconds` (default 5 s) and sweeps:

1. Active matches with `last_move_at + active_player_remaining_ms <= now()` → re-locked,
   terminated with `5`, `active_room_id` cleared, `matchEnded` dispatched post-commit.
2. Waiting/Ready rooms with `expires_at <= now()` → re-locked, set to `Expired (4)`,
   `roomStateUpdated` dispatched.

A SignalR disconnect does **not** forfeit; the authoritative clock is the backstop and reason `6`
stays reserved. On reconnect `OnConnectedAsync` re-derives the active room/match from PostgreSQL
and repopulates `user_connections.active_room_id` plus the `room:`/`match:` group membership.

### 5.7 Real-time events (post-commit only)

Groups: `user:<id>` (personal), `room:<id>`, `match:<id>`. `JoinRoom`/`JoinMatch` verify
participation in PostgreSQL before adding the connection; hub methods reject unauthorized joins.

| Event | Payload |
|---|---|
| `roomStateUpdated` | `{ roomId, status, matchId, participantIds }` |
| `matchStarted` | `{ matchId, whitePlayerId, blackPlayerId, initialFen, whiteTimeRemainingMs, blackTimeRemainingMs }` |
| `movePlayed` | `{ matchId, moveNumber, san, newFen, whiteRemainingMs, blackRemainingMs, nextTurnUserId, isCheck, serverTimeUtc }` |
| `drawOffered` | `{ matchId, offeredByUserId }` |
| `drawResolved` | `{ matchId, accepted, resolvedByUserId }` |
| `matchEnded` | `{ matchId, terminationReason, winnerUserId, endedAt }` |

### 5.8 Phase 7 settlement boundary (handoff)

Phase 6 **never** writes `match_results`, XP or ratings (invariants #6/#8). It records accurate
`started_at`, `ended_at`, `move_count`, `is_settled = false`, and publishes
`MatchEndedDomainEvent` (`MatchId`, `RoomId`, `WinnerUserId`, `TerminationReason`) through
`IDomainEventPublisher` after commit. Phase 7 must additionally run an **idempotent** startup and
periodic sweeper over `WHERE status = 2 AND is_settled = false`, applying the settlement procedure
of invariant #8, so a restart can never orphan a finished match.

**Shipped in Revision 2.6 — durable outcome bridge:** `game_matches` intentionally has no
`winner_id`/`termination_reason` columns (§3 is canonical), so the event payload alone cannot
survive a crash between the match-end commit and the settlement handler. `EndMatchAsync` therefore
merges

```sql
UPDATE qahwa.game_rooms
SET settings = settings || '{"outcome": {"winnerUserId": ..., "terminationReason": ..., "endedAt": ...}}'::jsonb
WHERE id = :room_id;
```

in the **same transaction** that flips `status = 2`. The bridge lives in the room's free-form
`settings` object (invariant #8's object-shape CHECK already accepts it — no schema change), and
Settlement — from both the domain-event handler and the sweeper — re-derives winner and
termination **from PostgreSQL only**; the domain-event payload remains a pure trigger hint.
Membership validation (winner/loser ∈ {`player_one_id`, `player_two_id`}) still applies to every
bridged outcome (§4 invariant #8).

### 5.9 Phase 4 completion

Social writes are implemented with canonical pair ordering, a pre-lock self-check (`400`),
`pg_advisory_xact_lock(hashtextextended('qahwa:friendship:' || low || ':' || high, 0))` before
every send/accept/reject/block, `ux_friend_requests_active_pair` `23505 → 409`, and block cascade
(delete friendship + cancel pending requests both directions). Avatars enforce a 2 MB request
limit before ImageSharp decoding, convert to 256×256 WebP with EXIF/IPTC/XMP stripped, store via
`IAvatarStorage` (R2 config-gated; unconfigured → `501 ProblemDetails`), and update
`avatar_key`/`avatar_version` in one transaction. No image bytes are stored in PostgreSQL.

---

## 6. Phase 7 - Progression (Match Settlement, XP, Levels & Elo)

Module: `src/Modules/Progression`. References **only** `Qahwa.BuildingBlocks` and
`Qahwa.Infrastructure` (`QahwaDbContext`) — no module-to-module reference (spec rule #1); the
composition root (`Qahwa.Api`) wires the SignalR notifier and hosts the sweeper. All settlement
mutates only PostgreSQL; the HTTP surface is read-only.

### 6.1 Settlement engine (`ISettlementService.SettleMatchAsync`)

One transaction per attempt, `READ COMMITTED`, in this exact order:

1. **Fast-path read** (optimization only): `status != 2` → `NotEligible`, `is_settled` → `AlreadySettled`. Never authoritative.
2. **Lock `game_matches` `FOR UPDATE`**, re-validate `status = 2 AND is_settled = false` (serializes concurrent settlements of the same match).
3. **Outcome bridge read**: parse `game_rooms.settings.outcome` (§5.8); missing/malformed → `OutcomeUnavailable` (logged `ERROR`, sweeper retries). Validate invariant #8 in memory: draw XOR decisive, winner ∈ participants, termination ∈ `1..6` decisive / `7,8` draw.
4. **Defensive upserts** of missing `player_statistics`/`game_ratings` rows (`ON CONFLICT DO NOTHING`, §2.9 pattern), then lock in ascending `user_id` order: `player_statistics` → `game_ratings` (`FOR UPDATE`, `ORDER BY user_id`) — deterministic order ⇒ no settlement-vs-settlement deadlock.
5. **GATE — first persistent write:** `INSERT INTO match_results (...) ON CONFLICT (match_id) DO NOTHING RETURNING match_id` (executed through ADO.NET so EF cannot wrap it). No row returned → commit is rolled back, zero writes persist. The ordered `FOR UPDATE` reads precede the gate because `match_results` is trigger-immutable and must be inserted exactly once with fully computed values; nothing mutable is written before the gate.
6. **XP ledger:** two `xp_transactions` rows (`source_type` 1/2/3, `xp_after = total_xp + delta`); `ux_xp_transactions_user_match` is the secondary guard.
7. **`player_statistics`** update, SQL-side: counters increment (W/L/D always, even anti-abuse), `total_xp = total_xp + :delta`, `player_level` from `MAX(level) WHERE required_total_xp <= total_xp + :delta`.
8. **`game_ratings`** update, SQL-side: `rating = rating + :delta`, `peak_rating = GREATEST(peak_rating, rating + :delta)`, per-game W/L/D counters.
9. **Gate flip last:** `UPDATE game_matches SET is_settled = TRUE WHERE id = :id AND is_settled = FALSE` (mutable convenience flag, never the authority), commit.
10. **Post-commit dispatch** of `matchSettled` to both players and `levelUp` on increase only; notifier failures are logged and never fail the caller.

Transient failures (`40001`, `40P01`) retry up to 3 times with linear backoff. `match_results` and
`xp_transactions` are never `UPDATE`d/`DELETE`d; no `SET ROLE`, no GUC overrides anywhere.

### 6.2 XP & anti-abuse policy (invariant #6)

| Outcome | XP |
|---|---|
| Win | 50 |
| Draw | 20 |
| Loss | 10 |
| Anti-abuse (`duration_seconds < 15` **OR** `move_count < 4`) | 0 for both players |

Anti-abuse still increments `total_games_played` and W/L/D counters and still writes both ledger
rows (`xp_delta = 0`) plus the `match_results` audit row — only XP and rating change are zeroed.

### 6.3 Elo policy

Fixed `K = 32`, Wikipedia expected score, exact zero-sum by construction: `delta2 = -delta1`
(computed once for seat 1 with `MidpointRounding.AwayFromZero`). Ratings seed at 1200; there is
**no rating floor** (a low-rated loss subtracts the full K-scaled delta). Anti-abuse matches apply
`(0, 0)`.

### 6.4 Levels

`player_level` is always recomputed in SQL from `level_definitions` on the settlement that
changes `total_xp` (seeded curve 1–20; ≥ required XP). `GET /api/progression/levels` serves the
curve verbatim.

### 6.5 Event handler & restart sweeper

- `MatchEndedSettlementHandler : IDomainEventHandler<MatchEndedDomainEvent>` — uses only `MatchId`; the payload is a trigger hint. Handler failures are logged and swallowed by the in-process publisher, so:
- `ProgressionSettlementSweeper` (hosted service) polls `SELECT id FROM game_matches WHERE status = 2 AND is_settled = FALSE ORDER BY ended_at ASC NULLS LAST LIMIT 50` every `Progression:SettlementSweepIntervalSeconds` (default 10, clamp 1–300), with resilient exponential startup backoff while PostgreSQL is unreachable. `Progression:SweeperEnabled = false` disables the periodic timer (tests drive `SweepOnceAsync` explicitly). A `status = 2` row with no bridge (pre-bridge data) logs `ERROR` and stays queued — it cannot be settled without an outcome.

### 6.6 HTTP surface (all GET, authenticated, `auth` rate limit)

| Endpoint | Success | Errors |
|---|---|---|
| `GET /api/progression/me` | `200` `{ userId, playerLevel, title, totalXp, xpIntoCurrentLevel, xpRequiredForNextLevel, xpRemainingToNextLevel, isMaxLevel, totalWins/Losses/GamesPlayed, updatedAt, ratings[] }` | `404 STATS_NOT_FOUND` |
| `GET /api/progression/levels` | `200` `[{ level, requiredTotalXp, title }] ×20` | — |
| `GET /api/progression/leaderboard?gameType&limit&offset` | `200` rank-ordered entries `{ rank, userId, username, displayName, avatarKey, avatarVersion, rating, peakRating, wins/losses/draws/gamesPlayed }` | `400 GAME_TYPE_INVALID` |
| `GET /api/progression/me/transactions?limit&offset` | `200` ledger page `{ id, matchId, sourceType, xpDelta, xpAfter, createdAt }` | `404 STATS_NOT_FOUND` |
| `GET /api/matches/{id}/result` | `200` `MatchResultDto` (participants only) | `404 MATCH_NOT_FOUND` (non-participant/unknown), `409 MATCH_NOT_SETTLED` |

`MatchResultDto.isAntiAbuse` is derived (both `*_xp_awarded = 0` with unchanged ratings).

### 6.7 SignalR events (post-commit, `user:{id}` groups)

| Event | Payload |
|---|---|
| `matchSettled` | `{ matchId, winnerUserId, loserUserId, isDraw, terminationReason, isAntiAbuse, p1RatingBefore/After, p2RatingBefore/After, p1XpAwarded, p2XpAwarded }` |
| `levelUp` | `{ userId, oldLevel, newLevel, title }` — only on increase |

### 6.8 Tests (Revision 2.6)

Unit: XP table, anti-abuse thresholds, zero-sum/AwayFromZero/no-floor Elo, level boundaries,
invariant #8 outcome validation, bridge parser. Integration: full checkmate settlement (gate row,
ledger, aggregates, ratings, zero-sum), anti-abuse (0 XP/rating, counters still counted),
idempotent + concurrent gate (exactly one winner), sweeper orphan recovery, `levelUp` +
`matchSettled` delivery with post-commit ledger ordering, endpoint surface, result-endpoint
404/409 contract. Architecture: existing module-boundary rules cover Progression.

## 7. Phase 8 — Dominoes & Matchmaking (Revision 2.7)

### 7.1 Scope

Gaming additionally owns authoritative Double-Six dominoes and FIFO matchmaking. Both reuse the
Phase 6 room lifecycle, the unified cleanup worker, the Phase 7 settlement bridge and the single
`/hubs/qahwa` hub. No new module project is introduced, so the boundary rules are unchanged:
Gaming references only `Qahwa.BuildingBlocks` and `Qahwa.Infrastructure`.

### 7.2 Hidden-information contract (invariant #4)

`domino_game_states` is never serialized. Every HTTP read and mutation projects through
`DominoEngine.ToPlayerView(state, viewerUserId)`, which is the only place a client-visible domino
shape is built:

| Field | Content |
|---|---|
| `myHand` | the caller's own tiles, canonicalized `[a, b]` pairs |
| `opponentTileCount` | **count only** — never the opponent's tile values |
| `boneyardCount` | **count only** — never boneyard contents or order |
| `boardChain`, `leftOpenEnd`, `rightOpenEnd` | public board state |
| `consecutivePasses`, `currentTurnUserId`, `ruleSet`, `matchId` | public match state |

`dominoMovePlayed` follows the same rule: it carries `boardChain`, the open ends and the two tile
counts, never hands. A non-participant always receives `404`.

### 7.3 Domino endpoints

| Method | Path | Rules |
|---|---|---|
| `POST` | `/api/matches/{id}/moves` | `{ "move": "6\|3>L" }` / `"6\|3>R"` / `"PASS"`; server validates turn, tile ownership, end match and forced draw/pass. `400 INVALID_MOVE_FORMAT` / `ILLEGAL_MOVE`, `409 WRONG_TURN` / `MATCH_NOT_ACTIVE` / `MATCH_TIMEOUT` / `WRONG_GAME_TYPE` |
| `GET` | `/api/matches/{id}/domino` | caller-specific `DominoPlayerViewDto`; `404` for non-participants and non-domino matches |

`DominoMoveResponse` = `{ matchId, moveNumber, notation, turnConsumed, nextTurnUserId, matchEnded,
terminationReason, winnerUserId, view, serverTimeUtc }`. Terminal reasons are `2` (DominoOut) and
`3` (BlockedPips). Turn timeouts use `Gaming:DominoTurnTimeoutMs` (default `60000`, clamped
`10000..3600000`, or the room's `settings.turnTimeoutMs`) and are enforced lazily on read/move and
by `GamingCleanupWorker`. Domino matches settle through the same `MatchEnded` → Progression path as
Chess.

### 7.4 Matchmaking

| Method | Path | Success | Errors |
|---|---|---|---|
| `POST` | `/api/matchmaking/join` | `200` `{ inQueue: false, matched: true, gameType, roomId, matchId }` or `202` `{ inQueue: true, queuePosition, joinedAt }` | `400 INVALID_GAME_TYPE`, `409 ALREADY_IN_QUEUE` / `ALREADY_IN_ROOM`, `503 ROOM_CODE_UNAVAILABLE` |
| `DELETE` | `/api/matchmaking/leave` | `204` (idempotent) | — |
| `GET` | `/api/matchmaking/status` | `200` `MatchmakingStatusResponse` (queue position, or the active matchmaking room/match) | — |

Concurrency and pairing rules:

- One transaction per join holds `SELECT pg_advisory_xact_lock(hashtextextended('qahwa:matchmaking:<gameType>', 0))`,
  so two simultaneous joins can never pair the same waiter twice; the loser simply enqueues.
- Ordering is FIFO by `(joined_at, user_id)`.
- A candidate is skipped when `blocked_users` exists in either direction, and pruned when the
  candidate already holds a waiting room or an active match.
- A pair only forms inside the expanding Elo window: `|r1 - r2| <= max(window(p1), window(p2))`
  where `window(p) = MatchmakingBaseEloWindow + MatchmakingEloWindowStep * floor(waited / MatchmakingEloWindowStepSeconds)`,
  capped at `MatchmakingMaxEloWindow` (defaults `100`, `50`, `15`, `1000`; missing ratings default
  to `1200`).
- The winning transaction creates the room (`visibility = 2`, `status = 2`), both participants
  (`is_ready = true`), the match, the initial Chess/Domino state and the `active_room_id`
  projection, then commits. `matchFound` and `matchStarted` are dispatched only after commit.

### 7.5 Schema migration 0001

`database/migrations/0001_matchmaking_queue.sql` (idempotent) adds:

```sql
CREATE TABLE IF NOT EXISTS qahwa.matchmaking_queue (
    user_id   UUID PRIMARY KEY REFERENCES qahwa.users(id) ON DELETE CASCADE,
    game_type SMALLINT NOT NULL CHECK (game_type IN (1, 2)),
    joined_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS ix_matchmaking_queue_game_joined
    ON qahwa.matchmaking_queue (game_type, joined_at ASC);
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE qahwa.matchmaking_queue TO qahwa_app;
```

The runner applies pending scripts in filename order and records `version`, `script_name`,
SHA-256 `checksum` and `applied_at` in `qahwa_schema_migrations`; an altered checksum fails fast.
`database/init/01_schema.sql` (§3) remains byte-identical and is still the only initializer for a
fresh database — `SchemaContractTests` asserts the canonical 25 tables plus `matchmaking_queue`,
its columns, key order, cascade FK and full `qahwa_app` DML grant.

### 7.6 Progression read addition

| Endpoint | Success | Errors |
|---|---|---|
| `GET /api/progression/users/{username}` | `200` `{ userId, username, displayName, avatarKey, avatarVersion, playerLevel, title, totalXp, totalWins/Losses/Draws/GamesPlayed, ratings[] }` | `400 USERNAME_INVALID`, `404 USER_NOT_FOUND` (unknown username **or** a block in either direction) |

Lookup is case-insensitive through `users.normalized_username`. Nothing account-scoped (email,
sessions, ledger) is exposed.

### 7.7 SignalR events (post-commit)

| Event | Group | Payload |
|---|---|---|
| `matchFound` | `user:{id}` | `{ roomId, matchId, gameType, opponentUserId }` |
| `dominoMovePlayed` | `match:{id}` | `{ matchId, moveNumber, playerId, moveNotation, boardChain, leftOpenEnd, rightOpenEnd, boneyardCount, playerOneTileCount, playerTwoTileCount, nextTurnUserId, serverTimeUtc }` |

### 7.8 Tests (Revision 2.7)

Unit: domino engine rules (deal, play, draw, pass, blocked pips, domino out) and
`ToPlayerView_NeverLeaksOpponentHandOrBoneyardTiles`; Elo window expansion, cap, non-positive
interval and compatibility boundaries. Integration: matchmaking join/leave/status lifecycle
(idempotent re-join, cross-game `409`, in-room `409`), FIFO pairing that skips blocked users,
concurrent joins never double-pairing, post-commit `matchFound` delivery, domino room creation,
`GET /api/progression/users/{username}` incl. case-insensitive lookup and bidirectional block
masking, plus the migration column/index/grant/cascade contract. Architecture: unchanged
module-boundary rules (zero module-to-module references).

## 8. Phase 9 — Notifications, Email OTP, Admin & Daily Bonus (Revision 2.8)

### 8.1 Scope

The `Qahwa.Modules.Notifications` project joins the modular monolith (referencing only
`Qahwa.BuildingBlocks` and `Qahwa.Infrastructure`). Identity gains email verification and password
lifecycle endpoints; a config-gated Admin module and the Progression daily bonus complete the
phase. No table, column, index or grant is added — `notifications`, `verification_codes` and
`xp_transactions` already exist in §3 with the required DML grants.

### 8.2 Notifications

Domain events (published post-commit, consumed without module-to-module references):

| Event | Publisher | Notification |
|---|---|---|
| `FriendRequestSentDomainEvent` | Social | Type `1` to the addressee, actor = requester |
| `FriendRequestAcceptedDomainEvent` | Social | Type `2` to the requester, actor = addressee |
| `RoomInvitedDomainEvent` | Gaming | Type `3` to the invitee, actor = inviter, payload `{ roomId, roomCode, gameType }` |
| `MatchEndedDomainEvent` | Gaming | Type `4` to **both** participants; winner/draw/termination from `game_rooms.settings.outcome` |
| `LevelUpDomainEvent` | Progression settlement | Type `5` to the player, payload `{ oldLevel, newLevel, title }` |

Handlers are triggered only after the primary transaction committed, never notify a user about
their own action, and are wrapped so notification failures are logged and never fail the
originating operation. `payload` is always a JSON object (schema check).

HTTP surface (authenticated, `auth` rate limit):

| Method | Path | Contract |
|---|---|---|
| `GET` | `/api/notifications?before=&limit=20` | Keyset `id < before`, newest first, `limit` clamped `1..50`; `200 { items, unreadCount, hasMore }`; items include `actorUsername`/`actorAvatarKey` |
| `GET` | `/api/notifications/unread-count` | `200 { count }` |
| `POST` | `/api/notifications/{id}/read` | Owner only; idempotent `204`; `404` when missing or owned by another user |
| `POST` | `/api/notifications/read-all` | `200 { updated }`; sets `is_read = true, read_at = now` |

Post-commit SignalR pushes to `user:{id}`: `notificationCreated { id, type, actorId,
actorUsername, payload, createdAt, unreadCount }`, `notificationRead { id, readAt,
unreadCount }`, `notificationReadAll { updated, unreadCount: 0 }`.

### 8.3 Email OTP (`verification_codes`)

- Six numeric digits; only the lowercase 64-char SHA-256 hex digest is stored. Raw codes are
  never persisted or logged.
- Expiry 10 minutes via `IClock`. Purpose `1` = email verification, `2` = password reset.
- Issuance runs in one transaction: a live code younger than 60 s → `429 OTP_RESEND_COOLDOWN`;
  otherwise `UPDATE ... SET revoked_at = now()` for all active rows of the purpose **before**
  inserting, with one `23505` retry backstop.
- Consumption locks the live row `FOR UPDATE`: expired → `400 OTP_EXPIRED`; wrong → increments
  `attempt_count`, commits, `400 OTP_INVALID`, revoking at five attempts; valid → `consumed_at`
  is set in the same transaction as the caller's state change.

| Method | Path | Contract |
|---|---|---|
| `POST` | `/api/auth/verification/email/request` | Authenticated; already verified → `200` no-op, else `202` |
| `POST` | `/api/auth/verification/email/confirm` | `{ code }`; sets `users.email_verified = true`, `204` |
| `POST` | `/api/auth/password/forgot` | Anonymous; `{ identifier }`; always `202` (anti-enumeration) |
| `POST` | `/api/auth/password/forgot/confirm` | Anonymous; `{ identifier, code, newPassword }`; updates the Argon2id hash, revokes **all** sessions and refresh tokens, aborts live SignalR transports, `204` |
| `POST` | `/api/auth/password/change` | Authenticated; `{ currentPassword, newPassword }`; wrong current → `400`; revokes all **other** sessions/refresh tokens and their transports, keeps the caller's session, `204` |

`IEmailSender` lives in Infrastructure: SMTP when `Email:Smtp:Enabled` and `Host` are set, a
development file outbox (`Email:DevOutboxPath`, default `%TEMP%/qahwa-email-outbox`) otherwise in
Development, and `503 EMAIL_NOT_CONFIGURED` in Production without SMTP. Integration tests replace
it with an in-memory capture.

### 8.4 Config-based admin (`admin` policy)

`AdminAuthorizationHandler` matches `ClaimTypes.Name` / `username` against `Admin:Usernames`
(case-insensitive). Every endpoint below requires the policy and the `auth` rate limit; non-admins
receive `403`.

| Method | Path | Contract |
|---|---|---|
| `GET` | `/api/admin/stats` | `{ users, activeMatches, unsettledMatches, notificationsUnread, matchesToday, otpCodesLive }` |
| `GET` | `/api/admin/users?query=&limit=&offset=` | Substring search on `normalized_username` / `display_name`; items carry level, XP and ratings |
| `POST` | `/api/admin/users/{id}/verify-email` | `204`; `404` unknown; structured `[Audit]` log |
| `POST` | `/api/admin/users/{id}/xp` | `{ delta, reason }`; `delta ∈ [-10000, 10000]` and non-zero, non-empty reason; per-user `pg_advisory_xact_lock(hashtextextended('qahwa:xp:' || user_id, 0))`; ledger row `source_type = 5`, `match_id = NULL`; negative result → `400 INSUFFICIENT_XP`; `200 { totalXp, playerLevel, xpDelta }` + `[Audit]` |

### 8.5 Daily bonus (Progression)

`POST /api/progression/daily-bonus` awards `Progression:DailyBonusXp` (default 25, clamped
`0..1000`) at most once per UTC day. A per-user `pg_advisory_xact_lock` serializes claims; the
immutable `xp_transactions` row (`source_type = 4`, `match_id = NULL`) is the claim marker,
checked with `created_at >= date_trunc('day', now() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'`.
Success returns `200 { xpAwarded, totalXp, playerLevel, nextAvailableAt }` and pushes
`dailyBonusClaimed` post-commit; replay returns `409` with `code = ALREADY_CLAIMED` and
`nextAvailableAt` (next UTC midnight).

### 8.6 Startup migration runner

Between `builder.Build()` and `app.Run()`, the API resolves a scoped `MigrationRunner`:

- `Database:ApplyMigrationsOnStartup` (default `true`) → `ApplyPendingAsync()` before verification.
- `VerifyChecksumsAsync()` always runs; transient PostgreSQL connection failures retry with
  exponential backoff (six attempts).
- The runner is written for the least-privileged application identity: the happy path performs
  **reads only** (`to_regclass` probe of `qahwa_schema_migrations`, applied versions, checksums).
  PostgreSQL checks ACLs before object existence, so an unconditional `CREATE ... IF NOT EXISTS`
  fails with `42501` under `qahwa_app` even when every object is already present.
- DDL runs only when `qahwa_schema_migrations` does not exist yet (uninitialized database) and needs
  owner rights; whoever creates the table also `GRANT`s the application role access to it, mirroring
  `database/migrations/0000_create_migration_history.sql`.
- The database is never auto-created. SQLSTATE `42501` (least-privilege `qahwa_app` with pending DDL
  it cannot apply, or a history table it cannot read) and exhausted retries log `CRITICAL` with
  remediation and fail fast.

A regression test boots a container initialized only with `database/init/01_schema.sql`, starts the
real host, asserts `to_regclass('qahwa.matchmaking_queue')` is non-null, and joins the matchmaking
queue. Two least-privilege tests pin the contract under `qahwa_app`: an already-migrated database
verifies with reads only, and pending migrations fail fast with `42501` (the owner-run bootstrap
script grants the app role read access to history).

### 8.7 Tests (Revision 2.8)

Unit: OTP generation/hash/constant-time match, notification self-skip policy, daily-bonus UTC
boundary, admin authorization (case-insensitive/blank config/anonymous), development file sender.
Integration: friend-request/accepted notifications and paging/read/read-all/cross-user `404`,
`notificationCreated` SignalR push, match-result and level-up notifications, room invite and its
guards, OTP cooldown/lockout/confirm and already-verified no-op, forgot anti-enumeration + reset
revoking every session, password change keeping the current session, admin `403`/`200`,
force-verify, XP adjustment incl. `INSUFFICIENT_XP`, daily-bonus claim + same-day `409`, the
fresh-schema startup migration test, and least-privilege startup (fully migrated database verifies
under `qahwa_app` with reads only; pending migrations fail with `42501`; the owner bootstrap
script grants history read access). Architecture: the Notifications and Admin projects obey the
zero-cross-module dependency rules.
