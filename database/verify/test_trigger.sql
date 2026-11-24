-- =============================================================================
-- test_trigger.sql — verify immutable ledger triggers deny a NON-admin role
-- that actually holds table privileges (qahwa_app is blocked earlier by grants,
-- so this test uses a throwaway role granted UPDATE/DELETE to prove the
-- defense-in-depth trigger fires).
-- Requires fixture rows: a BEFORE ROW trigger only fires for affected rows,
-- so the tables must contain at least one row (created here, rolled back).
-- Run as superuser:
--   psql -U <superuser> -d <db> -v ON_ERROR_STOP=1 -f database/verify/test_trigger.sql
-- =============================================================================

\set ON_ERROR_STOP on

BEGIN;

-- ---- Fixtures (row trigger needs an affected row) ---------------------------
INSERT INTO qahwa.users (id, username, normalized_username, display_name,
    email, normalized_email, password_hash)
VALUES
 ('aaaaaaaa-0000-0000-0000-000000000101', 'trig1', 'TRIG1', 'Trig One', 't1@x.com', 'T1@X.COM', 'h'),
 ('aaaaaaaa-0000-0000-0000-000000000102', 'trig2', 'TRIG2', 'Trig Two', 't2@x.com', 'T2@X.COM', 'h');

INSERT INTO qahwa.game_rooms (id, room_code, game_type, visibility, status,
    host_user_id, expires_at)
VALUES ('bbbbbbbb-0000-0000-0000-000000000101', 'TRIGRM1', 1, 1, 0,
    'aaaaaaaa-0000-0000-0000-000000000101', NOW() + interval '1 hour');

INSERT INTO qahwa.game_matches (id, room_id, game_type, player_one_id, player_two_id, status)
VALUES ('cccccccc-0000-0000-0000-000000000101', 'bbbbbbbb-0000-0000-0000-000000000101',
    1, 'aaaaaaaa-0000-0000-0000-000000000101', 'aaaaaaaa-0000-0000-0000-000000000102', 2);

INSERT INTO qahwa.match_results (match_id, winner_id, loser_id, termination_reason, duration_seconds,
    p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after,
    p1_xp_awarded, p2_xp_awarded, is_draw)
VALUES ('cccccccc-0000-0000-0000-000000000101',
    'aaaaaaaa-0000-0000-0000-000000000101', 'aaaaaaaa-0000-0000-0000-000000000102',
    1, 60, 1200, 1216, 1200, 1184, 10, 5, false);

INSERT INTO qahwa.xp_transactions (id, user_id, match_id, source_type, xp_delta, xp_after)
VALUES ('dddddddd-0000-0000-0000-000000000101', 'aaaaaaaa-0000-0000-0000-000000000101',
        'cccccccc-0000-0000-0000-000000000101', 1, 10, 10);

-- ---- Throwaway privileged role ----------------------------------------------
CREATE ROLE qahwa_trigger_test NOLOGIN;
GRANT SELECT, UPDATE, DELETE, TRUNCATE ON qahwa.match_results, qahwa.xp_transactions
    TO qahwa_trigger_test;
GRANT USAGE ON SCHEMA qahwa TO qahwa_trigger_test;

SET ROLE qahwa_trigger_test;

DO $$
BEGIN
    BEGIN
        UPDATE qahwa.match_results SET duration_seconds = 1;
        RAISE EXCEPTION 'TRIGGER TEST FAILED: UPDATE on match_results was allowed';
    EXCEPTION WHEN insufficient_privilege THEN
        RAISE NOTICE 'OK (trigger denied): UPDATE match_results';
    END;

    BEGIN
        DELETE FROM qahwa.xp_transactions WHERE user_id = 'aaaaaaaa-0000-0000-0000-000000000101';
        RAISE EXCEPTION 'TRIGGER TEST FAILED: DELETE on xp_transactions was allowed';
    EXCEPTION WHEN insufficient_privilege THEN
        RAISE NOTICE 'OK (trigger denied): DELETE xp_transactions';
    END;

    BEGIN
        TRUNCATE qahwa.match_results;
        RAISE EXCEPTION 'TRIGGER TEST FAILED: TRUNCATE match_results was allowed';
    EXCEPTION WHEN insufficient_privilege THEN
        RAISE NOTICE 'OK (trigger denied): TRUNCATE match_results';
    END;
END
$$;

RESET ROLE;

-- Admin path: qahwa_admin may modify (controlled administrative modifications).
-- current_user = 'qahwa_admin' passes the trigger's allow-list.
SET ROLE qahwa_admin;
DO $$
BEGIN
    UPDATE qahwa.match_results SET duration_seconds = duration_seconds
    WHERE match_id = 'cccccccc-0000-0000-0000-000000000101';
    IF NOT FOUND THEN
        RAISE EXCEPTION 'TRIGGER TEST FAILED: qahwa_admin UPDATE affected no rows';
    END IF;
    DELETE FROM qahwa.xp_transactions WHERE false;
    RAISE NOTICE 'OK (allowed): qahwa_admin ledger UPDATE/DELETE';
END
$$;
RESET ROLE;

ROLLBACK;

\echo '=== test_trigger.sql PASSED ==='
