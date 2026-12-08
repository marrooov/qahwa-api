-- Migration history table for database/migrations/ scripts.
-- Created by the migration runner (not part of the canonical init schema).
-- Each row records one applied upgrade script from database/migrations/.

CREATE TABLE IF NOT EXISTS qahwa_schema_migrations (
    version        text        PRIMARY KEY,
    script_name    text        NOT NULL,
    checksum       text        NOT NULL,
    applied_at     timestamptz NOT NULL DEFAULT now(),
    applied_by     text        NOT NULL DEFAULT current_user
);

COMMENT ON TABLE qahwa_schema_migrations IS
    'Applied upgrade scripts from database/migrations/. Init schema (database/init/01_schema.sql) is not tracked here.';

-- The application role (qahwa_app) has no DDL rights: it only ever READS this table to verify
-- checksums, and it must be able to do so even when this script was executed by a superuser
-- other than qahwa_admin (in that case the default privileges of qahwa_admin do not apply).
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'qahwa_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON qahwa_schema_migrations TO qahwa_app';
    END IF;
END
$$;
