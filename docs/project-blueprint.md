# Full-stack project blueprint

Use this guide to start a repository with an ASP.NET Core API, a browser app, and a relational database. In an existing repository, inspect its projects, build settings, and CI before adopting this layout. Keep conventions that already meet the requirements.

## Start with one feature

1. Pick a feature that exercises the database, API, and browser. For example, show a list of records stored in a fresh local database. Define what the browser should show when records exist and when the list is empty.
2. Build the projects needed for that feature. Document how to install dependencies, apply migrations, load synthetic data, start the app, and run checks. Use disposable data for tests and keep test setup separate from normal startup.
3. Use the documented setup to exercise the feature through the real browser, API, and database. Add a smoke test for that path. If it cannot run, report the missing prerequisite and which parts remain unverified. A mocked API or a Storybook story does not verify the full path.

## Lay out the repository

Use these names as defaults. Replace `<Product>` with the new project's name.

```text
<Product>.slnx
global.json
Directory.Build.props
Directory.Packages.props
mise.toml
.config/dotnet-tools.json
.github/workflows/check.yml
README.md
projects/
  AppHost/             # Aspire local startup and resource wiring
  Gateway.ApiService/  # HTTP API and dependency injection
  Persistence/        # EF Core mappings, migrations, and provider helpers
  DatabaseSetup/       # One-shot migration executable
  Web/                 # Frontend package, source, and browser tests
libraries/             # Shared code, added when a project needs it
tests/                 # .NET tests and shared synthetic fixtures
```

Keep each `.csproj` at its project root and C# source in `src/`. Organize Web source by route or feature. Put UI shared by multiple features in `src/components/`. Put frontend tests in `Web/tests/` and stories in `Web/stories/` when the project uses Storybook.

Keep the .NET solution and frontend package independently buildable. Add `tools/` for repository commands that need their own executable.

## Example shared libraries

An inventory app could use these libraries. Keep code with its first caller. When a second project needs the same code, extract it into a class library and add that library to the solution.

| Library | Example source file | When to add it |
| --- | --- | --- |
| `libraries/Inventory.ServiceDefaults/` | `src/Extensions.cs` | The API and a worker both need the same health checks and OpenTelemetry registration. Each host calls `AddServiceDefaults()` and controls where its health endpoints are exposed. |
| `libraries/Inventory.Core/` | `src/InventoryItemId.cs` | Feature contracts and persistence both need the same validated identifier. Keep use cases and EF Core mappings in their owning projects. |
| `libraries/Inventory.Configuration/` | `src/ImportOptions.cs` | The API and worker both need to bind and validate the same import settings. Each host chooses its configuration sources and supplies credentials separately. |
| `libraries/Inventory.ImportFormat/` | `src/InventoryCsvParser.cs` | An import worker and a command-line validator both read the same file format. Keep the parser independent of HTTP, queues, and the database. Test it with synthetic files. |

For example, both hosts add a `ProjectReference` to `libraries/Inventory.ServiceDefaults/Inventory.ServiceDefaults.csproj`. The library does not reference either host.

## Example technology stack

Use the starter stack for the first inventory list. Add the optional packages when the feature needs them.

| Area | Starter stack | Add when needed |
| --- | --- | --- |
| API | .NET and ASP.NET Core Minimal APIs for HTTP and JSON | `HotChocolate.AspNetCore` if you choose GraphQL. Pair it with `graphql-request` and GraphQL Code Generator in Web. |
| Data | PostgreSQL, EF Core, and `Npgsql.EntityFrameworkCore.PostgreSQL`. Use `dotnet-ef` to create migrations. | NodaTime for explicit time types. Use PostGIS and NetTopologySuite for spatial queries. |
| Browser app | Node.js, npm, React, TypeScript, and Vite | TanStack Router for multiple routes and TanStack Query for server data. Use Zustand for shared client state, `@ui-sdk/react` and `@ui-sdk/core` for unstyled controls, and MapLibre GL for maps. |
| Local development | Aspire to start the API, Web app, and PostgreSQL. Use Podman as the container engine. | Add a synthetic traffic generator to exercise ingestion without real inputs. |
| Background and live work | Leave out of the first list feature. | Use MQTTnet and Mosquitto for MQTT ingestion, Npgmq and PGMQ for a durable PostgreSQL queue, and `graphql-ws` for GraphQL subscriptions. Choose each for its own requirement. |
| Tests | xUnit for .NET tests, Node's test runner for frontend logic, and Playwright for the browser smoke test | Storybook and Vitest for component tests. Use Playwright for screenshots when visual regressions matter. |
| Build and checks | mise for tool versions and tasks, GitHub Actions for CI, CSharpier for C#, and Oxlint and Oxfmt for Web | |
| Service monitoring | ASP.NET Core health checks and structured logs | OpenTelemetry with OTLP export when you have a telemetry destination. |

Choose supported versions for the target environment. Align the .NET SDK in `global.json` with `mise.toml`. Put NuGet versions in `Directory.Packages.props` and pin local .NET tools in `.config/dotnet-tools.json`. Enable nullable checks in `Directory.Build.props` and strict TypeScript in `tsconfig.json`. Commit `package-lock.json` and use `npm ci` in CI. If the target repository already uses another package manager, keep its lockfile and locked install command instead.

## Set project boundaries

- **API.** Parse and validate requests, call business operations, and map results to the transport. Keep business decisions out of handlers and resolvers.
- **Business operations.** Keep related reads and writes with their owning feature. When multiple callers need the same operations or a build rule needs to enforce separation, split the feature into `Contracts` and `Core`. `Contracts` defines interfaces and data types. `Core` implements operations and can use `Persistence` directly. An API adapter such as `GraphQL` references `Contracts`; the host wires up the implementations. Use `Directory.Build.targets` to enforce dependency rules when you add this split.
- **Persistence.** Own the EF Core model, migrations, and translation of known provider errors. Run `DatabaseSetup` once before starting services that depend on the new schema. Keep credentials paired with retained local volumes. Use migrations rather than deleting a volume to update its schema.
- **Background work.** Add a `Worker` when work needs a separate lifecycle or retry policy. Keep queue claims, retries, and final disposition in delivery code. Use MQTT, a durable queue, or live subscriptions only when a requirement calls for them. If you add subscriptions, document what happens when clients disconnect and whether missed events replay.

## Verify the API contract and run checks

If the project uses GraphQL, put a schema exporter under `tools/`. Generate the schema from the API registration without starting the server or connecting to a database. Check in the schema and typed frontend documents generated from it. Give CI a read-only check for both artifacts. If the project uses OpenAPI instead, verify its published contract and any generated client. Update generated files through their generators.

Run the same check commands locally and in CI. Include formatting, linting, .NET build and tests, frontend type checking and build, and contract checks. If you add visual tests, pin the browser and fonts. Keep baseline updates separate from normal CI checks. Document which tests run without services and how to run tests that require a disposable database or broker.

## Plan production separately

Treat Aspire startup, the Vite proxy, and synthetic data as local development tools. Before deploying, define authentication, ingress, secrets, database provisioning and backups, and migration and rollback procedures. Verify any required database extensions against the target provider. Keep diagnostic endpoints off public ingress.
