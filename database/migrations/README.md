# Database migrations

Ordered upgrade scripts for an **already-initialized** database.

- `database/init/01_schema.sql` — canonical schema for a **fresh** database (run once by Docker init).
- `database/migrations/*.sql` — subsequent **incremental** upgrades, applied in filename order.

## Rules

1. Never edit or renumber an applied migration. Fix mistakes with a new migration.
2. Name files `NNNN_description.sql` (zero-padded, strictly increasing).
3. Each script must be idempotent-safe to re-run **or** the runner marks it applied atomically.
4. The runner records `version`, `script_name`, `checksum`, `applied_at` in
   `qahwa_schema_migrations` (created by `0000_create_migration_history.sql`).
5. The init script and migrations are **separate** paths: a fresh database runs init only;
   an existing database runs only pending migrations.

## Checksums

The runner stores a SHA-256 checksum of each script. If an already-applied script's content
changes, the runner fails fast instead of silently diverging from the recorded history.
