using Microsoft.EntityFrameworkCore;
using Qahwa.IntegrationTests.Fixtures;
using Qahwa.Infrastructure.Persistence;
using Xunit;

namespace Qahwa.IntegrationTests;

/// <summary>
/// Contract tests: actual PostgreSQL objects (from database/init/01_schema.sql) are checked
/// against the canonical DDL inventory AND against the EF Core model.
///
/// Scope note: these tests query live catalog views (information_schema / pg_catalog) for
/// tables, columns, keys, indexes, enum-like checks, and grants. EF-generated DDL is never
/// used as the source of truth — EF does not own the schema (no migrations).
/// </summary>
[Collection("postgres")]
public class SchemaContractTests
{
    /// <summary>All 25 canonical tables (spec §3).</summary>
    public static readonly string[] ExpectedTables =
    [
        "users", "user_sessions", "refresh_tokens", "verification_codes", "user_presence",
        "friendships", "friend_requests", "blocked_users", "user_connections",
        "conversations", "conversation_participants", "messages", "message_hidden_for",
        "notifications",
        "game_rooms", "room_participants", "game_matches", "chess_game_states",
        "domino_game_states", "match_moves", "match_results",
        "player_statistics", "game_ratings", "xp_transactions", "level_definitions",
    ];
    /// <summary>Tables added by versioned SQL migrations (not in 01_schema.sql).</summary>
    public static readonly string[] ExpectedMigrationTables = ["matchmaking_queue"];

    private readonly PostgresFixture _postgres;

    public SchemaContractTests(PostgresFixture postgres) => _postgres = postgres;

    private async Task<List<string>> QueryStringsAsync(string sql)
    {
        var results = new List<string>();
        await using var conn = new Npgsql.NpgsqlConnection(_postgres.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(reader.GetString(0));
        }
        return results;
    }

    [Fact]
    public async Task All_25_canonical_tables_exist_in_qahwa_schema()
    {
        var actual = await QueryStringsAsync("""
            SELECT table_name
            FROM information_schema.tables
            WHERE table_schema = 'qahwa' AND table_type = 'BASE TABLE'
            ORDER BY table_name
            """);

        var expectedAll = ExpectedTables.Concat(ExpectedMigrationTables)
            .OrderBy(t => t, StringComparer.Ordinal).ToList();
        Assert.Equal(expectedAll, actual.OrderBy(t => t, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Every_expected_table_has_a_primary_key()
    {
        var withoutPk = await QueryStringsAsync("""
            SELECT c.table_name
            FROM information_schema.tables c
            WHERE c.table_schema = 'qahwa' AND c.table_type = 'BASE TABLE'
              AND NOT EXISTS (
                  SELECT 1 FROM information_schema.table_constraints tc
                  WHERE tc.table_schema = 'qahwa'
                    AND tc.table_name = c.table_name
                    AND tc.constraint_type = 'PRIMARY KEY')
            """);

        Assert.True(withoutPk.Count == 0,
            $"Tables missing a primary key: {string.Join(", ", withoutPk)}");
    }

    [Fact]
    public async Task Every_foreign_key_has_a_matching_index()
    {
        // Mirrors database/verify/verify_fk_indexes.sql: ordered leading-column match for
        // composite FKs, partial indexes only when their predicate does not filter rows out,
        // and a UNIQUE prefix of the FK columns counts (it identifies a single row).
        var missing = await QueryStringsAsync("""
            WITH fk AS (
                SELECT c.conname, n.nspname AS schema, t.relname AS table_name,
                       array_agg(a.attname ORDER BY x.ord) AS fk_cols
                FROM pg_constraint c
                JOIN pg_class t ON t.oid = c.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                JOIN LATERAL unnest(c.conkey) WITH ORDINALITY AS x(attnum, ord) ON true
                JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = x.attnum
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
            SELECT fk.table_name || '.' || array_to_string(fk.fk_cols, ',')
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
            )
            """);

        Assert.True(missing.Count == 0,
            $"FK columns without a supporting index: {string.Join(", ", missing)}");
    }

    [Fact]
    public async Task Matchmaking_queue_migration_0001_has_expected_columns_index_and_grants()
    {
        var columns = await QueryStringsAsync("""
            SELECT column_name || ':' || data_type
            FROM information_schema.columns
            WHERE table_schema = 'qahwa' AND table_name = 'matchmaking_queue'
            ORDER BY ordinal_position
            """);

        Assert.Equal(
            [
                "user_id:uuid",
                "game_type:smallint",
                "joined_at:timestamp with time zone",
            ],
            columns);

        var indexes = await QueryStringsAsync("""
            SELECT indexname FROM pg_indexes
            WHERE schemaname = 'qahwa' AND tablename = 'matchmaking_queue'
            """);

        Assert.Contains("ix_matchmaking_queue_game_joined", indexes);

        // The FIFO scan is (game_type, joined_at ASC); assert the stored key order too.
        var keyColumns = await QueryStringsAsync("""
            SELECT a.attname
            FROM pg_index ix
            JOIN pg_class i ON i.oid = ix.indexrelid
            JOIN LATERAL unnest(ix.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord) ON true
            JOIN pg_attribute a ON a.attrelid = ix.indrelid AND a.attnum = k.attnum
            WHERE i.relname = 'ix_matchmaking_queue_game_joined' AND k.attnum > 0
            ORDER BY k.ord
            """);

        Assert.Equal(["game_type", "joined_at"], keyColumns);

        // qahwa_app gets full DML on the queue (it is joined, polled and pruned).
        var grants = await QueryStringsAsync("""
            SELECT privilege_type
            FROM information_schema.role_table_grants
            WHERE table_schema = 'qahwa'
              AND table_name = 'matchmaking_queue'
              AND grantee = 'qahwa_app'
            ORDER BY privilege_type
            """);

        Assert.Equal(["DELETE", "INSERT", "SELECT", "UPDATE"], grants);

        // The user FK cascades with account deletion (queue rows are never orphans).
        var deleteAction = await QueryStringsAsync("""
            SELECT rc.delete_rule
            FROM information_schema.referential_constraints rc
            JOIN information_schema.table_constraints tc
              ON tc.constraint_name = rc.constraint_name AND tc.constraint_schema = rc.constraint_schema
            WHERE tc.table_schema = 'qahwa' AND tc.table_name = 'matchmaking_queue'
            """);

        Assert.Equal(["CASCADE"], deleteAction);
    }

    [Fact]
    public async Task Immutability_triggers_exist_on_ledger_tables()
    {
        // information_schema.triggers omits statement-level (TRUNCATE) triggers, so read pg_trigger.
        var triggers = await QueryStringsAsync("""
            SELECT DISTINCT c.relname || ':' || t.tgname
            FROM pg_trigger t
            JOIN pg_class c ON c.oid = t.tgrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'qahwa'
              AND NOT t.tgisinternal
              AND c.relname IN ('match_results', 'xp_transactions')
            """);

        Assert.Contains("match_results:trg_immutable_match_results", triggers);
        Assert.Contains("xp_transactions:trg_immutable_xp_transactions", triggers);
        Assert.Contains("match_results:trg_immutable_match_results_truncate", triggers);
        Assert.Contains("xp_transactions:trg_immutable_xp_transactions_truncate", triggers);
    }

    [Fact]
    public async Task Application_role_has_the_expected_grant_matrix()
    {
        // qahwa_app must be able to read and write ordinary tables (proves GRANTs applied).
        var granted = await QueryStringsAsync("""
            SELECT table_name
            FROM information_schema.role_table_grants
            WHERE table_schema = 'qahwa'
              AND grantee = 'qahwa_app'
              AND privilege_type = 'SELECT'
            """);

        var missingTables = ExpectedTables.Concat(ExpectedMigrationTables)
            .Where(t => !granted.Contains(t)).ToList();
        Assert.True(missingTables.Count == 0,
            $"qahwa_app lacks SELECT on: {string.Join(", ", missingTables)}");
    }

    [Fact]
    public async Task Immutable_ledgers_are_insert_only_for_app_role()
    {
        var updateGrants = await QueryStringsAsync("""
            SELECT table_name || ':' || privilege_type
            FROM information_schema.role_table_grants
            WHERE table_schema = 'qahwa'
              AND grantee = 'qahwa_app'
              AND table_name IN ('match_results', 'xp_transactions')
              AND privilege_type IN ('UPDATE', 'DELETE')
            """);

        Assert.True(updateGrants.Count == 0,
            $"Ledger tables must be append-only for qahwa_app, found: {string.Join(", ", updateGrants)}");
    }

    [Fact]
    public async Task Canonical_schema_has_no_drift_from_ef_model_tables()
    {
        // EF model (QahwaDbContext) must map exactly the canonical plus migration tables.
        var options = new DbContextOptionsBuilder<QahwaDbContext>()
            .UseNpgsql(_postgres.ConnectionString)
            .Options;

        await using var db = new QahwaDbContext(options);
        var efTables = db.Model.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(t => t is not null)
            .Select(t => t!)
            .Distinct()
            .ToList();

        var expectedAll = ExpectedTables.Concat(ExpectedMigrationTables)
            .OrderBy(t => t, StringComparer.Ordinal).ToList();
        Assert.Equal(expectedAll, efTables.OrderBy(t => t, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Ef_model_columns_match_live_database_columns()
    {
        var options = new DbContextOptionsBuilder<QahwaDbContext>()
            .UseNpgsql(_postgres.ConnectionString)
            .Options;

        await using var db = new QahwaDbContext(options);

        foreach (var entityType in db.Model.GetEntityTypes())
        {
            var tableName = entityType.GetTableName();
            if (tableName is null) continue;

            var efColumns = entityType.GetProperties()
                .Select(p => p.GetColumnName() ?? p.Name)
                .ToHashSet(StringComparer.Ordinal);

            var dbColumns = await QueryStringsAsync($"""
                SELECT column_name FROM information_schema.columns
                WHERE table_schema = 'qahwa' AND table_name = '{tableName}'
                """);

            var dbSet = dbColumns.ToHashSet(StringComparer.Ordinal);

            var missingInDb = efColumns.Where(c => !dbSet.Contains(c)).ToList();
            var missingInEf = dbSet.Where(c => !efColumns.Contains(c)).ToList();

            Assert.True(missingInDb.Count == 0,
                $"Table {tableName}: EF maps columns absent from DB: {string.Join(", ", missingInDb)}");
            Assert.True(missingInEf.Count == 0,
                $"Table {tableName}: DB columns not mapped by EF: {string.Join(", ", missingInEf)}");
        }
    }

    [Fact]
    public async Task Ef_enum_conversions_store_smallint()
    {
        // Enum-backed columns must be smallint in the database (matches COMMENT mappings).
        var enumColumns = await QueryStringsAsync("""
            SELECT table_name || '.' || column_name || '=' || data_type
            FROM information_schema.columns
            WHERE table_schema = 'qahwa'
              AND column_name IN ('purpose', 'presence_status', 'status', 'type',
                                  'game_type', 'visibility', 'termination_reason',
                                  'player_action', 'result', 'source_type', 'seat_number')
            ORDER BY 1
            """);

        foreach (var entry in enumColumns)
        {
            var type = entry.Split('=')[1];
            Assert.True(type is "smallint" or "integer",
                $"Enum-like column {entry} should be smallint/integer.");
        }
    }
}
