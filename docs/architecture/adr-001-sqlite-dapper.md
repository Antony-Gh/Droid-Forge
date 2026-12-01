# ADR 001: SQLite Persistence with Microsoft.Data.Sqlite and Dapper

- **Status**: Accepted (2026-12-01)
- **Context**: DroidForge requires SQLite persistence with schema migrations, repository abstractions, transactions, appropriate indexes, and schema versioning, choosing between Entity Framework Core with SQLite and Dapper with `Microsoft.Data.Sqlite`.

## Decision

Select **`Microsoft.Data.Sqlite` (10.0.15) + `Dapper` (2.1.100)** paired with an explicit transactional SQL migration runner (`DatabaseMigrator` backed by a `schema_migrations` table).

## Rationale

1. **Fast Desktop Startup**: Avoids EF Core runtime model building and expression tree compilation during cold desktop startup.
2. **Explicit DDL & Indexes**: Foreign keys (`PRAGMA foreign_keys = ON`), WAL concurrency (`PRAGMA journal_mode = WAL`), `ON DELETE CASCADE` rules, and composite indexes are authored directly in readable SQL migrations.
3. **Deterministic Transactions & Safe Online Backup**: Multi-table writes (`operations` + `operation_logs`) run inside explicit `SqliteTransaction` scopes, and `SqliteConnection.BackupDatabase` enables WAL-safe verified migration from legacy pre-rebranding `droidlab.db` databases into `droidforge.db`.
4. **Minimal Dependency Footprint**: Keeps `DroidForge.Infrastructure` lean, auditable, and aligned with .NET 10.
