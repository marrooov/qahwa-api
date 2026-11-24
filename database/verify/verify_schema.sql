-- =============================================================================
-- verify_schema.sql — structural verification for the Qahwa schema
-- Run as a superuser/owner against a freshly initialized database:
--   psql -U <superuser> -d <db> -v ON_ERROR_STOP=1 -f database/verify/verify_schema.sql
-- Exits non-zero (ON_ERROR_STOP) if any expected object is missing.
-- =============================================================================

\set ON_ERROR_STOP on

DO $$
DECLARE
    missing text := '';
    tbl text;
    expected constant text[] := ARRAY[
        'users','user_sessions','refresh_tokens','verification_codes','user_presence',
        'friendships','friend_requests','blocked_users','user_connections',
        'conversations','conversation_participants','messages','message_hidden_for',
        'notifications','game_rooms','room_participants','game_matches',
        'chess_game_states','domino_game_states','match_moves','match_results',
        'player_statistics','game_ratings','xp_transactions','level_definitions'
    ];
BEGIN
    FOREACH tbl IN ARRAY expected LOOP
        IF to_regclass('qahwa.' || tbl) IS NULL THEN
            missing := missing || tbl || ' ';
        END IF;
    END LOOP;
    IF missing <> '' THEN
        RAISE EXCEPTION 'Missing tables: %', missing;
    END IF;
    RAISE NOTICE 'OK: all % tables present', array_length(expected, 1);
END
$$;

-- Roles and their attributes
DO $$
DECLARE r record;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_bootstrap' AND rolsuper) THEN
        RAISE EXCEPTION 'qahwa_bootstrap missing or not superuser';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_admin' AND (rolcanlogin OR rolsuper)) THEN
        RAISE EXCEPTION 'qahwa_admin must be NOLOGIN and non-superuser';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_app' AND rolcanlogin
                   AND NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolbypassrls) THEN
        RAISE EXCEPTION 'qahwa_app missing or has excessive privileges';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_auth_members m
               JOIN pg_roles a ON a.oid = m.member AND a.rolname = 'qahwa_app'
               JOIN pg_roles b ON b.oid = m.roleid AND b.rolname = 'qahwa_admin') THEN
        RAISE EXCEPTION 'qahwa_app must not be a member of qahwa_admin';
    END IF;
    RAISE NOTICE 'OK: role model correct';
END
$$;

-- Immutable ledger privileges: qahwa_app must have INSERT+SELECT only
DO $$
DECLARE
    bad text;
BEGIN
    SELECT string_agg(priv, ', ') INTO bad
    FROM (VALUES ('UPDATE'), ('DELETE'), ('TRUNCATE')) AS p(priv)
    WHERE has_table_privilege('qahwa_app', 'qahwa.match_results', p.priv)
       OR has_table_privilege('qahwa_app', 'qahwa.xp_transactions', p.priv);
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'qahwa_app has forbidden privileges on ledgers: %', bad;
    END IF;
    IF NOT has_table_privilege('qahwa_app', 'qahwa.match_results', 'INSERT')
       OR NOT has_table_privilege('qahwa_app', 'qahwa.xp_transactions', 'INSERT') THEN
        RAISE EXCEPTION 'qahwa_app must be able to INSERT into ledgers (settlement)';
    END IF;
    RAISE NOTICE 'OK: ledger privileges correct';
END
$$;

-- Triggers on both ledgers (row + truncate)
DO $$
DECLARE
    t text;
BEGIN
    FOREACH t IN ARRAY ARRAY['match_results', 'xp_transactions'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = ('qahwa.' || t)::regclass
                       AND NOT tgisinternal AND tgname LIKE 'trg_immutable%') THEN
            RAISE EXCEPTION 'missing immutable trigger on %', t;
        END IF;
        IF (SELECT count(*) FROM pg_trigger WHERE tgrelid = ('qahwa.' || t)::regclass
            AND NOT tgisinternal) < 2 THEN
            RAISE EXCEPTION 'expected row + truncate triggers on %', t;
        END IF;
    END LOOP;
    RAISE NOTICE 'OK: ledger triggers present';
END
$$;

-- Critical constraints exist (spot check by name)
DO $$
DECLARE
    c text;
    expected constant text[] := ARRAY[
        'ck_friendships_canonical_order','ck_friend_requests_no_self',
        'ck_friend_requests_status','ck_conversations_pair_key',
        'ck_messages_content_max','ck_messages_content_text',
        'ck_game_matches_distinct_players','ck_game_matches_end_time',
        'ck_match_results_outcome','ck_refresh_tokens_expiry',
        'ck_user_presence_status','ck_notifications_type'
    ];
BEGIN
    FOREACH c IN ARRAY expected LOOP
        IF NOT EXISTS (
            SELECT 1 FROM pg_constraint
            WHERE conname = c AND connamespace = 'qahwa'::regnamespace
        ) THEN
            RAISE EXCEPTION 'missing constraint: %', c;
        END IF;
    END LOOP;
    RAISE NOTICE 'OK: critical constraints present';
END
$$;

-- Composite FK: conversations.last_message_id must reference same conversation
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'fk_conversations_last_message'
          AND conrelid = 'qahwa.conversations'::regclass
          AND confrelid = 'qahwa.messages'::regclass
          AND conkey = ARRAY[
              (SELECT attnum FROM pg_attribute WHERE attrelid = 'qahwa.conversations'::regclass AND attname = 'id'),
              (SELECT attnum FROM pg_attribute WHERE attrelid = 'qahwa.conversations'::regclass AND attname = 'last_message_id')
          ]::smallint[]
    ) THEN
        RAISE EXCEPTION 'missing composite FK fk_conversations_last_message';
    END IF;
    RAISE NOTICE 'OK: composite last_message_id FK present';
END
$$;

-- Index inventory
SELECT schemaname, tablename, indexname
FROM pg_indexes
WHERE schemaname = 'qahwa'
ORDER BY tablename, indexname;

\echo '=== verify_schema.sql PASSED ==='
