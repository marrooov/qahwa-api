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
