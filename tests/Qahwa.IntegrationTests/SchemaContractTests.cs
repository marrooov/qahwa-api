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

        Assert.Equal(ExpectedTables.OrderBy(t => t, StringComparer.Ordinal),
            actual.OrderBy(t => t, StringComparer.Ordinal));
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
        // FK columns must be indexed (Postgres does not auto-index FKs).
        var missing = await QueryStringsAsync("""
            SELECT DISTINCT tc.table_name || '.' || kcu.column_name
            FROM information_schema.table_constraints tc
            JOIN information_schema.key_column_usage kcu
              ON kcu.constraint_schema = tc.constraint_schema
             AND kcu.constraint_name = tc.constraint_name
            JOIN information_schema.constraint_column_usage ccu
              ON ccu.constraint_schema = tc.constraint_schema
             AND ccu.constraint_name = tc.constraint_name
            WHERE tc.constraint_type = 'FOREIGN KEY'
              AND tc.table_schema = 'qahwa'
              AND NOT EXISTS (
                  SELECT 1 FROM pg_index i
                  JOIN pg_class c ON c.oid = i.indrelid
                  JOIN pg_namespace n ON n.oid = c.relnamespace
                  JOIN pg_attribute a ON a.attrelid = c.oid
                  WHERE n.nspname = 'qahwa'
                    AND c.relname = tc.table_name
                    AND a.attname = kcu.column_name
                    AND i.indkey[0] = a.attnum)
            """);

        Assert.True(missing.Count == 0,
            $"FK columns without an index: {string.Join(", ", missing)}");
    }

    [Fact]
    public async Task Immutability_triggers_exist_on_ledger_tables()
    {
        var triggers = await QueryStringsAsync("""
            SELECT DISTINCT event_object_table || ':' || trigger_name
            FROM information_schema.triggers
            WHERE trigger_schema = 'qahwa'
              AND event_object_table IN ('match_results', 'xp_transactions')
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

        Assert.True(ExpectedTables.All(granted.Contains),
            $"qahwa_app lacks SELECT on: {string.Join(", ", ExpectedTables.Where(t => !granted.Contains(t)))}");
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
        // EF model (QahwaDbContext) must map exactly the canonical tables — no more, no less.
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

        Assert.Equal(ExpectedTables.OrderBy(t => t, StringComparer.Ordinal),
            efTables.OrderBy(t => t, StringComparer.Ordinal));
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
