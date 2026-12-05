-- =============================================================================
-- verify_fk_indexes.sql — catalog audit: every foreign key must have a
-- supporting index. Handles composite FKs (ordered leading columns), partial
-- and expression indexes. A partial index only counts if its predicate is
-- provably satisfied by FK matching, i.e. it does NOT filter out rows where
-- the FK columns are non-null (predicates like "WHERE status = 0" are NOT
-- sufficient; "WHERE col IS NOT NULL" IS sufficient for a nullable FK column).
-- Run as superuser:
--   psql -U <superuser> -d <db> -v ON_ERROR_STOP=1 -f database/verify/verify_fk_indexes.sql
-- Prints one row per unsupported FK; asserts none exist.
-- =============================================================================

\set ON_ERROR_STOP on

WITH fk_cols AS (
    SELECT
        c.conname AS fk_name,
        n.nspname AS schema,
        t.relname AS table_name,
        af.attname AS col_name,
        fgn.nspname AS ref_schema,
        fgt.relname AS ref_table,
        x.ord AS col_order,
        c.confdeltype
    FROM pg_constraint c
    JOIN pg_class t ON t.oid = c.conrelid
    JOIN pg_namespace n ON n.oid = t.relnamespace
    JOIN LATERAL unnest(c.conkey) WITH ORDINALITY AS x(attnum, ord) ON true
    JOIN pg_attribute af ON af.attrelid = c.conrelid AND af.attnum = x.attnum
    JOIN pg_class fgt ON fgt.oid = c.confrelid
    JOIN pg_namespace fgn ON fgn.oid = fgt.relnamespace
    WHERE c.contype = 'f'
      AND n.nspname = 'qahwa'          -- adjust: audits FKs defined in schema qahwa
),
fk AS (
    SELECT
        fk_name, schema, table_name, ref_schema, ref_table, confdeltype,
        array_agg(col_name ORDER BY col_order) AS fk_col_array
    FROM fk_cols
    GROUP BY fk_name, schema, table_name, ref_schema, ref_table, confdeltype
),
idx AS (
    SELECT
        n.nspname AS schema,
        t.relname AS table_name,
        i.relname AS index_name,
        indisunique,
        indpred IS NOT NULL AS is_partial,
        pg_get_expr(ix.indpred, ix.indrelid) AS pred_expr,
        -- is the partial predicate only "fk cols IS NOT NULL" (safe for FK lookups)?
        (pg_get_expr(ix.indpred, ix.indrelid) ~ 'IS NOT NULL'::text
         AND pg_get_expr(ix.indpred, ix.indrelid) !~ 'status|is_|deleted|revoked|consumed'::text) AS pred_ok_for_fk,
        indkey::int2[] AS key_cols,   -- 0 = expression column
        (SELECT array_agg(a.attname ORDER BY k.ord)
         FROM unnest(ix.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord)
         JOIN pg_attribute a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum
         WHERE k.attnum > 0) AS key_col_names,
        am.amname AS index_type
    FROM pg_index ix
    JOIN pg_class i ON i.oid = ix.indexrelid
    JOIN pg_class t ON t.oid = ix.indrelid
    JOIN pg_namespace n ON n.oid = t.relnamespace
    JOIN pg_am am ON am.oid = i.relam
    WHERE n.nspname = 'qahwa'
),
audit AS (
    SELECT
        f.schema || '.' || f.table_name || ' (' || array_to_string(f.fk_col_array, ', ') || ')'
            || ' -> ' || f.ref_schema || '.' || f.ref_table AS fk,
        f.fk_name,
        EXISTS (
            SELECT 1 FROM idx
            WHERE idx.schema = f.schema
              AND idx.table_name = f.table_name
              AND idx.index_type IN ('btree', 'hash')   -- RI scans support these
              AND (
                  -- 1. Exact ordered leading-column match on all FK columns
                  (idx.key_col_names[1:array_length(f.fk_col_array, 1)] = f.fk_col_array
                   AND (NOT idx.is_partial OR idx.pred_ok_for_fk))
                  OR
                  -- 2. UNIQUE index on a strict prefix of the FK columns:
                  --    the prefix uniquely identifies at most one row, so the
                  --    remaining FK columns are filtered on that single row
                  --    (e.g. composite FK (id, last_message_id) served by PK(id))
                  (idx.indisunique
                   AND array_length(idx.key_col_names, 1) < array_length(f.fk_col_array, 1)
                   AND idx.key_col_names
                       = f.fk_col_array[1:array_length(idx.key_col_names, 1)]
                   AND NOT idx.is_partial)
              )
        ) AS has_index
    FROM fk f
)
SELECT fk, fk_name,
       CASE WHEN has_index THEN 'OK' ELSE 'MISSING SUPPORTING INDEX' END AS status
FROM audit
ORDER BY has_index, fk;

-- Hard assert: no unsupported FKs
DO $$
DECLARE bad int;
BEGIN
    WITH fk AS (
        SELECT c.conname, n.nspname AS schema, t.relname AS table_name,
               array_agg(af.attname ORDER BY x.ord) AS fk_cols
        FROM pg_constraint c
        JOIN pg_class t ON t.oid = c.conrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        JOIN LATERAL unnest(c.conkey) WITH ORDINALITY AS x(attnum, ord) ON true
        JOIN pg_attribute af ON af.attrelid = c.conrelid AND af.attnum = x.attnum
        WHERE c.contype = 'f' AND n.nspname = 'qahwa'
        GROUP BY c.oid, c.conname, n.nspname, t.relname
    ),
    idx AS (
        SELECT n.nspname AS schema, t.relname AS table_name,
               pg_get_expr(ix.indpred, ix.indrelid) AS pred_expr,
               ix.indpred IS NOT NULL AS is_partial,
               ix.indisunique AS is_unique,
               (SELECT array_agg(a.attname ORDER BY k.ord)
                FROM unnest(ix.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord)
                JOIN pg_attribute a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum
                WHERE k.attnum > 0) AS key_col_names,
               am.amname AS index_type
        FROM pg_index ix
        JOIN pg_class i ON i.oid = ix.indexrelid
        JOIN pg_class t ON t.oid = ix.indrelid
        JOIN pg_namespace n ON n.oid = t.relnamespace
        JOIN pg_am am ON am.oid = i.relam
        WHERE n.nspname = 'qahwa'
    )
    SELECT count(*) INTO bad
    FROM fk
    WHERE NOT EXISTS (
        SELECT 1 FROM idx
        WHERE idx.schema = fk.schema
          AND idx.table_name = fk.table_name
          AND idx.index_type IN ('btree', 'hash')
          AND (
              (idx.key_col_names[1:array_length(fk.fk_cols, 1)] = fk.fk_cols
               AND (NOT idx.is_partial
                    OR (idx.pred_expr ~ 'IS NOT NULL'
                        AND idx.pred_expr !~ 'status|is_|deleted|revoked|consumed')))
              OR
              (idx.is_unique
               AND array_length(idx.key_col_names, 1) < array_length(fk.fk_cols, 1)
               AND idx.key_col_names = fk.fk_cols[1:array_length(idx.key_col_names, 1)]
               AND NOT idx.is_partial)
          )
    );
    IF bad > 0 THEN
        RAISE EXCEPTION 'FK INDEX AUDIT FAILED: % foreign key(s) without supporting index', bad;
    END IF;
    RAISE NOTICE 'OK: all foreign keys in schema qahwa have supporting indexes';
END
$$;

\echo '=== verify_fk_indexes.sql PASSED ==='
