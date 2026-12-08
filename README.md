# Qahwa backend

Phases 1–9 of the Qahwa social-gaming backend are shipped: the .NET 10 modular-monolith foundation
(Identity, Profiles, Social, Messaging, Gaming with authoritative Chess and Dominoes, Progression
settlement), plus Matchmaking (rev 2.7) and Notifications, email-OTP, Admin and Daily Bonus
(rev 2.8). The active solution is located in [`qahwa-api/Qahwa.slnx`](qahwa-api/Qahwa.slnx).

It contains `Qahwa.Api` as the composition root, shared technical building blocks, EF Core 10 /
PostgreSQL 16 persistence mappings, the modules (Identity, Profiles, Social, Messaging, Gaming,
Progression, Notifications, Admin), SQL initialization and upgrade scripts, and unit, integration,
and architecture tests.

Open the solution in Visual Studio 2026 (or newer) with the .NET 10 workload. The documented
local-development process, configuration contract (`ConnectionStrings__Qahwa`), Docker setup,
endpoint ports, and verification commands are in [`qahwa-api/README.md`](qahwa-api/README.md) —
including complete **Postman** usage instructions (import `qahwa-api/postman/Qahwa API.postman_collection.json`
plus the `Qahwa Local` environment and follow the phased walkthrough) and **Flutter** client
instructions (auth/refresh, REST calls, SignalR hub `/hubs/qahwa`, and the Chess/Domino move
grammars). The architecture and canonical schema decisions are in
[`qahwa_architecture_database_schema_spec.md`](qahwa_architecture_database_schema_spec.md).

The nested `qahwa-api` repository is pushed to `origin/main` first, then this repository, so the
recorded nested-repo pointer always resolves to a commit that exists on the remote.
