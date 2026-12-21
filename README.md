# Pulsas V1

Pulsas collects MeshCore observer reports and lets you investigate receptions, packets,
nodes, and public channels. The local stack is for development with synthetic data.

## Run locally

Activate mise, install Podman, and trust the ASP.NET Core development certificate.
From the repository root:

```sh
mise install
npm --prefix projects/Web ci --ignore-scripts
aspire run
```

Use the private Aspire dashboard link printed in the terminal. Open Web at
<http://127.0.0.1:5173>, the GraphQL IDE at <http://localhost:5100/graphql/ui/>,
or Drizzle Studio at <http://localhost:4983>. Drizzle can write to the database.
Ctrl+C stops services without resetting the retained volumes. Keep the
`pulsas-v1-apphost` user-secrets store with the `pulsas-v1-postgres-data` volume;
changing the stored password does not update an initialized database. Do not
delete volumes to fix authentication. Aspire also generates the Gateway cursor
signing key on first run and saves it in the same AppHost user-secrets store.
No manual key setup is needed for `aspire run`.

Run `npm run dev` from `projects/Web` for Web alone, or `npm run storybook` for
fixture-driven components without Gateway. The Web app normally reads real
receptions, not fixtures. If the external basemap cannot load, use the schematic
background. To run `npm run test:browser`, point `PULSAS_WEB_TEST_PORT` at your
test-owned Vite instance where needed; `CHROMIUM_EXECUTABLE` overrides
`/usr/bin/chromium`.

### Gateway without Aspire

In Development only, bind Gateway to loopback, set `Gateway__EnableReceptionReads=true`,
and supply the migrated `ConnectionStrings__pulsas` through normal configuration.
Do not expose the development read endpoints through a public reverse proxy. Set
`Gateway__WebSocketFrontendOrigin` to the exact Web origin and `PULSAS_GATEWAY_URL`
on Vite to the Gateway HTTP loopback origin. Without the explicit URL, Web does
not start the node registry. Optional fixed Map-center coordinates come from
`Gateway__InitialMapCenter__Latitude` and `Gateway__InitialMapCenter__Longitude`,
not the Worker's `default_view`.

When reception reads are enabled, set `Gateway__CursorSigningKey` to a dedicated
secret containing 32 random bytes encoded as standard Base64. Generate it once
(for example, with `openssl rand -base64 32`), store it in your secret manager,
and supply the same value to every Gateway replica across restarts. Do not put
it in source control or Web configuration. Replacing the key invalidates existing
signed cursors, as does the first upgrade from process-local keys. Restart
pagination from the first page after that change.

The checked [GraphQL schema](projects/Web/graphql/gateway.graphql) is the API
reference. Server arrival, a publisher's timestamp, and radio hearing time are
different clocks. A reception, exact wire packet, and shared encoded payload are
different units; none measures physical transmissions. Do not add distinct packet
or payload counts across buckets, regions, or observers. Empty stored history
does not establish silence or downtime. Prefer on-demand history/statistics:
the GraphQL field budget does not bound rows scanned.

Gateway replicas need one direct or session-pooled PostgreSQL connection for
`LISTEN`, separate from the read pool. Enable live clients after both Worker and
Gateway support notifications. HTTP health, socket acknowledgment, and pagination
completion do not prove a gap-free stream. A failed stream can leave cached data
stale; reload Web to reinitialize it. Live delivery has no automatic replay.

### Synthetic observer traffic

In Aspire, select **Start traffic** on `traffic-generator` to run `Lithuania`
by default. The generator stays idle until you start it. Use **Stop traffic**
to end a run early. In local development, Aspire adds missing `VNO`, `KUN`,
`PLQ` and `SQQ` receiving regions after migration, leaving existing rows intact.
It subscribes the Worker to all four feeds by default and waits for it to be
ready before launching the generator. No Drizzle setup is needed for `Lithuania`.
Set `TrafficGenerator__Scenario=Kaunas` for
the lightweight single-region fixture. Local Mosquitto is anonymous
and unencrypted; use only synthetic data. The fixture signing seeds are public.
The simulator publishes observer reports, not a physical radio network. MQTT
acknowledgment is not proof that earlier path evidence has committed.
See [TrafficGenerator scenarios](projects/TrafficGenerator/README.md) for seeded
playback, simulated observer status and isolated end-to-end checks.

## Rolling Worker upgrades

See [Worker configuration](configuration/README.md) for loading a channel/scope
snapshot. Workers sharing a database must use the same authoritative config.
Roll out channel/key changes separately from overlapping Worker versions. A new
configuration does not replay archives or reassign existing successful links.
Protect queue archives and quarantine at the database boundary; quarantine is
diagnostic history, not a replay queue.

For deployment, use the provider's [PostGIS/PGMQ image requirements](projects/AppHost/containers/postgres/README.md),
not the local Containerfile. For normal single-replica Worker operation, roll with
`maxSurge: 1` and `maxUnavailable: 0`. In Production explicitly set
`ReportDelivery__Enabled=true`, configure broker/region/database and bind an HTTP
listener for pod probes. Use `/ready` for readiness (subscription, queue access,
migrations) and `/alive` for liveness. Keep probes off public ingress and allow
time for SIGTERM cleanup.

Apply additive migrations once before starting updated pods through DatabaseSetup.
Keep queue/envelope/group key and data contracts compatible with all running and
rollback versions. Overlap from `debcc3d` is **not qualified under write contention**:
the old Worker can quarantine valid work after a race at its attempt limit. If a
build with deferred-delivery persistence was deployed, drain its dispositions with
that build first. `StorePacketContentResults` is not rolling-compatible with
versions that read its removed columns. Stop incompatible writers, pair Worker and
Gateway at cutover, keep queued work and captures, and fix forward rather than
restoring wire decoding. See [persistence](projects/Persistence/README.md) for
other migration and region-edit precautions.

## Check changes

After approving and completing dependency setup, run these checks locally:

```sh
dotnet tool restore
dotnet restore Pulsas.slnx
dotnet restore tools/GatewaySchemaExport
mise run check-dotnet
mise run check-web
projects/Web/node_modules/.bin/playwright install chromium
mise run check-stories
mise run check-slop
```

The visual suite needs Liberation 2 fonts on Linux. For intentional image changes,
review the diagnostics and baselines before updating only the affected snapshots;
rerun the read-only comparison. Provider-backed [Worker](tests/Pulsas.Worker.Tests/README.md)
and [broker](tests/Pulsas.TrafficGenerator.Tests/README.md) tests are separately opt-in.

Refresh Web GraphQL artifacts from the actual Gateway schema without connecting
to a database:

```sh
dotnet run --project tools/GatewaySchemaExport --no-restore -- --write projects/Web/graphql/gateway.graphql
npm --prefix projects/Web run codegen
```
