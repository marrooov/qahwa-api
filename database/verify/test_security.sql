-- =============================================================================
-- test_security.sql — connect AS qahwa_app:
--   psql -U qahwa_app -d <db> -f database/verify/test_security.sql
-- Every denial is asserted inside plpgsql; any unexpected outcome raises.
-- =============================================================================

\set ON_ERROR_STOP on
SET search_path = qahwa, public;

-- Helper: run stmt, expect it to FAIL. Raises if it unexpectedly succeeds.
CREATE OR REPLACE FUNCTION pg_temp.expect_fail(label text, stmt text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    EXECUTE stmt;
    RAISE EXCEPTION 'SECURITY TEST FAILED (should have been denied): %', label;
EXCEPTION
    WHEN insufficient_privilege THEN
        RAISE NOTICE 'OK (denied): %', label;
    WHEN undefined_table THEN
        RAISE EXCEPTION 'SECURITY TEST ERROR: % — table missing?', label;
    WHEN others THEN
        -- Some denials surface as other errors (e.g. trigger RAISE, lock errors)
        IF SQLERRM LIKE '%forbidden%' OR SQLERRM LIKE '%cannot%' OR SQLERRM LIKE '%permission%'
           OR SQLERRM LIKE '%denied%' OR SQLERRM LIKE '%owner%' OR SQLERRM LIKE '%privileges%' THEN
            RAISE NOTICE 'OK (denied): % [%]', label, SQLSTATE;
        ELSE
            RAISE;
        END IF;
END;
$$;

-- 1. Ledger modifications denied
SELECT pg_temp.expect_fail('UPDATE match_results',
    'UPDATE qahwa.match_results SET duration_seconds = 0');
SELECT pg_temp.expect_fail('DELETE match_results',
    'DELETE FROM qahwa.match_results');
SELECT pg_temp.expect_fail('UPDATE xp_transactions',
    'UPDATE qahwa.xp_transactions SET xp_delta = 0');
SELECT pg_temp.expect_fail('DELETE xp_transactions',
    'DELETE FROM qahwa.xp_transactions');
SELECT pg_temp.expect_fail('TRUNCATE match_results',
    'TRUNCATE qahwa.match_results');
SELECT pg_temp.expect_fail('TRUNCATE xp_transactions',
    'TRUNCATE qahwa.xp_transactions');

-- 2. DDL / role management denied
SELECT pg_temp.expect_fail('CREATE TABLE',
    'CREATE TABLE qahwa.evil (id int)');
SELECT pg_temp.expect_fail('CREATE ROLE',
    'CREATE ROLE evil_role LOGIN');
SELECT pg_temp.expect_fail('CREATE SCHEMA',
    'CREATE SCHEMA evil_schema');
SELECT pg_temp.expect_fail('GRANT to self-escalate',
    'GRANT qahwa_admin TO qahwa_app');
SELECT pg_temp.expect_fail('SET ROLE qahwa_admin',
    'SET ROLE qahwa_admin');
SELECT pg_temp.expect_fail('ALTER qahwa_admin',
    'ALTER ROLE qahwa_admin LOGIN');
SELECT pg_temp.expect_fail('DROP ledger table',
    'DROP TABLE qahwa.match_results');
SELECT pg_temp.expect_fail('ALTER immutable table',
    'ALTER TABLE qahwa.xp_transactions ADD COLUMN evil int');

-- 3. Permitted operations MUST succeed
DO $$
BEGIN
    -- SELECT on ledgers is allowed
    PERFORM count(*) FROM qahwa.match_results;
    PERFORM count(*) FROM qahwa.xp_transactions;
    RAISE NOTICE 'OK (allowed): SELECT ledgers';

    -- INSERT privilege must exist on ledgers (settlement path). The actual
    -- INSERT with valid fixtures is exercised in test_transactions.sql.
    IF NOT has_table_privilege('qahwa_app', 'qahwa.match_results', 'INSERT')
       OR NOT has_table_privilege('qahwa_app', 'qahwa.xp_transactions', 'INSERT') THEN
        RAISE EXCEPTION 'SECURITY TEST FAILED: qahwa_app cannot INSERT into ledgers';
    END IF;
    RAISE NOTICE 'OK (allowed): INSERT privilege on ledgers';

    -- Mutable application tables remain writable
    IF NOT has_table_privilege('qahwa_app', 'qahwa.users', 'UPDATE')
       OR NOT has_table_privilege('qahwa_app', 'qahwa.messages', 'INSERT')
       OR NOT has_table_privilege('qahwa_app', 'qahwa.friend_requests', 'DELETE') THEN
        RAISE EXCEPTION 'SECURITY TEST FAILED: missing DML on mutable tables';
    END IF;
    RAISE NOTICE 'OK (allowed): DML on mutable tables';

    -- But users must NOT be deletable by the app (account deletion is admin-only)
    IF has_table_privilege('qahwa_app', 'qahwa.users', 'DELETE') THEN
        RAISE EXCEPTION 'SECURITY TEST FAILED: qahwa_app can DELETE users';
    END IF;
    RAISE NOTICE 'OK (denied): DELETE on users';
END
$$;

-- 4. qahwa_admin is not login-able
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_admin' AND rolcanlogin) THEN
        RAISE EXCEPTION 'SECURITY TEST FAILED: qahwa_admin is a LOGIN role';
    END IF;
    RAISE NOTICE 'OK: qahwa_admin is NOLOGIN';
END
$$;

-- 5. qahwa_app cannot see other schemas' objects / no CREATE on schema
DO $$
BEGIN
    IF has_schema_privilege('qahwa_app', 'qahwa', 'CREATE') THEN
        RAISE EXCEPTION 'SECURITY TEST FAILED: qahwa_app has CREATE on qahwa schema';
    END IF;
    RAISE NOTICE 'OK: qahwa_app has no CREATE on schema qahwa';
END
$$;

DROP FUNCTION pg_temp.expect_fail(text, text);

\echo '=== test_security.sql PASSED ==='
