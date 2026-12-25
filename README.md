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

Set `Paths__MinimumHopPrefixBytes` on AppHost or identically on every Worker and
Gateway (1, 2 or 3; default 2). Shorter flood paths remain in traffic counts,
but provide no hop matches or neighbour evidence. This does not change advert
validation or rewrite prior assessments. Upgrade readers before writers so
they understand the `POLICY_EXCLUDED` outcome.

Gateway replicas need one direct or session-pooled PostgreSQL connection for
`LISTEN`, separate from the read pool. Enable live clients after both Worker and
Gateway support notifications. HTTP health, socket acknowledgment, and pagination
completion do not prove a gap-free stream. A failed stream can leave cached data
stale; reload Web to reinitialize it. Live delivery has no automatic replay.

### Nodes and observer presence

**Nodes → All** lists only registry nodes with accepted, verified advert metadata.
**Observers** lists every reporter, including those known only through MQTT. A first
report creates a missing registry identity by full public key, without assigning a
role or location. An accepted advert enriches that same node. Each view filters
independently by its displayed region. While Observers is open, `meshObserverChanged` updates
presence and a full refresh every 60 seconds updates packet statistics and
corrects missed events. Packets/hour and Total packets count stored receptions
by server arrival, not distinct payloads. Region is the latest status topic's region,
falling back to the last reception and then the registry.

The Worker accepts `meshcore/{region}/{publicKey}/status` with `online` or `offline`
in `status`, a matching `origin_id`, an ISO timestamp with offset in `timestamp`,
and an optional reporting name in `origin`. These are publisher claims, not verified
adverts. Timestamps over five seconds ahead of arrival are rejected. Only strictly
newer reports advance presence. Online becomes Stale after one minute; a disconnect
stays Offline until a newer online report. Connection duration (`uptimeSeconds`)
starts over after either break. **Uptime** shows `deviceUptimeSeconds`, the last
reported whole seconds since boot (`stats.uptime_secs`, falling back to top-level
`uptime_secs`). It does not tick between reports or reset on disconnect. Missing
or invalid samples preserve the previous value, or display `—` if none exists.
Packets alone leave status Unknown. No status history is backfilled.

### Network Health: forwarding declines

The Worker compares the last two completed UTC hours with the same hours on
the previous seven days. It needs at least three comparable days and a mean
of at least five distinct forwarded non-advert payloads per hour. Both hours
must fall to 25% or less of their respective means while regional traffic
remains at least 50% of normal. Each usual listener must still report status
and have heard non-advert flood traffic in both hours. The Worker reads each
batch in a consistent database snapshot, using a second connection while it
holds the coordination locks. A late reception appears on the next check.

A warning requires a recent verified repeater advert. Missing listeners,
quiet regions and incomplete hours cannot establish a forwarding fault.
Recovery requires two hours at or above 50% of usual forwarding. The finding
links to the repeater traffic view on the node’s details page.

### Distant neighbour observations

Network Health compares each directed pair in the last
24 hours with the preceding 168 hours. It calls a link new only if it was
absent in at least 126 covered hours of that history. With less coverage,
the observation says there is too little history to judge. A change in the
evidence type alone does not make an existing link new. Reception counts and
active hours describe the latest 24-hour window with evidence for the link.

The Worker needs usable locations at both ends to calculate distance.
The threshold starts at 100 km. If the source had at least eight distinct
neighbours with usable locations in the prior week, the Worker uses the
median distance to those neighbours when it exceeds 100 km.
The threshold only selects observations for this view. It does not
invalidate a route. A single distant link does not establish ducting.

Network Health groups at least three unusual links with known prior history
when they appear within three hours and both ends lie within 50 km of the
corresponding ends of one reference link. Reverse directions and repeated
receptions do not add another physical link. The event lists its links and
flags changes in observer coverage or reported positions. These can make
existing paths appear new. The event does not change any path assessment.

A routing loop warning requires three distinct flood payloads returning to
the same repeater in the last 24 completed hours. Unknown, ambiguous and
excluded hops break the path. Each reception counts once per repeater, even
if the path returns several times. The share compares affected receptions
with eligible flood receptions through that repeater. Examples use retained
selections, not a new match against today's catalogue. A loop does not
identify a firmware fault.

Path resolution compares the last two completed UTC hours with matching
hours on at least three of the previous seven days, by region and prefix
width. Each hour needs 30 eligible hops. Both resolution rates must fall
at least 20 percentage points below normal. Pending, rejected, unsupported
and policy-excluded hops do not enter the denominator. A newly ambiguous
prefix can suggest a collision, not a radio fault.

Observed route changes compare the last completed day with the preceding
week. The Worker uses the existing hourly link refresh, not a graph request
from the page. A baseline direction needs 12 active hours on at least three
days. The comparison needs at least 18 covered hours in the day and 126 in
the week, plus relevant listener coverage. First-hop choices count distinct
ways to start a directed route, not independent end-to-end paths. Only
repeaters can extend a route. A missing route is not proof of a physical
split. The node inspector's simulated removal estimates remain separate.

### Synthetic observer traffic

In Aspire, select **Start traffic** on `traffic-generator` to run `Lithuania`
by default. The generator stays idle until you start it. In **Nodes → Observers**,
the 25 reporting stations go Online, refresh every 15 seconds, and go Offline
when the run ends or you select **Stop traffic**. Other observers keep their
own status. In local development, Aspire imports the [Lithuanian boundaries](geography/README.md)
for `VNO`, `KUN`, `PLQ` and `SQQ` after migration. It updates names and shapes by
code, keeping existing IDs and reception history. Include any extra stored codes
in the catalogue before starting against an existing database.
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

**ObserverPresence cutover:** Stop old ingestion consumers before running DatabaseSetup.
It applies `ObserverPresence`, `ObserverClientVersion` and `ObserverNodesAndDeviceUptime`,
then adds missing observer identities in restartable batches. Start the updated
Gateway and Worker only after setup completes. PostgreSQL cannot directly remove the
new `mqtt_broker` enum label on downgrade. Old Workers quarantine `/status` reports as `InvalidTopic`,
so the normal overlapping rollout below is unsafe for this upgrade.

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
