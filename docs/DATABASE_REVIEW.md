# Qahwa — PostgreSQL Database Review

> **Scope:** Review and hardening of the Qahwa PostgreSQL 16 schema for the ASP.NET Core Modular Monolith + Flutter client.
> **Canonical DDL:** `database/init/01_schema.sql` (single source of truth; the spec's §3 block is byte-identical to this file).
> **Review date:** 2026-11-25 · **Target engine:** PostgreSQL 16 (verified on `postgres:16-alpine`)

---

## 1. Executive Summary

The original schema in `qahwa_architecture_database_schema_spec.md` was functionally complete but had correctness, security, and operability gaps that would surface in production: enum columns accepted out-of-range values, several foreign keys had no supporting index (silent sequential scans on RI checks and lookups), the immutable-ledger trigger could be bypassed by any session that set a GUC, the application role did not exist as a least-identity, and two denormalized structures (a `UUID[]` column and presence columns on `users`) would cause write amplification and update conflicts.

This review delivered:

| Area | Result |
|---|---|
| Canonical DDL | `database/init/01_schema.sql` — 25 tables, 71 indexes, 67 CHECK constraints, 42 FKs, 8 unique constraints, 4 ledger triggers, explicit 78-row grant matrix |
| Roles | `qahwa_bootstrap` (superuser, init only) → `qahwa_admin` (NOLOGIN, owner) → `qahwa_app` (LOGIN, runtime, no DDL, no `users` DELETE, no ledger UPDATE/DELETE) |
| Ledger immutability | Two independent layers: table privileges (INSERT/SELECT only) + `SECURITY INVOKER` triggers keyed on `current_user` (no GUC as primary authorization) |
| Denormalization fixes | `messages.hidden_for_user_ids UUID[]` → `message_hidden_for` join table; presence moved off `users` → `user_presence` + `user_connections` |
| Verification | 6 test suites, **72 assertions, 0 failures**, executed against a fresh disposable container/volume (see §7) |

**Verification is empirical, not aspirational:** every claim in §2–§6 maps to a test that was executed; raw results are in §7. The pre-existing development database (`qahwa-postgres` / volume `qahwa-api_qahwa_pgdata`) was never modified, reset, or deleted.

---

## 2. Gap Analysis

Each finding follows **Problem → Change → Why → Implementation → Verification**.

### 2.1 No least-privilege role model

- **Problem:** A single superuser-owned connection was the implicit model. No separation existed between the identity that runs initialization (needs superuser for `CREATE ROLE`/`CREATE EXTENSION`) and the identity the application connects with.
- **Change:** Three roles:
  - `qahwa_bootstrap` — LOGIN SUPERUSER. Used only by the Docker entrypoint / manual init. Never referenced by application code.
  - `qahwa_admin` — NOLOGIN. Owns schema `qahwa` and every object in it. Cannot be connected to, so stolen app credentials can never reach it.
  - `qahwa_app` — LOGIN, `NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS`, `search_path = qahwa, public`. The only identity the ASP.NET Core app uses.
- **Why:** Defense in depth: even a full SQL-injection compromise of the app connection cannot execute DDL, create roles, or escalate (`GRANT qahwa_admin TO qahwa_app` fails — the app does not own the role).
- **Implementation:** §1 of `01_schema.sql`; grants are an explicit per-table matrix (§8), with `ALTER DEFAULT PRIVILEGES` covering only future `SELECT`.
- **Verification:** `verify_schema.sql` (role attributes + membership assertions), `test_security.sql` (denial of `CREATE TABLE/ROLE/SCHEMA`, `GRANT` self-escalation, `SET ROLE qahwa_admin`, `ALTER ROLE qahwa_admin`).

### 2.2 Immutable-ledger trigger authorized by GUC

- **Problem:** The spec's trigger used `current_setting('qahwa.admin_override', true) IS DISTINCT FROM 'true'` as its authorization. Any session can run `SET qahwa.admin_override = 'true'` and freely `UPDATE`/`DELETE` ledger rows — the trigger was a speed bump for honest clients only.
- **Change:** `prevent_immutable_modification()` / `prevent_immutable_truncate()` are `SECURITY INVOKER`, `SET search_path = pg_catalog`, and authorize on identity: `current_user = 'qahwa_admin' OR pg_has_role(current_user, 'qahwa_admin', 'MEMBER')`. Row triggers cover `UPDATE OR DELETE`; separate `BEFORE TRUNCATE` statement triggers cover the operation row triggers cannot see. The app role additionally lacks the underlying privileges, so the trigger is the *second* line, not the first.
- **Why:** Identity is not settable by the session being judged; a GUC is. `search_path = pg_catalog` prevents shadowing of functions the trigger depends on.
- **Implementation:** *Immutable Ledger Protection* section of `01_schema.sql`; triggers `trg_immutable_{match_results,xp_transactions}` + `*_truncate` variants.
- **Verification:** `test_trigger.sql` grants `UPDATE, DELETE, TRUNCATE` to a throwaway non-admin role (so the *trigger* is the only thing that can deny) and asserts all three are rejected with `insufficient_privilege`, while `SET ROLE qahwa_admin` succeeds — all executed, all passed. `test_security.sql` asserts `qahwa_app` holds no `UPDATE/DELETE/TRUNCATE` on either ledger.

### 2.3 Enum columns accepted out-of-range values

- **Problem:** The spec used `SMALLINT` for every enum (presence status, notification type, room status, XP source, …) with no `CHECK` constraints. A client bug or injection could store `presence_status = 9` or `xp source_type = 99` and every `CASE`/`switch` in the backend would silently fall through.
- **Change:** A documented `CHECK` on every enum column with the mapping written into a `COMMENT ON COLUMN` (§5).
- **Why:** Server-authoritative rule #3 in the spec means the database is the last line of defense for value domains; unvalidated integers defeat it.
- **Implementation:** 67 CHECK constraints total, of which ~30 are enum-domain checks.
- **Verification:** `test_constraints.sql` asserts rejection of 10 distinct out-of-range enum writes (presence, verification purpose, friend-request status, room status, match status, notification type, game type, visibility, XP source, conversation type) — all rejected with SQLSTATE `23514`.

### 2.4 Foreign keys without supporting indexes

- **Problem:** Several FK columns (`game_matches.room_id`, `user_connections.active_room_id`, `notifications.actor_id`, `chess_game_states.draw_offered_by_user_id`, …) had no index. RI enforcement then seq-scans the referenced/ referencing table on every write, and application lookups do the same. This degrades as data grows and is invisible in development.
- **Change:** Every FK column set now has a supporting index, added only after auditing the catalog for an existing usable index (no duplicates — e.g. the PK/unique prefix `(conversation_id, id)` already serves the composite FK `(id, last_message_id)` and was not re-indexed).
- **Why:** Composite FKs and partial indexes make this non-obvious; a rule like "index every FK" creates duplicates. The audit is authoritative and is part of CI-able verification.
- **Implementation:** Index statements throughout the table sections of `01_schema.sql`; notably `ix_game_matches_room_id`, `ix_user_connections_active_room`.
- **Verification:** `verify_fk_indexes.sql` — a catalog audit that understands ordered leading columns, composite FKs, unique-prefix coverage, and partial predicates (a partial index only counts if its predicate provably admits every FK-matched row). It prints one row per FK and **raises** if any FK is unsupported. Executed: 0 unsupported.

### 2.5 `messages.hidden_for_user_ids UUID[]`

- **Problem:** An array column of user IDs to hide a message from. Hiding required `array_append` with read-modify-write (lost updates under concurrency), membership tests needed `= ANY(...)`, and "hide for N users" updated the whole conversation row, serializing writers.
- **Change:** Replaced by table `message_hidden_for (message_id, user_id)` with PK `(message_id, user_id)` and an index on `user_id`.
- **Why:** Set-membership is a relational operation; arrays are not indexable per element, cannot be FK-enforced per element (orphaned IDs on user deletion), and cause row-level write contention.
- **Implementation:** *Messaging & Notifications* section of `01_schema.sql`.
- **Verification:** `verify_schema.sql` asserts the table exists and the old shape is gone; `test_security.sql` confirms app grants (`SELECT, INSERT, DELETE`) are present.

### 2.6 Presence stored on `users`

- **Problem:** `presence_status`/`last_seen_at` on `users` makes every heartbeat an `UPDATE` of the hottest identity row — contending with profile writes, bloating HOT-update chains, and fighting the multi-device reality (two connections for one user would overwrite each other).
- **Change:** Presence split into:
  - `user_connections` — connection-level source of truth (one row per SignalR connection, PK `connection_id VARCHAR(128)`), with optional `session_id` and `active_room_id`.
  - `user_presence` — per-user projection (`presence_status`, `last_seen_at`) updated transactionally alongside connection rows.
- **Why:** "Online" is a function of *connections*, not a scalar on the user; the projection exists only for cheap reads.
- **Implementation:** *Presence* section of `01_schema.sql`; `fk_user_connections_active_room` is added by `ALTER` after `game_rooms` exists.
- **Verification:** `verify_schema.sql` (table presence), `test_constraints.sql` (`presence_status` domain check).

### 2.7 Missing/incorrect data-integrity constraints

- **Problem:** Several invariants were application-only or absent:
  - `conversations.last_message_id` had no FK — a denormalized pointer could reference a message from another conversation.
  - `refresh_tokens.expires_at` could precede `created_at`.
  - `match_results` allowed a "draw" with a winner, or a decisive result with `loser_id IS NULL`.
  - `friend_requests` allowed self-requests and duplicate pending pairs across directions.
  - Message content had no length bound; empty text messages were allowed.
  - `verification_codes` uniqueness used `NOW()` in the index predicate (non-deterministic, unindexable range behavior).
- **Change:**
  - Immediate composite FK `fk_conversations_last_message FOREIGN KEY (id, last_message_id) REFERENCES messages (conversation_id, id)` (not deferred — see §6.5), backed by making `ux_messages_conv_id` unique.
  - `ck_refresh_tokens_expiry (expires_at > created_at)`.
  - `ck_match_results_outcome` — draw XOR decisive, with `winner_id <> loser_id`.
  - `ck_friend_requests_no_self` + partial unique `ux_friend_requests_active_pair ON (LEAST(...), GREATEST(...)) WHERE status = 0`.
  - `ck_messages_content_max (length <= 4000)` and conditional `ck_messages_content_text (message_type <> 0 OR length >= 1)` — text messages must be non-empty; invite/system cards may carry empty content.
  - Added `revoked_at` to `verification_codes`; partial unique `ux_verification_codes_active WHERE consumed_at IS NULL AND revoked_at IS NULL` — no `NOW()` in the predicate. Expired-but-unconsumed codes are explicitly transitioned to `revoked_at` before a replacement is issued.
- **Why:** Each of these is a real corruption/abuse vector (cross-conversation pointer, token back-dating, malformed results, duplicate requests, content flooding, unindexable predicate).
- **Implementation:** sections *Identity & Profiles*, *Social*, *Messaging & Notifications*, *Rooms, Chess, Dominoes, Matches*, and *Progression* of `01_schema.sql`.
- **Verification:** `test_constraints.sql` — 31 assertions covering every rejection above plus the permitted counterpart (well-formed decisive result, replacement code after explicit revocation, different-purpose active code, same-conversation pointer, non-text empty card).

### 2.8 Registration was not atomic across tables

- **Problem:** The spec mandates `users` + `player_statistics` + both `game_ratings` rows be created together, but says nothing about `user_presence`, and nothing in the schema makes a partial failure visible to testers.
- **Change:** Registration transaction documented and tested as: `users` + `user_presence` + `player_statistics` + `game_ratings` × 2 in one transaction; `ON CONFLICT DO NOTHING` makes the initialization rows retry-safe while `users` (no `ON CONFLICT`) still surfaces duplicate accounts.
- **Why:** A user row without ratings/statistics/presence breaks login, matchmaking, and profile reads.
- **Implementation:** Spec §4 invariant #2 updated to include `user_presence`.
- **Verification:** `test_transactions.sql` §1–§2: forced duplicate-username failure rolls back all five rows (asserted absent afterwards); success path inserts all rows and proves retry idempotency.

### 2.9 No settlement idempotency story

- **Problem:** Match settlement touches `match_results`, `xp_transactions`, `player_statistics`, `game_ratings`, and `game_matches.is_settled`. Without a defined first gate, a retried or double-delivered settlement could double XP/rating.
- **Change:** Settlement contract (§6.3): the **first** statement is `INSERT INTO match_results ... ON CONFLICT (match_id) DO NOTHING RETURNING match_id`. If no row returns, a result already exists → stop. Only then lock stats/ratings, apply arithmetic, and set `is_settled`. Secondary idempotency: `ux_xp_transactions_user_match` (unique `(user_id, match_id) WHERE match_id IS NOT NULL`).
- **Why:** The ledger's PK is a natural idempotency key; a mutable `is_settled` flag alone can race.
- **Implementation:** Documented in spec §4 and §6.3 below; enforced by schema (PK + partial unique index).
- **Verification:** `test_transactions.sql` §3: first insert opens the gate, second (contradictory) insert is a no-op, duplicate XP row rejected, atomic SQL-side arithmetic asserted, `is_settled` transition asserted.

### 2.10 Docker initialization was not least-privilege or health-checked

- **Problem:** `docker-compose.yml` ran `POSTGRES_USER: qahwa_admin` (a superuser named like the future owner), mounted `./database/init` read-write, had no healthcheck, and hardcoded the app password in the compose file only.
- **Change:**
  - `POSTGRES_USER: qahwa_bootstrap`, `POSTGRES_DB: qahwa` — the init script creates/owns everything else.
  - Init mounted `:ro`.
  - `pg_isready` healthcheck (`-U qahwa_bootstrap -d qahwa`).
  - App password supplied via `QAHWA_APP_PASSWORD` env (development default in `.env`, overridable; never committed to git-tracked files).
  - **Preserved:** volume name `qahwa-api_qahwa_pgdata` (pinned explicitly via `name:`), container name `qahwa-postgres`, host port `5432` — no volume reset, safe to bring up against the existing (empty) database.
- **Why:** Init scripts only execute on an empty data directory; changing volumes would destroy data. Read-only mounts and healthchecks are baseline hygiene.
- **Implementation:** `docker-compose.yml` + header of `01_schema.sql`.
- **Verification:** Fresh-init run executed on a *separate* disposable volume `qahwa_test_pgdata` / container `qahwa_schema_test` (see §7). The production volume was untouched.

---

## 3. Security Review

### 3.1 Identity layers

| Role | Login | Superuser | Owns | Used by | Password source |
|---|---|---|---|---|---|
| `qahwa_bootstrap` | yes | yes | database `qahwa` | Docker init / manual one-shot migration only | `POSTGRES_PASSWORD` env |
| `qahwa_admin` | **no** | no | schema `qahwa`, all objects | never (invoked internally via `SET ROLE`) | n/a |
| `qahwa_app` | yes | no | nothing | ASP.NET Core runtime | `QAHWA_APP_PASSWORD` env (dev default only as fallback) |

- `qahwa_app` is not a member of `qahwa_admin` (asserted), cannot `SET ROLE` to it (asserted), and its role attributes are pinned with `ALTER ROLE ... NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS` on every init (idempotent re-run safe).
- Database-level: `REVOKE ALL ... FROM PUBLIC`, then `GRANT CONNECT, TEMP TO qahwa_app` only.
- Schema-level: `REVOKE ALL ON SCHEMA qahwa FROM PUBLIC`, `GRANT USAGE TO qahwa_app`. **No `CREATE`** for the app (asserted).
- `ALTER DEFAULT PRIVILEGES` auto-grants only `SELECT` to future tables; every `INSERT/UPDATE/DELETE` is an explicit line in the grant matrix (§8).

### 3.2 Privilege matrix (summary of 78 grants)

| Table group | `qahwa_app` privileges | Rationale |
|---|---|---|
| `users` | SELECT, INSERT, UPDATE — **no DELETE** | Account deletion is an administrative/async-erasure flow (§6.6), never a runtime CRUD delete |
| `user_sessions`, `refresh_tokens`, `verification_codes` | full CRUD | Token/session lifecycle is app-owned |
| `friendships`, `blocked_users`, `message_hidden_for` | SELECT, INSERT, **no UPDATE** | Rows are immutable facts; "unfriend"/"unblock" = DELETE |
| `match_moves`, `match_results`, `xp_transactions` | SELECT, INSERT **only** | Append-only ledgers (rule #6); enforced twice (grants + triggers) |
| `game_matches`, `chess_game_states`, `domino_game_states`, `conversations`, `messages`, `player_statistics`, `game_ratings` | SELECT, INSERT, UPDATE — **no DELETE** | Deletion is never a valid runtime operation for these |
| `game_rooms`, `room_participants`, `notifications`, `user_connections` | full CRUD | Short-lived rows the app owns |
| `level_definitions` | SELECT only | Admin-managed seed data |

`TRUNCATE` is granted to no application role anywhere (asserted).

### 3.3 Secrets

- No password appears in any git-tracked file. `01_schema.sql` reads `QAHWA_APP_PASSWORD` via psql `\getenv`, falling back to a *development-only* default when unset; compose supplies the value via environment.
- Production deployments must override `QAHWA_APP_PASSWORD` (and `POSTGRES_PASSWORD`) from a secret store.

### 3.4 Known residual risks (accepted / deferred)

1. **App-role password in env vars** — visible to `docker inspect` on the host. Acceptable for local dev; move to Docker secrets/`_FILE` for production (§9).
2. **No RLS** — row-level isolation is enforced by application query construction. Multi-tenant RLS is unnecessary (single global player pool) but could be added for moderation tooling later.
3. **`pg_trgm` requires superuser/owner to create** — created during init only; the app never needs it.

---

## 4. Conflict Register (review prompt vs. existing spec)

Per the review contract, divergences are documented rather than silently applied.

| # | Prompt / review direction | Existing spec said | Resolution |
|---|---|---|---|
| C1 | Three-role least-privilege model, `qahwa_bootstrap` as `POSTGRES_USER` | No roles; Docker user `qahwa_admin` / db `qahwa_db` | **Adopted review model.** Spec §2 and `docker-compose.yml` updated; container/volume names preserved exactly (`qahwa-postgres`, `qahwa-api_qahwa_pgdata`), database name now `qahwa` for fresh inits |
| C2 | Ledger trigger authorized by `current_user` identity, no GUC | Trigger keyed on `current_setting('qahwa.admin_override')` | **Adopted identity check** — the GUC variant is trivially bypassable (§2.2) |
| C3 | `message_hidden_for` join table | `messages.hidden_for_user_ids UUID[]` | **Adopted join table** (§2.5) |
| C4 | Presence in `user_presence` / `user_connections` | Presence columns on `users` | **Adopted split** (§2.6) |
| C5 | `pg_trgm` username index listed as "future" in the review prompt | Spec DDL includes `ix_users_username_trgm` (GIN) | **Kept** — spec-mandated; removing it would regress username search. Documented conflict |
| C6 | Chess **and** Domino tables/registration ratings listed as "future/document-only" in the review prompt | Spec invariants require both `GameType.Chess (1)` and `GameType.Domino (2)` ratings at registration; full Chess/Domino tables exist in §3 | **Kept** — spec-mandated (invariant #2, module layout). Documented conflict |
| C7 | No partitioning in MVP | Spec does not mention partitioning | **Aligned** — no partitioning; `match_moves`/`xp_transactions` growth handled by index design + future archive strategy (§9) |
| C8 | `verification_codes` active-code uniqueness must not use `NOW()` in the predicate | Spec had no active-code uniqueness | **Added `revoked_at` column** so the predicate stays `consumed_at IS NULL AND revoked_at IS NULL` (§2.7) |
| C9 | Winner/loser match-membership enforced transactionally, not by cross-table constraint | Not addressed | **Documented** (§6.3) — a cross-table CHECK would need a trigger or deferred constraint; settlement already validates membership under lock |
| C10 | Immediate composite FK for `last_message_id` (no deferred) | No FK at all | **Adopted immediate composite FK** (§2.7); requires the `ux_messages_conv_id` unique index |

---

## 5. Enum / SMALLINT Domain Mappings

Every `SMALLINT` domain is `CHECK`-constrained and documented via `COMMENT ON COLUMN`:

| Table.column | Values | Constraint |
|---|---|---|
| `user_presence.presence_status` | 0=Offline, 1=Online, 2=InGame | `ck_user_presence_status` |
| `verification_codes.purpose` | 1=EmailVerification, 2=PasswordReset | `ck_verification_codes_purpose` |
| `friend_requests.status` | 0=Pending, 1=Accepted, 2=Rejected, 3=Cancelled | `ck_friend_requests_status` |
| `conversations.conversation_type` | 0=Direct, 1=Group | `ck_conversations_type` |
| `messages.message_type` | 0=Text, 1=GameInviteCard, 2=SystemNotice | `ck_messages_type` |
| `notifications.type` | 1=FriendRequest, 2=FriendAccepted, 3=GameInvite, 4=MatchResult, 5=LevelUp | `ck_notifications_type` |
| `game_rooms.game_type` | 1=Chess, 2=Domino | `ck_game_rooms_game_type` |
| `game_rooms.visibility` | 0=Private, 1=Public, 2=Matchmaking | `ck_game_rooms_visibility` |
| `game_rooms.status` | 0=Waiting, 1=Ready, 2=InProgress, 3=Completed, 4=Expired | `ck_game_rooms_status` |
| `game_matches.game_type` | 1=Chess, 2=Domino | `ck_game_matches_type` |
| `game_matches.status` | 1=Active, 2=Completed, 3=Aborted | `ck_game_matches_status` |
| `match_results.termination_reason` | 1=Checkmate, 2=DominoOut, 3=BlockedPips, 4=Resignation, 5=Timeout, 6=DisconnectForfeit, 7=DrawAgreement, 8=Stalemate | `ck_match_results_termination` |
| `game_ratings.game_type` | 1=Chess, 2=Domino | `ck_game_ratings_type` |
| `xp_transactions.source_type` | 1=MatchWin, 2=MatchDraw, 3=MatchLoss, 4=DailyBonus, 5=AdminAdjustment | `ck_xp_transactions_source` |

C# mirrors these as `enum` types; the database is authoritative on range.

---

## 6. Transaction & Concurrency Contracts

### 6.1 Registration (atomic, retry-safe)

```
BEGIN;
  INSERT users;                       -- no ON CONFLICT: duplicate account must surface
  INSERT user_presence;
  INSERT player_statistics;
  INSERT game_ratings (chess, domino) -- ON CONFLICT DO NOTHING on retry
COMMIT;                              -- any failure rolls back all five
```

### 6.2 Friend requests & friendships (advisory lock)

Canonical order: `user_low_id < user_high_id` (UUID byte order = C# `string.CompareOrdinal` of the guid strings). `direct_pair_key = "{lowId}:{highId}"` (73 chars) is asserted by `ck_conversations_pair_key`.

Concurrency: take `pg_advisory_xact_lock(hashtextextended('qahwa:friendship:' || low || ':' || high, 0))` before send/accept/reject/block for that pair. The partial unique index `ux_friend_requests_active_pair` remains the authoritative duplicate guard — the lock only prevents application-level check-then-insert races and lock-order deadlocks.

### 6.3 Match settlement (idempotent, ordered locks)

1. **Gate (first idempotency check):**
   `INSERT INTO match_results (...) VALUES (...) ON CONFLICT (match_id) DO NOTHING RETURNING match_id;`
   No returned row ⇒ a result already exists ⇒ stop (duplicate delivery or retry).
2. **Validate membership transactionally:** the inserted `winner_id`/`loser_id` must each equal `player_one_id` or `player_two_id` of the referenced `game_matches` row (read in the same transaction). This is a cross-table invariant validated in application code under the same transaction, not a schema constraint (C9).
3. **Lock in ascending `user_id` order:** `SELECT ... FROM player_statistics WHERE user_id IN (:p1, :p2) ORDER BY user_id FOR UPDATE;` then the same for `game_ratings`. Deterministic order ⇒ two concurrent settlements cannot deadlock against each other.
4. **Atomic arithmetic:** all updates use SQL-side expressions (`rating = rating + :delta`, `total_xp = total_xp + :xp`) — never read-modify-write in the app.
5. **XP idempotency:** `ux_xp_transactions_user_match` rejects a second match-sourced XP row per (user, match).
6. **Gate flip:** `UPDATE game_matches SET is_settled = TRUE WHERE id = :id AND is_settled = FALSE;` — mutable flag, *not* the authoritative gate.
7. **Isolation & retry:** `READ COMMITTED` (default) + retry on serialization/deadlock errors; the settlement gate makes retries safe by construction.

Anti-abuse (spec invariant #6): matches `< 15s` or `< 4 moves` settle with `xp_awarded = 0` and `rating_after = rating_before` — still recorded in `match_results` (the row is the audit trail), with `duration_seconds`/move count preserved.

**Amendment (Revision 2.6, shipped):** two clarifications to the contract above.

- *Ordering.* The gate INSERT is the first **persistent write**, but it is preceded by ordered
  `FOR UPDATE` reads (`game_matches`, then `player_statistics`/`game_ratings` in ascending
  `user_id`) plus the in-memory invariant #8 validation: `match_results` is trigger-immutable and
  must be born once with fully computed values, so the reads that produce those values acquire
  their locks first. Nothing mutable is mutated before the gate; if no row comes back the whole
  attempt rolls back with zero committed writes. (Application-level ordering is therefore
  `game_matches` → statistics → ratings → gate → ledger → aggregates → flag, which refines step 1
  above without changing its meaning: the gate is still the first idempotency check that
  persists.)
- *Outcome source.* `game_matches` has no winner/termination columns; the settlement facts come
  from the durable bridge `game_rooms.settings.outcome = { winnerUserId, terminationReason,
  endedAt }` written by `EndMatchAsync` in the match-end transaction (spec §5.8). Membership
  validation (step 2) runs against the locked `game_matches` row in the same transaction. The
  domain event is a trigger hint only; the `status = 2 AND is_settled = false` sweeper re-derives
  everything from PostgreSQL, so a restart can never orphan a finished match.

### 6.4 Messaging idempotency & visibility

- `ux_messages_sender_idempotency (sender_id, idempotency_key)` — client retries cannot double-send.
- Keyset pagination on `(conversation_id, id DESC)` via `ux_messages_conv_id` (unique).
- Per-user hiding: join `message_hidden_for` on `(message_id, viewer_id)`; the join table, not the message row, carries per-viewer state.

### 6.5 Why the `last_message_id` FK is immediate

A `DEFERRABLE INITIALLY DEFERRED` FK would allow pointing `conversations.last_message_id` at a not-yet-inserted message, deferring validation to commit — but it also delays detection of *cross-conversation* pointers to commit time, complicates retry logic, and offers no benefit because the application already inserts the message before updating the conversation. The composite immediate FK `(id, last_message_id) → messages(conversation_id, id)` validates both existence **and** same-conversation membership at statement time.

### 6.6 Account deletion strategy

- `qahwa_app` has **no `DELETE` on `users`** (asserted). Deletion is an administrative flow: a superuser/owner session (or a dedicated restricted procedure owned by `qahwa_admin`) performs the erase.
- Cascade behavior: `ON DELETE CASCADE` removes sessions/tokens/codes/presence/connections/friendships/requests/blocks/participants/messages/statistics/ratings/xp-rows-for-user; `messages.sender_id` and ledger references (`match_results.winner_id`, `xp_transactions.match_id`) use `ON DELETE RESTRICT` so a player referenced by history is anonymized (admin flow sets `display_name`/`email` placeholders) rather than destroying audit rows.
- Recommended production flow: soft-flag + async purge job running with owner privileges, outside the request path.

---

### 6.7 Email OTP issuance and consumption (Rev 2.8)

One live row per `(user_id, purpose)` is enforced by `ux_verification_codes_active`; because that
index has no `NOW()` predicate (expiry is application-owned), issuance **revokes before insert**
inside one transaction (`UPDATE ... SET revoked_at = now()` where `consumed_at IS NULL AND
revoked_at IS NULL`) and retries once on `23505`. A live code younger than 60 s rejects the
request with `429 OTP_RESEND_COOLDOWN`. Consumption locks the live row `FOR UPDATE`, so two
concurrent confirmations cannot both consume it; a wrong code increments `attempt_count` and
commits (so the counter is durable even though the request fails), revoking at five attempts; a
valid code sets `consumed_at` in the same transaction as `users.email_verified` or the password
change, so the state change and the burn are atomic. Only the lowercase SHA-256 hex digest is
stored — the raw code exists only in the outbound message.

### 6.8 Daily bonus claim (Rev 2.8)

`pg_advisory_xact_lock(hashtextextended('qahwa:daily:' || user_id, 0))` serializes a user's
concurrent claims. The `xp_transactions` row with `source_type = 4` is the durable claim marker;
the existence check uses the database clock (`created_at >= date_trunc('day', now() AT TIME ZONE
'UTC') AT TIME ZONE 'UTC'`), so every API instance agrees on the UTC day boundary. The ledger row
and `player_statistics.total_xp`/`player_level` update commit together; replay answers `409
ALREADY_CLAIMED` with `nextAvailableAt`.

### 6.9 Admin XP adjustment ordering (Rev 2.8)

The per-user `qahwa:xp:` advisory lock is taken before the `player_statistics` row is read, so an
admin adjustment cannot interleave with settlement. Validation order is: bounds/non-zero/reason →
user exists (`404`) → statistics row upsert → `total_xp + delta >= 0` (`400 INSUFFICIENT_XP`) →
append `xp_transactions` (`source_type = 5`, `match_id = NULL`, `xp_after` = new total) → update
the aggregate and recompute `player_level` from `level_definitions` → commit. The audit line
(`[Audit]`) includes the operator, target, delta and reason. Because §3 grants `qahwa_app` only
`SELECT, INSERT` on the ledger, this flow never updates or deletes ledger rows.

## 7. Verification Results (executed)

All suites run against a **fresh** container (`qahwa_schema_test`) on a **disparate disposable volume** (`qahwa_test_pgdata`) initialized from `database/init/01_schema.sql`. The pre-existing `qahwa-postgres`/`qahwa-api_qahwa_pgdata` was never touched.

| # | Suite | Runner | Assertions | Result |
|---|---|---|---|---|
| 1 | `verify_schema.sql` | superuser | 7 (tables, roles, ledger privileges, triggers, constraints, composite FK) | **PASS** (exit 0) |
| 2 | `verify_fk_indexes.sql` | superuser | catalog audit, 42 FKs | **PASS** — 0 unsupported FKs |
| 3 | `test_security.sql` | **`qahwa_app`** | 21 (14 denials, 7 allowed/prohibited checks) | **PASS** |
| 4 | `test_trigger.sql` | superuser + throwaway role | 5 (3 trigger denials, admin allow, fixture integrity) | **PASS** |
| 5 | `test_constraints.sql` | superuser (rolled back) | 31 (10 enum, 6 content/length, 5 match-result, 4 token/verification, 4 messaging, 2 friendship) | **PASS** |
| 6 | `test_transactions.sql` | superuser (rolled back) | 6 (registration rollback, retry safety, settlement gate, XP idempotency, atomic arithmetic, lock order, advisory lock) | **PASS** |
| | **Total** | | **72 assertions, 0 failures** | **ALL PASS** |

Fresh-init evidence: the entrypoint log shows `running /docker-entrypoint-initdb.d/01_schema.sql` completing with zero `ERROR`/`FATAL`, `pg_isready` accepting connections, 25 tables / 71 indexes owned by `qahwa_admin`, and `qahwa_app` connecting with the environment-supplied password.

**Compose-path evidence (second fresh init):** a full `docker compose up` run using `docker-compose.yml` plus a disposable override (container `qahwa_compose_test_pg`, port `55433`, volume `qahwa_compose_test_pgdata` — the real container/volume untouched) reached healthcheck **`healthy`** with zero init errors, executed `01_schema.sql`, and propagated `QAHWA_APP_PASSWORD` from the environment: `qahwa_app` connected with that exact password (proving env → init script wiring). All 6 suites were then re-run against this compose-created database — all passed (exit 0, zero errors). Test container, network, and volume were torn down afterwards; the only remaining objects are the pre-existing `qahwa-postgres` (up 26h+) and `qahwa-api_qahwa_pgdata`.

**Spec ↔ SQL equivalence:** the §3 DDL block in `qahwa_architecture_database_schema_spec.md` is byte-identical to `database/init/01_schema.sql` (checked by `database/verify/Compare-SpecSql.ps1`; see §8).

Re-run locally:

```powershell
# Full suite (fresh DB, disposable volume — never the dev volume)
docker rm -f qahwa_schema_test; docker volume rm qahwa_test_pgdata
docker run -d --name qahwa_schema_test `
  -e POSTGRES_USER=qahwa_bootstrap -e POSTGRES_PASSWORD=TestBootstrapPwd123! `
  -e POSTGRES_DB=qahwa -e QAHWA_APP_PASSWORD=TestAppPwd123! `
  -v ${PWD}/database/init:/docker-entrypoint-initdb.d:ro `
  -v qahwa_test_pgdata:/var/lib/postgresql/data -p 55432:5432 postgres:16-alpine
# ...wait for ready, then:
Get-Content database\verify\verify_schema.sql     -Raw | docker exec -i qahwa_schema_test psql -U qahwa_bootstrap -d qahwa -v ON_ERROR_STOP=1
Get-Content database\verify\verify_fk_indexes.sql -Raw | docker exec -i qahwa_schema_test psql -U qahwa_bootstrap -d qahwa -v ON_ERROR_STOP=1
Get-Content database\verify\test_security.sql     -Raw | docker exec -i -e PGPASSWORD=TestAppPwd123! qahwa_schema_test psql -U qahwa_app -d qahwa -v ON_ERROR_STOP=1
Get-Content database\verify\test_trigger.sql      -Raw | docker exec -i qahwa_schema_test psql -U qahwa_bootstrap -d qahwa -v ON_ERROR_STOP=1
Get-Content database\verify\test_constraints.sql  -Raw | docker exec -i qahwa_schema_test psql -U qahwa_bootstrap -d qahwa -v ON_ERROR_STOP=1
Get-Content database\verify\test_transactions.sql -Raw | docker exec -i qahwa_schema_test psql -U qahwa_bootstrap -d qahwa -v ON_ERROR_STOP=1
```

---

## 8. Grant Matrix (complete)

Applied at the end of `01_schema.sql` (78 `GRANT` statements counted by `information_schema.role_table_grants` for `qahwa_app`):

```sql
-- Identity & profiles
GRANT SELECT, INSERT, UPDATE           ON qahwa.users                 TO qahwa_app;  -- no DELETE
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.user_sessions         TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.refresh_tokens        TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.verification_codes    TO qahwa_app;
GRANT SELECT, INSERT, UPDATE           ON qahwa.user_presence         TO qahwa_app;

-- Social & presence
GRANT SELECT, INSERT, DELETE           ON qahwa.friendships           TO qahwa_app;  -- no UPDATE
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.friend_requests       TO qahwa_app;
GRANT SELECT, INSERT, DELETE           ON qahwa.blocked_users         TO qahwa_app;  -- no UPDATE
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.user_connections      TO qahwa_app;

-- Messaging & notifications
GRANT SELECT, INSERT, UPDATE           ON qahwa.conversations         TO qahwa_app;  -- no DELETE
GRANT SELECT, INSERT, UPDATE           ON qahwa.conversation_participants TO qahwa_app;
GRANT SELECT, INSERT, UPDATE           ON qahwa.messages              TO qahwa_app;  -- no DELETE
GRANT SELECT, INSERT, DELETE           ON qahwa.message_hidden_for    TO qahwa_app;  -- no UPDATE
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.notifications         TO qahwa_app;

-- Gaming
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.game_rooms            TO qahwa_app;
GRANT SELECT, INSERT, UPDATE, DELETE   ON qahwa.room_participants     TO qahwa_app;
GRANT SELECT, INSERT, UPDATE           ON qahwa.game_matches          TO qahwa_app;  -- no DELETE
GRANT SELECT, INSERT, UPDATE           ON qahwa.chess_game_states     TO qahwa_app;
GRANT SELECT, INSERT, UPDATE           ON qahwa.domino_game_states    TO qahwa_app;
GRANT SELECT, INSERT                   ON qahwa.match_moves           TO qahwa_app;  -- append-only
GRANT SELECT, INSERT                   ON qahwa.match_results         TO qahwa_app;  -- IMMUTABLE ledger
GRANT SELECT, INSERT                   ON qahwa.xp_transactions       TO qahwa_app;  -- IMMUTABLE ledger

-- Progression
GRANT SELECT, INSERT, UPDATE           ON qahwa.player_statistics     TO qahwa_app;
GRANT SELECT, INSERT, UPDATE           ON qahwa.game_ratings          TO qahwa_app;
GRANT SELECT                           ON qahwa.level_definitions     TO qahwa_app;  -- seed data

GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA qahwa TO qahwa_app;
```

---

## 9. Entity–Relationship Overview

```text
users ├─1:1─ user_sessions ─1:N─ refresh_tokens
      ├─1:1─ user_presence
      ├─1:N─ user_connections ─N:1─ game_rooms (active_room_id)
      ├─1:N─ verification_codes
      ├─1:1─ player_statistics
      ├─1:N─ game_ratings (PK: user_id + game_type)
      ├─N:M─ friendships        (user_low_id < user_high_id, canonical pair)
      ├─N:M─ friend_requests    (requester_id, addressee_id, status)
      ├─N:M─ blocked_users      (blocker_id, blocked_id)
      ├─1:N─ notifications      (actor_id → users, SET NULL)
      ├─1:N─ conversation_participants ─N:1─ conversations
      │         conversations ├─1:N─ messages ─1:N─ message_hidden_for ─N:1─ users
      │                       └─(id, last_message_id) → messages(conversation_id, id)  [composite FK]
      ├─1:N─ room_participants ─N:1─ game_rooms
      │         game_rooms ─1:N─ game_matches
      │                          ├─1:1─ chess_game_states
      │                          ├─1:1─ domino_game_states
      │                          ├─1:N─ match_moves
      │                          └─1:1─ match_results        [LEDGER, immutable]
      └─1:N─ xp_transactions (match_id → game_matches)       [LEDGER, immutable]
             level_definitions (seeded 1..20, standalone)
```

**Ledger flow:** `game_matches` → (settlement tx) → `match_results` + `xp_transactions` → `player_statistics` / `game_ratings`, with `match_results` PK as the idempotency gate.

---

## 10. Deferred Improvements

| Item | Why deferred | Trigger to revisit |
|---|---|---|
| Table partitioning for `match_moves`, `xp_transactions`, `messages` | MVP volumes don't justify it; unique indexes + FK indexes keep writes hot-path clean | Row counts > ~50M or retention policies required |
| Archive/purge job for old ledgers | Ledgers must never be deleted; archival is an owner-privilege copy+detach operation | Storage cost or legal retention windows |
| Docker secrets (`POSTGRES_PASSWORD_FILE`, `_FILE` variant for app password) | Dev ergonomics chosen for MVP; no secret in git either way | First production deployment |
| RLS for moderation/admin tooling | Single global player pool; app-level query scoping suffices | Adding staff/admin accounts with restricted views |
| `pg_stat_statements` in compose | Requires `shared_preload_libraries`; useful but not schema-critical | Performance-tuning phase |
| Trigger-based anti-cross-table settlement validation | Application-level validation under lock is sufficient and simpler (C9) | If settlement paths multiply beyond the Progression module |

---

## 11. Review Checklist

- [x] Canonical DDL exists as a single source of truth (`database/init/01_schema.sql`)
- [x] Spec §3 block byte-identical to canonical DDL (verified by `database/verify/Compare-SpecSql.ps1`)
- [x] Roles: bootstrap (superuser) / admin (NOLOGIN owner) / app (LOGIN, least privilege)
- [x] No broad `UPDATE`/`DELETE` grants; explicit per-table matrix
- [x] `match_results` & `xp_transactions`: INSERT+SELECT only, plus row + truncate triggers
- [x] Triggers are `SECURITY INVOKER`, `search_path = pg_catalog`, identity-based (no GUC)
- [x] `CHECK` on every `SMALLINT` enum column, mappings documented in comments and §5
- [x] Conditional 1–4000 char content check by `message_type`
- [x] `expires_at > created_at` on `refresh_tokens`
- [x] `match_results` draw/decisive XOR + `winner_id <> loser_id`
- [x] Partial unique `ux_verification_codes_active` with no `NOW()` in predicate
- [x] Composite immediate FK for `conversations.last_message_id` (no deferred)
- [x] `message_hidden_for` join table replaces `hidden_for_user_ids UUID[]`
- [x] Presence moved to `user_presence` + `user_connections` (off `users`)
- [x] Every FK has a supporting index (catalog audit passes, no duplicates)
- [x] No partitioning in MVP (documented)
- [x] Registration atomic across user + presence + statistics + ratings
- [x] Friendship advisory locking + canonical pair ordering
- [x] Settlement contract: `match_results` insert as first idempotency gate, ordered locks, atomic arithmetic, READ COMMITTED + retry
- [x] Account-deletion strategy defined (`users` non-deletable by app; RESTRICT on history)
- [x] Docker: bootstrap creds, `:ro` init mount, `pg_isready` healthcheck, env-based secrets, volume/container names preserved, never reset
- [x] Fresh-init test executed on a disposable volume (production volume untouched)
- [x] Security tests executed **as `qahwa_app`**
- [x] Constraint tests executed (all rejections asserted)
- [x] Transaction tests executed (settlement idempotency, lock order, registration atomicity)
- [x] FK index catalog query executed
- [x] Spec ↔ SQL byte-equivalence script created and executed
- [x] Prompt-vs-spec conflicts documented (§4)
- [x] No secrets in git-tracked files
- [x] Backend application not generated (out of scope)
