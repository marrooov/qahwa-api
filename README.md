# Qahwa backend

Phase 2 is a .NET 10 modular-monolith foundation for the Qahwa social-gaming backend; Phases 3–7 (Identity, Profiles/Social, Messaging, Gaming, and Progression settlement) have since shipped on top of it. The active solution is located in [`qahwa-api/Qahwa.slnx`](qahwa-api/Qahwa.slnx).

It contains `Qahwa.Api` as the composition root, shared technical building blocks, EF Core 10/PostgreSQL 16 persistence mappings, the MVP modules (Identity, Profiles, Social, Messaging, Gaming, and Progression), SQL initialization and upgrade scripts, and unit, integration, and architecture tests.

Open the solution in Visual Studio 2026 (or newer) with the .NET 10 workload. The documented local-development process, configuration contract (`ConnectionStrings__Qahwa`), Docker setup, endpoint ports, and verification commands are in [`qahwa-api/README.md`](qahwa-api/README.md). The architecture and canonical schema decisions are in [`qahwa_architecture_database_schema_spec.md`](qahwa_architecture_database_schema_spec.md).

No commit or push has been made.
