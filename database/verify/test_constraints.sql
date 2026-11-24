-- =============================================================================
-- test_constraints.sql — every invalid operation MUST be rejected.
-- Run as superuser/owner (fixtures are inserted and rolled back):
--   psql -U <superuser> -d <db> -v ON_ERROR_STOP=1 -f database/verify/test_constraints.sql
-- =============================================================================

\set ON_ERROR_STOP on

CREATE OR REPLACE FUNCTION pg_temp.expect_fail(label text, stmt text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    EXECUTE stmt;
    RAISE EXCEPTION 'CONSTRAINT TEST FAILED (should have been rejected): %', label;
EXCEPTION
    WHEN check_violation OR not_null_violation OR unique_violation
      OR foreign_key_violation OR exclusion_violation THEN
        RAISE NOTICE 'OK (rejected): % [%]', label, SQLSTATE;
END;
$$;

-- Fixtures (one transaction, always rolled back)
BEGIN;

INSERT INTO qahwa.users (id, username, normalized_username, display_name,
    email, normalized_email, password_hash)
VALUES
 ('aaaaaaaa-0000-0000-0000-000000000001', 'alice', 'ALICE', 'Alice', 'a@x.com', 'A@X.COM', 'hash1'),
 ('aaaaaaaa-0000-0000-0000-000000000002', 'bravo', 'BRAVO', 'Bravo', 'b@x.com', 'B@X.COM', 'hash2');

INSERT INTO qahwa.user_presence (user_id) VALUES
 ('aaaaaaaa-0000-0000-0000-000000000001'),
 ('aaaaaaaa-0000-0000-0000-000000000002');

INSERT INTO qahwa.game_rooms (id, room_code, game_type, visibility, status,
    host_user_id, expires_at)
VALUES ('bbbbbbbb-0000-0000-0000-000000000001', 'ROOMCD01', 1, 1, 0,
    'aaaaaaaa-0000-0000-0000-000000000001', NOW() + interval '1 hour');

INSERT INTO qahwa.game_matches (id, room_id, game_type, player_one_id, player_two_id)
VALUES ('cccccccc-0000-0000-0000-000000000001', 'bbbbbbbb-0000-0000-0000-000000000001',
    1, 'aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000002');

-- ---- Enum CHECKs ------------------------------------------------------------
SELECT pg_temp.expect_fail('presence_status = 9',
    $$UPDATE qahwa.user_presence SET presence_status = 9 WHERE user_id = 'aaaaaaaa-0000-0000-0000-000000000001'$$);
SELECT pg_temp.expect_fail('verification purpose = 7',
    $$INSERT INTO qahwa.verification_codes (id, user_id, purpose, code_hash, expires_at)
      VALUES ('dddddddd-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001', 7, repeat('a',64), NOW() + interval '1 hour')$$);
SELECT pg_temp.expect_fail('friend_requests.status = 9',
    $$INSERT INTO qahwa.friend_requests (id, requester_id, addressee_id, status)
      VALUES ('dddddddd-0000-0000-0000-000000000002', 'aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000002', 9)$$);
SELECT pg_temp.expect_fail('game_rooms.status = 9',
    $$UPDATE qahwa.game_rooms SET status = 9 WHERE id = 'bbbbbbbb-0000-0000-0000-000000000001'$$);
SELECT pg_temp.expect_fail('game_matches.status = 9',
    $$UPDATE qahwa.game_matches SET status = 9 WHERE id = 'cccccccc-0000-0000-0000-000000000001'$$);
SELECT pg_temp.expect_fail('notifications.type = 99',
    $$INSERT INTO qahwa.notifications (id, user_id, type)
      VALUES ('dddddddd-0000-0000-0000-000000000003', 'aaaaaaaa-0000-0000-0000-000000000001', 99)$$);
SELECT pg_temp.expect_fail('game_type = 5 in game_rooms',
    $$UPDATE qahwa.game_rooms SET game_type = 5 WHERE id = 'bbbbbbbb-0000-0000-0000-000000000001'$$);
SELECT pg_temp.expect_fail('visibility = 7',
    $$UPDATE qahwa.game_rooms SET visibility = 7 WHERE id = 'bbbbbbbb-0000-0000-0000-000000000001'$$);
SELECT pg_temp.expect_fail('xp source_type = 9',
    $$INSERT INTO qahwa.xp_transactions (id, user_id, source_type, xp_delta, xp_after)
      VALUES ('dddddddd-0000-0000-0000-000000000004', 'aaaaaaaa-0000-0000-0000-000000000001', 9, 10, 10)$$);
SELECT pg_temp.expect_fail('conversation_type = 5',
    $$INSERT INTO qahwa.conversations (id, conversation_type, direct_pair_key)
      VALUES ('dddddddd-0000-0000-0000-000000000005', 5, NULL)$$);

-- ---- Username / display_name length ----------------------------------------
SELECT pg_temp.expect_fail('username too short (2 chars)',
    $$INSERT INTO qahwa.users (id, username, normalized_username, display_name, email, normalized_email, password_hash)
      VALUES ('dddddddd-0000-0000-0000-000000000010', 'ab', 'AB', 'X', 'e@x.com', 'E@X.COM', 'h')$$);
SELECT pg_temp.expect_fail('username too long (25 chars)',
    $$INSERT INTO qahwa.users (id, username, normalized_username, display_name, email, normalized_email, password_hash)
      VALUES ('dddddddd-0000-0000-0000-000000000011', repeat('u',25), repeat('U',25), 'X', 'e@x.com', 'E@X.COM', 'h')$$);
SELECT pg_temp.expect_fail('empty display_name',
    $$INSERT INTO qahwa.users (id, username, normalized_username, display_name, email, normalized_email, password_hash)
      VALUES ('dddddddd-0000-0000-0000-000000000012', 'chin', 'CHIN', '', 'e@x.com', 'E@X.COM', 'h')$$);

-- ---- Message content constraints -------------------------------------------
INSERT INTO qahwa.conversations (id, conversation_type, direct_pair_key)
VALUES ('eeeeeeee-0000-0000-0000-000000000001', 0, 'aaaaaaaa-0000-0000-0000-000000000001:aaaaaaaa-0000-0000-0000-000000000002');

SELECT pg_temp.expect_fail('empty text message',
    $$INSERT INTO qahwa.messages (id, conversation_id, sender_id, idempotency_key, message_type, content)
      VALUES ('ffffffff-0000-0000-0000-000000000001', 'eeeeeeee-0000-0000-0000-000000000001',
              'aaaaaaaa-0000-0000-0000-000000000001', 'ffffffff-0000-0000-0000-000000000002', 0, '')$$);
SELECT pg_temp.expect_fail('text message over 4000 chars',
    $$INSERT INTO qahwa.messages (id, conversation_id, sender_id, idempotency_key, message_type, content)
      VALUES ('ffffffff-0000-0000-0000-000000000003', 'eeeeeeee-0000-0000-0000-000000000001',
              'aaaaaaaa-0000-0000-0000-000000000001', 'ffffffff-0000-0000-0000-000000000004', 0, repeat('x', 4001))$$);
-- Non-text types are NOT rejected by the text-specific rule
INSERT INTO qahwa.messages (id, conversation_id, sender_id, idempotency_key, message_type, content)
VALUES ('ffffffff-0000-0000-0000-000000000005', 'eeeeeeee-0000-0000-0000-000000000001',
        'aaaaaaaa-0000-0000-0000-000000000001', 'ffffffff-0000-0000-0000-000000000006', 2, '');
\echo 'OK (allowed): non-text message with empty content'

-- ---- Match timestamps / players --------------------------------------------
SELECT pg_temp.expect_fail('ended_at before started_at',
    $$UPDATE qahwa.game_matches SET ended_at = started_at - interval '1 second'
      WHERE id = 'cccccccc-0000-0000-0000-000000000001'$$);
SELECT pg_temp.expect_fail('player_one = player_two',
    $$INSERT INTO qahwa.game_matches (id, room_id, game_type, player_one_id, player_two_id)
      VALUES ('cccccccc-0000-0000-0000-000000000002', 'bbbbbbbb-0000-0000-0000-000000000001', 1,
              'aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001')$$);

-- ---- Match result combinations ---------------------------------------------
-- draw must have NULL winner/loser
SELECT pg_temp.expect_fail('draw with winner set',
    $$INSERT INTO qahwa.match_results (match_id, winner_id, loser_id, is_draw, termination_reason, duration_seconds,
        p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after, p1_xp_awarded, p2_xp_awarded)
      VALUES ('cccccccc-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001', NULL, true, 7, 60, 1200,1200,1200,1200,0,0)$$);
-- decisive must have both winner and loser
SELECT pg_temp.expect_fail('decisive result with NULL loser',
    $$INSERT INTO qahwa.match_results (match_id, winner_id, loser_id, is_draw, termination_reason, duration_seconds,
        p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after, p1_xp_awarded, p2_xp_awarded)
      VALUES ('cccccccc-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001', NULL, false, 1, 60, 1200,1216,1200,1184,10,5)$$);
-- winner = loser
SELECT pg_temp.expect_fail('winner equals loser',
    $$INSERT INTO qahwa.match_results (match_id, winner_id, loser_id, is_draw, termination_reason, duration_seconds,
        p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after, p1_xp_awarded, p2_xp_awarded)
      VALUES ('cccccccc-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001', false, 1, 60, 1200,1216,1200,1184,10,5)$$);
-- bad termination reason
SELECT pg_temp.expect_fail('termination_reason = 99',
    $$INSERT INTO qahwa.match_results (match_id, is_draw, termination_reason, duration_seconds,
        p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after, p1_xp_awarded, p2_xp_awarded)
      VALUES ('cccccccc-0000-0000-0000-000000000001', true, 99, 60, 1200,1200,1200,1200,0,0)$$);
-- valid decisive result (winner must be a match participant — validated transactionally;
-- here we prove the CHECK accepts a well-formed row)
INSERT INTO qahwa.match_results (match_id, winner_id, loser_id, is_draw, termination_reason, duration_seconds,
    p1_rating_before, p1_rating_after, p2_rating_before, p2_rating_after, p1_xp_awarded, p2_xp_awarded)
VALUES ('cccccccc-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001',
    'aaaaaaaa-0000-0000-0000-000000000002', false, 1, 60, 1200,1216,1200,1184,10,5);
\echo 'OK (allowed): well-formed decisive match_result'

-- ---- Refresh token expiry ---------------------------------------------------
INSERT INTO qahwa.user_sessions (id, user_id) VALUES
 ('99999999-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001');
SELECT pg_temp.expect_fail('refresh token expires_at <= created_at',
    $$INSERT INTO qahwa.refresh_tokens (id, session_id, token_hash, expires_at)
      VALUES ('99999999-0000-0000-0000-000000000002', '99999999-0000-0000-0000-000000000001',
              repeat('b',64), NOW() - interval '1 day')$$);

-- ---- Verification code uniqueness ------------------------------------------
INSERT INTO qahwa.verification_codes (id, user_id, purpose, code_hash, expires_at)
VALUES ('dddddddd-0000-0000-0000-000000000020', 'aaaaaaaa-0000-0000-0000-000000000001', 1, repeat('c',64), NOW() + interval '15 minutes');
SELECT pg_temp.expect_fail('duplicate ACTIVE verification code (same user+purpose)',
    $$INSERT INTO qahwa.verification_codes (id, user_id, purpose, code_hash, expires_at)
      VALUES ('dddddddd-0000-0000-0000-000000000021', 'aaaaaaaa-0000-0000-0000-000000000001', 1, repeat('d',64), NOW() + interval '15 minutes')$$);
-- Expired-but-unconsumed code must be explicitly transitioned to revoked before
-- a replacement is issued (no NOW() in the index predicate).
UPDATE qahwa.verification_codes
SET revoked_at = NOW()
WHERE id = 'dddddddd-0000-0000-0000-000000000020';
INSERT INTO qahwa.verification_codes (id, user_id, purpose, code_hash, expires_at)
VALUES ('dddddddd-0000-0000-0000-000000000022', 'aaaaaaaa-0000-0000-0000-000000000001', 1, repeat('e',64), NOW() + interval '15 minutes');
\echo 'OK (allowed): replacement code after explicit revocation'
-- Different purpose is fine even while another is active
INSERT INTO qahwa.verification_codes (id, user_id, purpose, code_hash, expires_at)
VALUES ('dddddddd-0000-0000-0000-000000000023', 'aaaaaaaa-0000-0000-0000-000000000001', 2, repeat('f',64), NOW() + interval '15 minutes');
\echo 'OK (allowed): active code for different purpose'

-- ---- Cross-conversation last_message_id -------------------------------------
-- Create a second conversation and try to point it at a message of the first.
INSERT INTO qahwa.conversations (id, conversation_type, direct_pair_key)
VALUES ('eeeeeeee-0000-0000-0000-000000000002', 1, NULL);
SELECT pg_temp.expect_fail('cross-conversation last_message_id (real FK check)',
    $$UPDATE qahwa.conversations
      SET last_message_id = 'ffffffff-0000-0000-0000-000000000005'
      WHERE id = 'eeeeeeee-0000-0000-0000-000000000002'$$);
-- Same-conversation pointer must succeed
UPDATE qahwa.conversations
SET last_message_id = 'ffffffff-0000-0000-0000-000000000005'
WHERE id = 'eeeeeeee-0000-0000-0000-000000000001';
\echo 'OK (allowed): same-conversation last_message_id'

-- ---- Friend request self / duplicate ---------------------------------------
SELECT pg_temp.expect_fail('self friend request',
    $$INSERT INTO qahwa.friend_requests (id, requester_id, addressee_id)
      VALUES ('dddddddd-0000-0000-0000-000000000030', 'aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000001')$$);
INSERT INTO qahwa.friend_requests (id, requester_id, addressee_id)
VALUES ('dddddddd-0000-0000-0000-000000000031', 'aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000002');
SELECT pg_temp.expect_fail('duplicate pending request (reverse direction)',
    $$INSERT INTO qahwa.friend_requests (id, requester_id, addressee_id)
      VALUES ('dddddddd-0000-0000-0000-000000000032', 'aaaaaaaa-0000-0000-0000-000000000002', 'aaaaaaaa-0000-0000-0000-000000000001')$$);

-- ---- Friendship canonical order --------------------------------------------
INSERT INTO qahwa.friendships (user_low_id, user_high_id)
VALUES ('aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000002');
SELECT pg_temp.expect_fail('duplicate friendship',
    $$INSERT INTO qahwa.friendships (user_low_id, user_high_id)
      VALUES ('aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000002')$$);
SELECT pg_temp.expect_fail('reverse-order friendship (violates canonical CHECK)',
    $$INSERT INTO qahwa.friendships (user_low_id, user_high_id)
      VALUES ('aaaaaaaa-0000-0000-0000-000000000002', 'aaaaaaaa-0000-0000-0000-000000000001')$$);

-- ---- Duplicate active XP per (user, match) ----------------------------------
INSERT INTO qahwa.xp_transactions (id, user_id, match_id, source_type, xp_delta, xp_after)
VALUES ('dddddddd-0000-0000-0000-000000000040', 'aaaaaaaa-0000-0000-0000-000000000001',
        'cccccccc-0000-0000-0000-000000000001', 1, 10, 10);
SELECT pg_temp.expect_fail('duplicate match XP row for same user',
    $$INSERT INTO qahwa.xp_transactions (id, user_id, match_id, source_type, xp_delta, xp_after)
      VALUES ('dddddddd-0000-0000-0000-000000000041', 'aaaaaaaa-0000-0000-0000-000000000001',
              'cccccccc-0000-0000-0000-000000000001', 3, 0, 10)$$);
-- Second player may earn XP for the same match
INSERT INTO qahwa.xp_transactions (id, user_id, match_id, source_type, xp_delta, xp_after)
VALUES ('dddddddd-0000-0000-0000-000000000042', 'aaaaaaaa-0000-0000-0000-000000000002',
        'cccccccc-0000-0000-0000-000000000001', 3, 5, 5);
\echo 'OK (allowed): both players may have one XP row per match'

-- ---- Room expiry CHECK ------------------------------------------------------
SELECT pg_temp.expect_fail('room expires_at before created_at',
    $$INSERT INTO qahwa.game_rooms (id, room_code, game_type, visibility, status, host_user_id, expires_at)
      VALUES ('bbbbbbbb-0000-0000-0000-000000000002', 'ROOMCD02', 1, 1, 0,
              'aaaaaaaa-0000-0000-0000-000000000001', NOW() - interval '1 hour')$$);

ROLLBACK;

DROP FUNCTION pg_temp.expect_fail(text, text);

\echo '=== test_constraints.sql PASSED ==='
