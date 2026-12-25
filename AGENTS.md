# Pulsas

For authorized Itsaplan calls, use AtvirasTinklas team 5, project 77 (`5.PULSAS`),
and issues `PULSAS-N`. This mapping grants no write access.

Run `mise run check-slop` after the final implementation edits. Fix findings
caused by the task; report unrelated findings or blocked checks. Never change the
baseline to make a task pass.

## Dependency restores and security updates

For authorized development in this repository, restore declared NuGet packages,
.NET tools, and npm dependencies from existing configured sources. Use
`--ignore-scripts` for npm restores and updates.

When a documented CVE affects a resolved version, apply the smallest compatible
non-major update that fixes it, updating a parent dependency if necessary.
Include only required manifest and lockfile changes. Review the diff, confirm
the resolved version is no longer affected, and run affected builds and tests.

New sources, install scripts, disabling checks, major updates, and unrelated
upgrades require separate approval.

## Standing permissions for PULSAS-145 through PULSAS-159

Only for these issues in this repository:

- Make one local commit per completed, reviewed, and verified issue on the
  user-selected working branch. Include only that issue's changes.
- Start and stop task-owned local Aspire runs using
  `projects/AppHost/Pulsas.AppHost.csproj` in Development with
  `DisposableData=true`. Verify that database resource `pulsas` targets the
  run's disposable `pulsas_dev` before dropping or recreating it, running
  DatabaseSetup's normal EF migrations, or importing local fixtures.
- Create, use, and remove separate disposable loopback PostGIS/PGMQ databases,
  queues, MQTT brokers, and test-owned listeners. Run Worker integration suites
  only against these disposable services, following
  `tests/Pulsas.Worker.Tests/README.md`.
- Discover endpoints, check readiness, and inspect non-secret diagnostics for
  these runs and services. Run Playwright in Chromium and Firefox, generate
  synthetic database traffic, and publish and consume test MQTT messages
  against these targets only.

Verify target ownership before destructive actions. Never take over occupied
ports, reset a database server, or delete retained databases or persistent
volumes. Stop and ask if the target or its isolation is uncertain.

## C# decisions

Use the `csharp-development` skill when available. The decisions below always apply.

- Use short type names unless qualification resolves an ambiguity. Default to
  one type per matching file; keep tightly owned supporting types together.
- Business operations, including reads, belong to their owning project. Use
  `Manager` and an interface with named nested operation records; utilities and
  hosted services need not have artificial interfaces. In a split, `Core`
  implements and `Contracts` defines the interface. `Persistence` owns mappings,
  storage helpers, and exact provider-error classification, not business logic.
- Use EF Core directly when appropriate; no repository wrapper is required.
  New or changed application persistence must use EF Core. Get explicit user
  approval before raw SQL (including EF APIs) or another database access path.
- Cancellable APIs take a required final `CancellationToken cancellationToken`.
  Propagate cancellation. Pure helpers and fixed framework signatures are exempt.
- Seal classes or records only when explicitly requested. Use immutable data
  contracts and collections where practical; EF entities can remain mutable.
- Use Funcky `Option` for absence and `Either` for expected failures. A command without
  a necessary payload returns `Either<OperationSpecificError, Unit>` (inside
  `Task` when async). Rejection/conflict is Left; successful no-op is Right.
  Prefer native `union` for closed outcomes and `using static` for contract names.
- Compose `Option`/`Either` to the precise boundary requiring conversion.
  Use `Match` for terminal branching; discard detail via `RightOrNone` only for an
  intentional presence-only contract. Keep side effects and lifetimes explicit.
- Managers attempt once and report known failures; delivery owns retry,
  dismissal, and logging. Let unexpected exceptions and cancellation propagate.
- Group cohesive identity-less fields in records, keeping foreign keys beside
  navigations. A grouping-only change uses `ComplexProperty` without changing
  tables, columns, types, nullability, defaults, indexes, or constraints.

Apply conventions to the work at hand; do not refactor unrelated code.
