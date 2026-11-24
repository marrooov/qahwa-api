# Qahwa API

Qahwa is a .NET 10 modular-monolith foundation for the Qahwa social gaming API. Phase 2 establishes the composition root, database contract, operational middleware, real-time host, and test harness; it does not implement product endpoints or game rules yet.

## Solution layout

```text
src/
  Qahwa.Api/             ASP.NET Core composition root, HTTP infrastructure, SignalR
  Qahwa.BuildingBlocks/  Shared technical primitives only
  Qahwa.Infrastructure/  EF Core mappings and SQL migration runner
  Modules/               Identity, Profiles, Social, Messaging, Gaming, Progression
tests/
  Qahwa.UnitTests/          Unit coverage for shared/infrastructure behavior
  Qahwa.IntegrationTests/   Disposable PostgreSQL 16 + WebApplicationFactory coverage
  Qahwa.ArchitectureTests/  Module-boundary rules
database/
  init/01_schema.sql        Canonical fresh-database schema
  migrations/               Ordered upgrade scripts and migration history support
```

`Qahwa.Api` is the only composition root. Modules must not reference another module; `Qahwa.BuildingBlocks` contains no business entities or persistence. The architecture test project enforces these boundaries.

## Prerequisites

- .NET SDK 10.0.x
- Docker Desktop for PostgreSQL and integration tests
- Visual Studio 2026 (or newer) with the .NET 10 workload, or the .NET CLI

Open `Qahwa.slnx` in Visual Studio. The launch profiles serve HTTP at `http://localhost:5148` and HTTPS at `https://localhost:7100` (with HTTP also available at port 5148).

## Configuration

The application connection-string contract is `ConnectionStrings:Qahwa`, supplied as the environment variable `ConnectionStrings__Qahwa`.

Docker Compose reads `.env` for its own interpolation only; it does **not** configure `dotnet run`. Copy `.env.example` to `.env` for Compose, then use User Secrets or an explicit environment variable for the API:

```powershell
Copy-Item .env.example .env
docker compose up -d postgres
dotnet user-secrets --project src/Qahwa.Api set "ConnectionStrings:Qahwa" "Host=localhost;Port=5433;Database=qahwa;Username=qahwa_app;Password=<your-app-password>"
dotnet run --project src/Qahwa.Api
```

`.env` is ignored. `.env.example` contains local-development placeholders only. Never use the bootstrap database role from application configuration.

Optional JWT settings are `Jwt:Issuer`, `Jwt:Audience`, and `Jwt:SigningKey` (`Jwt__Issuer`, `Jwt__Audience`, and `Jwt__SigningKey` in environment variables). If any JWT settings are provided, startup validates the complete set and signing-key length. CORS is configured with `Cors:AllowedOrigins`; native Flutter clients are not treated as browser origins.

## Database lifecycle

`database/init/01_schema.sql` is the canonical script for a fresh PostgreSQL 16 database. EF Core maps the schema but does not generate or apply migrations.

For an existing database, add immutable ordered scripts under `database/migrations/`; `qahwa_schema_migrations` records their version and checksum. The migration runner is deliberately separate from initialization. Do not delete or reuse database volumes when testing.

## API surface

- `GET /health/live` checks process liveness without PostgreSQL.
- `GET /health/ready` performs an inexpensive connectivity check without leaking database details.
- OpenAPI JSON is generated in Development at `/openapi/v1.json`; Swagger UI is at `/swagger`.
- SignalR is hosted at `/hubs/qahwa` and requires authentication.

The pipeline uses centralized ProblemDetails, SQLSTATE-safe constraint mapping, configured forwarded headers, authentication before authorization, and separate anonymous/authenticated rate-limit policies.

## Identity vertical slice

The Identity module exposes these endpoints:

- `POST /api/auth/register` — creates a user plus offline presence, level-1 statistics, and Chess/Domino ratings atomically.
- `POST /api/auth/login` — accepts a username or email and returns a JWT/opaque refresh-token pair.
- `POST /api/auth/refresh` — rotates a refresh token. Reusing a rotated or revoked token revokes its entire session.
- `POST /api/auth/logout`, `GET /api/auth/me`, `GET /api/auth/sessions`, and `DELETE /api/auth/sessions/{id}` require a valid JWT. Session deletion deliberately returns 404 for another user’s session.

Passwords use Argon2id PHC strings with a new 16-byte salt per password, 64 MiB memory, 3 iterations, 2 parallel lanes, and a 32-byte derived key. Refresh tokens are random 48-byte Base64Url values; only their lowercase SHA-256 digest is persisted. JWTs contain `sub`, `username`, `sid`, `jti`, `iat`, and `exp`, with zero clock skew.

```powershell
$body = @{ username='qahwa_user'; email='user@example.test'; password='CorrectHorseBatteryStaple!' } | ConvertTo-Json
Invoke-RestMethod http://localhost:5148/api/auth/register -Method Post -ContentType application/json -Body $body
$login = Invoke-RestMethod http://localhost:5148/api/auth/login -Method Post -ContentType application/json -Body (@{ identifier='qahwa_user'; password='CorrectHorseBatteryStaple!' } | ConvertTo-Json)
Invoke-RestMethod http://localhost:5148/api/auth/me -Headers @{ Authorization = "Bearer $($login.accessToken)" }
$next = Invoke-RestMethod http://localhost:5148/api/auth/refresh -Method Post -ContentType application/json -Body (@{ refreshToken=$login.refreshToken } | ConvertTo-Json)
Invoke-RestMethod http://localhost:5148/api/auth/logout -Method Post -Headers @{ Authorization = "Bearer $($next.accessToken)" }
```

SignalR connections at `/hubs/qahwa?access_token=<jwt>` validate the session ID, write `user_connections`, and update the `user_presence` projection. On the final disconnect, the connection row is removed and presence is returned to offline.

## Build and test

```powershell
dotnet restore Qahwa.slnx
dotnet build Qahwa.slnx --no-restore
dotnet test Qahwa.slnx --no-build
```

Integration tests start a fresh disposable `postgres:16` Testcontainers instance and load `database/init/01_schema.sql`; they never target the Compose development volume. Docker must be running for that test project.

Run the SQL verification scripts only against a disposable database:

```powershell
./database/verify/Compare-SpecSql.ps1
```

## Phase 2 scope remaining

Business use cases (registration, login, profile workflows, social, messaging, room management, chess rules, and progression settlement) are added inside their module projects in future phases. Domino and notifications do not yet have independent module projects.
