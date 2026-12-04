# PULSAS V1

Incremental migration of Pulsas. Includes a MeshCore codec library, local
infrastructure, Worker/Gateway foundations, and an observer traffic generator.
Local Aspire runs build a [PostGIS + PGMQ image](projects/AppHost/containers/postgres/README.md);
deployment will use the provider's image. PGMQ transaction/ordering tests are
opt-in. The Worker durably queues MQTT reports, persists packet/content/reception
evidence, and processes verified ADVERT metadata and configured GroupText chat through grouped content work. Aspire applies the persistence schema
through the `database-setup` resource; PostGIS maintains cached node-region
assignments. Grouped content work records point-in-time path assessments per
reception. Gateway can expose those snapshots for local development.

The [packet-processing project structure](projects/PacketProcessing/README.md)
separates Contracts, Core, GraphQL, and Persistence.

Worker supports the previous project's startup secret-file loader and validates
configured chat channels and routing scopes. See [configuration](configuration/README.md)
and [persistence](projects/Persistence/README.md) for current integration limits.

## Run

Requires mise activated in your shell, Podman, and a trusted ASP.NET Core
development certificate. From the repository root, install the pinned toolchain
and Web dependencies once, then start the stack:

```sh
mise install
(cd projects/Web && npm ci --ignore-scripts)
aspire run
```

`mise.toml` pins Aspire **13.6.5**, .NET **11.0.100** (matching `global.json`),
and Node **24.22.1**. Run `aspire run` from the repository root so mise selects
these project versions.

| Tool | Address |
| --- | --- |
| Aspire dashboard | https://localhost:17241 — use the private login link in the terminal |
| Drizzle Studio | http://localhost:4983 |
| Web | http://127.0.0.1:5173 |
| GraphQL IDE | http://localhost:5100/graphql/ui/ |
| MQTT WebSocket | ws://localhost:9001/mqtt |
| Traffic status | http://localhost:5300/traffic/status |

Aspire enables local GraphQL reads and connects Web to Gateway. Standalone
Gateway still requires an opt-in. The Traffic Generator waits for you to select
**Start traffic** in the dashboard before publishing.
Worker's `/health` also checks its MQTT subscription; `/alive` remains process-only. These
checks do not establish domain ingestion readiness. Services are local development
tools, not public deployments.

Ctrl+C stops the stack. PostgreSQL and Drizzle data stay in
`pulsas-v1-postgres-data` and `pulsas-v1-drizzle-data`. Keep the AppHost's
`pulsas-v1-apphost` user-secrets store with the PostgreSQL volume: changing its
password does not update an initialized database. Do not delete volumes to fix
authentication. Drizzle has database write access.

### Local Web foundation

To run the Web showcase without the local stack, start Vite directly from
`projects/Web` after installing its locked dependencies:

```sh
cd projects/Web
npm run dev
```

This starts only Web, without the Aspire dashboard, PostgreSQL, migrations, or MQTT.
Use the development URL printed by Vite; its default is `http://127.0.0.1:5173`.
The [Packets](http://127.0.0.1:5173/packets) reception list and overview use the
local Gateway, not fixtures. Start the development stack for history and live
receptions, or use the Packets story in Storybook for synthetic receptions. Open
Arrival time to pick days on the calendar. Missing times default to
00:00 for From and 23:59:59 for To; you can edit either timestamp. Times use
Europe/Vilnius, and the To time is exclusive. Choose Apply range, or drag
across the histogram and choose Zoom. Both apply the same table filter and keep
the full fixture histogram visible. Packet type, Observer, and Region filtering
are supported; packet-code search, Scope, and the Unavailable type are disabled.
History filters by stored packet type, so a reception can match even when its
decoded payload is pending. Local live filtering cannot match a concrete type
when the live projection does not supply one. Filter search narrows
the options without changing selections; Only replaces the selection in that
section. The filter sidebar scrolls independently. Hide filters makes more room
without clearing selections.
Open a row to view its reception details. Use the Up and Down buttons to browse
loaded receptions, or choose View overview to inspect the exact packet, path
evidence, and related hearings. Scroll the list for older receptions.
The full-range table shows live reception boundaries when the subscription
actually delivers data.
Open [Map](http://127.0.0.1:5173/map) for the live node registry and node finder.
Map and Packets share the URL filters (`observerIds`, `regionCodes`, and `packetTypes`),
the optional UTC arrival interval (`from`, inclusive, and `to`, exclusive), and
the selected `reception` or `node` UUID. The filter values are JSON arrays.
Switching between these views preserves the investigation and cached history.
Reloading an unbounded URL starts history with a fresh arrival cutoff; loaded
pages aren't saved across reloads. A bounded interval pauses live reception
delivery without changing the global live preference or node synchronization.

Only nodes with valid coordinates appear on the map or in its lists. The Map
packet dock still shows sample data; a linked reception opens real details in
the existing side panel. The app loads the basemap
from [OpenFreeMap](https://openfreemap.org/)
when the map opens; if the provider is unavailable, the overlays still work on
a schematic background.
The local Web resource is not published.

With the Web resource running, use `mise exec -- npm run test:browser` from
`projects/Web` to check startup, keyboard and touch interaction, and UI SDK agent
actions. The tests use local Chromium (`/usr/bin/chromium` by default, or
`CHROMIUM_EXECUTABLE`), without downloading a browser. Set
`PULSAS_WEB_TEST_PORT` to test an isolated Vite development instance on another
loopback port.

### Storybook and UI regression checks

From `projects/Web`, with locked dependencies installed:

```sh
mise exec -- npm run storybook
```

Open [Storybook](http://127.0.0.1:6006) to browse the shipped components with
example data. Use the sidebar to open a loading, failure, or map scenario, and
the Controls panel to change the role and modifiers in **Nodes → Node Identity →
Explorer** or the timing and reduced-motion settings in **Map → Packet flow**.
Start or clear packet playback on the map itself. The theme toolbar switches
between light and dark. Storybook does not need Aspire or Gateway and is not part
of the production app bundle.
Open **Shared → Panel** to compare **Desktop Sidebars**, **Floating Panel**, and
**Mobile Drawer**. Drag either desktop divider or focus it and use the arrow keys.
The mobile story opens the fullscreen drawer at a phone viewport; close it and
use **Open saved notes** to try reopening it.
Open **Packets → Packets Page → Workspace** or **Channels → Channels Page →
Directory** for the full route contents without the app navigation. Packets uses
its shipped sample receptions; Channels uses local fixtures for its read-only
directory, message history, and packet evidence. Map regression scenarios use
local inputs rather than live tiles.

```sh
mise exec -- ./node_modules/.bin/playwright install chromium
mise exec -- npm run build:storybook
mise exec -- npm run test:storybook
mise exec -- npm run test:storybook:visual
```

The build writes `storybook-static/`. Vitest runs story interactions and axe
checks in Chromium. The Playwright suite also tests real browser input and
compares stable states against `stories/baselines/`. Use the Chromium revision
from the lockfile. The visual runner uses Liberation 2 fonts through
`.storybook/fonts.conf`; compare and update baselines in a consistent Linux
environment.

To update an intentional visual change, rebuild Storybook, then run:

```sh
mise exec -- npm run test:storybook:visual -- --update-snapshots=changed
```

Review the affected images before committing them and rerun the normal comparison
without the update flag.

## Reception detail in GraphQL

`aspire run` enables read-only reception lookup on the trusted local development
stack. AppHost supplies the database connection and waits for migrations. For
standalone development Gateway, set `Gateway__EnableReceptionReads=true` and
supply a migrated `ConnectionStrings__pulsas` through the normal configuration path. The opt-in
serves GraphQL HTTP queries only on loopback via JSON POST and rejects foreign
host and browser origin headers. Use a loopback listener for standalone
development; do not expose it via a reverse proxy. Outside Development, Gateway
does not expose GraphQL or require a database connection.

Enabling reads also enables the native `graphql-transport-ws` endpoint at
`/graphql/ws` for direct, trusted loopback clients. HTTP `/graphql` remains
query-only. In Aspire, open Web at `http://127.0.0.1:5173` to initialize the node
registry. Aspire waits for Gateway's HTTP health check before starting Web.
For standalone local development, set `Gateway__WebSocketFrontendOrigin`
on Gateway to the exact Web origin (for example `http://127.0.0.1:5173`) and set
`PULSAS_GATEWAY_URL` on Vite to the Gateway HTTP loopback origin. Without the
explicit Gateway URL, Web does not start the registry. The allowlisted origin
applies only to `/graphql/ws` upgrades; it does not change HTTP GraphQL access.

For a fixed initial Map position, set both `Gateway__InitialMapCenter__Latitude`
and `Gateway__InitialMapCenter__Longitude` in Gateway's normal .NET configuration
and restart Gateway. They are decimal degrees in `[-90, 90]` and `[-180, 180]`,
respectively. The guarded GraphQL query `initialMapCenter { latitude longitude }`
returns the configured pair, or `null` when omitted. A configured center disables
automatic initial fitting but does not change **Fit all nodes**. This setting is
independent of the Worker's `default_view` region selector.

The subscriptions are `meshPacketReceptionProcessed(filter:)`,
`meshChannelMessageAdded(channelId:)`, and `meshNodeChanged`. Query the registry
with `meshNodes(first:, after:)` (up to 100 nodes per page, no total cap), or
look up a node with `meshNodeById(id:)`. A node without coordinates has a null
`location`. Inactive and private channels are not streamed.

Each Gateway admits up to 16 live sockets and three active subscriptions per
socket. A fourth concurrent operation closes the socket. Each subscription
buffers up to 32 notification IDs; a send that stalls for three seconds closes
the connection.

The Gateway needs one direct or session-pooled PostgreSQL connection per replica
for `LISTEN`, separate from its bounded read pool. The Worker sends IDs in its
existing delivery transaction; no new migration, queues, or deployment services
are needed. Old Workers can continue processing during a rollout, but they will
not publish notifications. Enable clients after both Workers and Gateways finish
rolling. A terminated stream, including one ended by listener loss or an
overfull subscriber buffer, leaves the Web registry available but stale.
`reconnectNodeRegistry()` opens a fresh socket and reloads the registry from the
first cursor; no automatic reconnect or replay runs. Page reload is the current
user-facing recovery. Gateway HTTP health does not prove the
PostgreSQL listener is ready. Pagination completion and socket acknowledgment
do not guarantee a gap-free handoff to the stream.

Use `/graphql/ui` or POST the following operation to `/graphql` with a reception
UUID (not a packet UUID) as the `id` variable:

```graphql
query ReceptionDetail($id: ID!) {
  meshPacketReceptionById(id: $id) {
    ... on MeshPacketReception {
      id
      packetId
      arrivedAt
      heardAt
      pathAssessment {
        assessedAt
        policyVersion
        pathKind
        status
        hops {
          position
          prefix
          outcome
          selectedCandidate { nodeId publicKey confidence reasons supportCount }
          candidates(first: 8) { items { publicKey confidence } totalCount hasMore }
        }
      }
    }
    ... on MeshPacketReceptionNotFoundError { message }
  }
}
```

The reception, wire-packet, shared-payload, and observer activity lookups require
an ID and return a union of the requested data and a typed not-found result.
A valid but unknown UUID returns the not-found result in `data`. Malformed UUIDs
return `INVALID_INPUT` in GraphQL `errors`, not a not-found result. An existing
reception without a recorded assessment (including older and pending receptions)
returns `pathAssessment: null`. Unresolved and unsupported paths are recorded
results, not missing assessments. Results are never recomputed on read.
Candidate pages use `offset` in stored order, with `first` from 1 to 20; the
selected candidate is returned independently of paging. The 4 MiB snapshot read
limit produces an explicit `PATH_ASSESSMENT_TOO_LARGE` error, not a missing result.

The legacy reception browser operations also work: `meshPacketReceptions`
supports observer, region, packet type and arrival-time filters;
`meshPacketReceptionHistogram` supports the same filters and a refresh cursor;
`observers` and `regions` populate the filter selectors. Reception list and detail
include packet/payload, observer, broker and region summaries. Broker labels omit
URL paths and query strings. GroupText links include only the ID of a message in
an active public channel.

GraphQL exposes decoded `CONTROL` discovery through `ControlPayload.discovery`,
a nullable union of `ControlDiscoveryRequest` and `ControlDiscoveryResponse`.
Discovery responses are unsigned, and responder-reported request SNR is separate
from the observer's SNR for the response. The Worker decodes payloads and GraphQL
only reads stored results. A captured frame remains browseable with a null decoded
payload while interpretation is pending. Apply the tracking schema migration and
cut over Worker and Gateway together; there is no read-time decode or backfill.

GraphQL region codes are plain strings. If a client declares region-code
variables with the old `IATA` scalar, change them to `String`, preserving any
list and non-null modifiers (for example, `[IATA!]` becomes `[String!]`). Region
codes must be nonempty; case and whitespace are preserved.

Reception browser cursors are scoped to their collection and filters and expire on Gateway
restart. Restart pagination without a cursor after a restart. If a region code
is too long to fit in a cursor, changing or deleting that region also invalidates
its cursor. The histogram
defaults to a rolling 24-hour window and has a 30-day lookback; that limit does
not change what the reception list or detail can read. As in the legacy read
API, a GraphQL operation can select at most four distinct root response fields,
including fields selected through aliases or fragments.

Packets opts into `window: ROLLING_DAY`, `ROLLING_WEEK`, or `ROLLING_MONTH`
for an aligned rolling histogram. Its refresh cursor replaces the previous
open bucket and returns any newer buckets. `sampledAt` marks how far into the
open bucket counts were read. `window: HISTORICAL` instead uses the exact
arrival bounds in `filter` and does not issue a refresh cursor. Historical
reads coarsen to at most 120 buckets; a wider span can still require scanning
more receptions within the Gateway's existing timeouts.

Packet and node catalogue queries, standalone broker queries, chat browsing and
subscriptions are not part of this slice. Candidate support is summarized by
stored reasons and counts; raw packets and support source records are not exposed.

### Traffic summary

`meshTrafficSummary(from: Instant!, to: Instant!, filter: MeshTrafficFilterInput)`
requires explicit server-arrival bounds. The interval includes `from` and excludes
`to` and may be up to 30 days long. Clients resolve presets to explicit instants.
Filters apply to stored receptions before aggregation. A reception must match
each nonempty filter list and can match any value within a list. Omitted or empty
lists do not restrict the result. The region is the receiving region recorded on
the reception, not the observer's current region or the sender's location. Region
codes match exactly, including case and whitespace. A packet-type filter excludes
receptions without a linked packet; without that filter, they still count as
receptions and can contribute signal samples.

| Metric | What it counts in the selected window |
| --- | --- |
| `receptionCount` | One row per stored matching reception after ingestion deduplication. |
| `wirePacketCount` | One per unique set of complete frame bytes among linked packets. Different encoded paths are distinct frames. |
| `sharedPayloadCount` | One per distinct linked encoded payload, identified by packet type, payload version, and payload bytes, regardless of wire path. |
| `activeObserverCount` and `activeRegionCount` | Distinct observers and exact receiving region codes in matching receptions, not online observers or configured region inventory. |
| `packetTypeCounts` | Matching receptions partitioned by linked packet type; a final `null` type counts unlinked receptions when present. Types with no matching receptions are omitted. |

None of the three traffic counts measures physical transmissions. If one frame
is recorded by two observers in different hours, the window summary counts two
receptions, one wire packet, and one shared payload. Do not add distinct counts
across buckets, observers, or regions to get a window total. The denominator for
a packet-type share is `receptionCount` under the same filters, including the
unclassified group when present.

Each signal mean uses its own valid-sample count as the denominator: finite
stored SNR readings for SNR, non-null stored RSSI readings for RSSI. Missing
readings are not zeroes; no samples means a zero sample count and a `null` mean.
To combine means from disjoint buckets, weight by the corresponding signal's
sample count. SNR uses PostgreSQL numeric accumulation of the stored doubles'
round-trip decimal values so the intermediate sum can exceed the double range.
The tag list groups matching payloads and their receptions by current stored tag.
It is empty when no tags match; groups can overlap and should not be added to
the overall totals. History coverage is `UNKNOWN`, including for empty windows:
zero stored samples does not establish radio silence or confirm that history is
unavailable. Later ingestion can change a previously queried window.

### Traffic and signal trends

`meshTrafficTrend(from: Instant!, to: Instant!, filter: MeshTrafficFilterInput)`
accepts the same window and filters as the summary. It picks the smallest supported
UTC bucket width that fits the window in at most 120 buckets and returns it as
`intervalSeconds`. The first and last bucket are clipped to the exact requested
bounds. Each bucket reports receptions, distinct wire packets, distinct encoded
payloads, and independent SNR and RSSI sample counts and averages.

Empty buckets have zero stored counts and `null` averages. Coverage is always
`UNKNOWN`; an empty bucket does not establish that the mesh was quiet. Use the
summary for window-wide distinct totals rather than adding bucket counts. Each
trend is one consistent read; a separate summary may see newer data.

### Frame-size and signal distributions

`meshTrafficDistributions(from: Instant!, to: Instant!, filter: MeshTrafficFilterInput)`
uses the same exact bounds and filters. `frameSizeBytes` counts one sample per
distinct linked wire packet, measured from the stored frame bytes. `snr` and
`rssi` count valid samples per matching reception, including an unlinked reception
unless a packet-type filter excludes it. Missing values and non-finite SNR are
not samples. The three histograms use one database snapshot.

Each histogram includes its own sample count and all buckets, even empty ones.
Buckets include their lower edge and exclude their upper edge; a `null` edge
means unbounded on that side. Finite edges are 32–256 bytes in steps of 32,
−30–20 dB in steps of 5, and −130–−30 dBm in steps of 10. These are grouping
edges, not validity limits. Coverage remains `UNKNOWN`.

### Observer activity

`observerActivitySummary(observerId: ID!, from: Instant!, to: Instant!, filter: ObserverActivityFilterInput)`
uses the same exact server-arrival bounds, up to 30 days. Pass the observer UUID
from `observers`; optional `regionCodes` and `packetTypes` filter the receptions
before all calculations. The response includes total receptions, the packet-type
mix, SNR and RSSI means with independent valid sample counts, and the first and
last matching server arrivals. Its UTC buckets report reception counts, including
zero for empty buckets, and are clipped to the requested bounds. All fields come
from one database snapshot.

Select activity fields with `... on ObserverActivitySummary`. An unknown observer
returns `ObserverNotFoundError`. A known observer with no matching receptions
returns zero counts and `null` first/last arrivals and means.
`historyCoverage` is `UNKNOWN` in either a populated or empty summary; gaps in
recorded activity do not establish downtime.

### Observed flood overlap

`observerFloodOverlap(observerAId: ID!, observerBId: ID!, from: Instant!, to: Instant!, filter: ObserverActivityFilterInput)`
compares two distinct observer UUIDs in the exact `[from, to)` server-arrival
window, up to 30 days. Optional `regionCodes` match stored receiving regions
exactly (including case and whitespace); `packetTypes` narrows the eligible
packets. Only linked wire packets with `Flood` or `TransportFlood` routing count.

Select `onlyACount`, `onlyBCount`, `bothCount`, and `unionCount` with
`... on ObserverFloodOverlap`. A packet counts once per observer regardless of
repeated reports. Different encoded paths remain distinct even if their payload
matches. The first three counts partition the union. “Only” means only among
the two observers' qualifying stored reports; it does not indicate packet loss,
missed reception, or observer downtime.

Known observers with no qualifying packets return four zeroes. Successful
results always report `historyCoverage: UNKNOWN`, even when populated. An
unknown observer returns `OverlapObserversNotFoundError` with `missingObserverIds`
in argument order, not a partial comparison. Malformed or equal IDs and invalid
windows return GraphQL errors.

### Grouped packets

Use `meshPacketReceptions` for one row per reception, or `meshPacketPayloads`
for one row per encoded payload type, version, and byte sequence with at least
one linked reception. The payload feed is ordered by `firstArrivedAt` descending.
A later reception updates the counts and `lastArrivedAt` without moving the
payload to the top; an earlier-arriving backfill can change its position. Counts
are exact stored packets and receptions, not transmissions or distinct observers.
Arrival times are server arrival times; the radio's `heardAt` remains nullable.

```graphql
query GroupedPackets($after: Cursor) {
  meshPacketPayloads(first: 20, after: $after) {
    edges {
      node {
        id payloadType payloadVersion firstArrivedAt lastArrivedAt
        packetCount receptionCount
        decodedPayload { type ... on DecodedAdvertPayload { name publicKey } }
      }
    }
    pageInfo { hasNextPage endCursor }
  }
}
```

`meshPacketPayloadById` exposes the merged `receptions` timeline and the exact
wire `packets` in packet ID order. Different encoded paths are different packets;
repeats of the exact wire bytes share a packet. `firstPacket` is the packet from
the earliest retained reception, with ties broken by packet ID. It is the
default packet to display, not evidence of the original transmission. Backfill or
deletion can change the representative. A payload with no linked receptions is
omitted from the feed and its lookup returns `MeshPacketPayloadNotFoundError`.

```graphql
query FirstPacketHistory($id: ID!, $first: Int!, $after: Cursor) {
  meshPacketPayloadById(id: $id) {
    ... on MeshPacketPayload {
      firstPacket {
        id
        pathHops { prefix }
        receptions(first: $first, after: $after) {
          edges { node { id arrivedAt heardAt rssi snr observer { id } } }
          pageInfo { hasNextPage endCursor }
        }
      }
    }
    ... on MeshPacketPayloadNotFoundError { message }
  }
}
```

Both histories return `MeshPacketReception` nodes. Use the reception `id` to
open its stored assessment. Connections are live reads, not snapshots, and
each cursor is scoped to its connection and parent. If `firstPacket` changes,
restart its history without the old packet's cursor.

Use `meshPacketById` to reopen a selected packet with just its packet UUID:

```graphql
query PacketDetail($id: ID!, $after: Cursor) {
  meshPacketById(id: $id) {
    ... on MeshPacket {
      id
      pathHops { prefix }
      receptions(first: 20, after: $after) {
        edges { node { id arrivedAt snr rssi } }
        pageInfo { hasNextPage endCursor }
      }
    }
    ... on MeshPacketNotFoundError { message }
  }
}
```

A packet can have an empty reception history and still be visible if another
packet sharing its payload has a retained reception. Once the payload has none,
the lookup returns `MeshPacketNotFoundError`, just as for an unknown UUID.
Fetch detail and history on demand. `MeshPacket.sharedPayload` links back to the
shared payload; legacy `MeshPacket.payload` is unchanged. The shared decode
excludes packet verification results and chat message links.

Packet statistics are exact. On the reception feed, even one requested packet
statistic can require counting that packet's retained history. The Gateway's
field budget limits fan-out, not the number of stored rows scanned. Prefer
loading statistics on demand; high-volume reads have not been qualified.

## Generate observer traffic

The generator connects to MQTT but starts **idle**, publishing nothing. In the
Aspire dashboard, open the `traffic-generator` resource actions and choose
**Start traffic** or **Stop traffic**.
You can also use:

```sh
curl -X POST http://localhost:5300/traffic/start
curl http://localhost:5300/traffic/status
curl -X POST http://localhost:5300/traffic/stop
```

Each run creates fresh synthetic observer identities, publishes online status,
then introduces a five-repeater Kaunas topology with signed ADVERTs. It follows
with one stream of `#test` GroupText from five rotating clients, using the
MeshCore transport scope `#lt`. Each send has two separately paced hearings with
identical encoded payloads and different paths.
The simulated repeater keys are stable across runs and restarts and derive from
public fixture seeds, not from real or secret signing identities. Use them only
for isolated development traffic. Existing identities generated by older versions
remain in stored history.
It publishes offline status on clean completion/stop. No messages are retained.
This simulates observer reports, not physical radio propagation.

On a fresh database, add the receiving region to `regions` before starting
traffic. For the default setup, add a row in Drizzle Studio with a new UUID as
`Id`, `Code` set to `VNO`, and `CountryCode` set to `LT`. Keep an existing `VNO`
row if present. The Worker rejects packet reports whose topic names an unknown
region. A `Shape` is optional for ingestion; synthetic node locations only
receive geographic assignments when a stored shape covers them. Startup does
not import or replace regions.

Defaults: **3 observers, 12 rounds, one repeater ADVERT every 5 seconds, QoS 1**.
Each ADVERT produces five separately paced reports. After all five repeaters
advertise once, chat interleaves with jittered 1–2 second gaps between logical
sends. Broker backpressure can delay delivery. A run whose pacing
cannot fit the introduction and five chat turns fails before publishing.
Change these through `TrafficGenerator__ObserverCount`, `TrafficGenerator__Rounds`,
`TrafficGenerator__IntervalMilliseconds`, `TrafficGenerator__Qos`, and
`TrafficGenerator__Region`. The endpoint is `TrafficGenerator__Endpoint`; Aspire
supplies its local broker. Configuration is read at host startup.

The topology pins public reference names, coordinates and four reported links
(about 1.4–2.7 km) to Panerys; it never fetches the feed at runtime. Reference IDs
are not used as signing identities. The topology does not set the MQTT region:
to publish to `KUN` instead of `VNO`, configure `TrafficGenerator__Region=KUN`,
seed the `KUN` region, and match the Worker's subscription. Reports of an
advertiser share its signed payload but
carry separate branch paths. ROOT ED's ADVERT reports include Panerys and
Vilijampolė branches. Use multiple rounds on an isolated stack: MQTT acknowledgment does
not establish that earlier evidence has committed, so early receptions can
remain unresolved even when a later reception of that route resolves.

Start is idempotent while a run is active. Stop finishes offline-status cleanup
and leaves MQTT connected; host shutdown disconnects. Finished runs can be started
again. Status shows connection state,
run state, completed rounds, and completed publish counts—not Worker ingestion
or database commits. Transport failures end the run; there is no reconnect loop.
Connection failure is visible in status; Start retries a disconnected client.
The control endpoints exist only in Development.

## See Worker receive messages

After restarting Aspire with these changes, wait for `worker` to become healthy,
then start traffic. Open **worker → Logs** in the Aspire dashboard:

```text
Dummy MQTT consumer subscribed to meshcore/VNO/+/status and meshcore/VNO/+/packets
Dummy MQTT received meshcore/VNO/<observer>/packets: ... bytes, QoS AtLeastOnce, retained False
```

The MQTT callback acknowledges packet reports after durable
acceptance into PGMQ `ingestion`. An ingestion consumer validates observer/topic
consistency and stores deduplicated packets/content plus a distinct reception for
each accepted report. In the same transaction it enqueues `packet_content` work
and archives ingestion. Content work groups by type, payload version and full
payload hash; stored content results, derived writes and work completion commit together.
Status messages remain receipt-only; observer claims are not authenticated.
Invalid reports and exhausted retries go to `ingestion_quarantine` with their
original envelopes and reasons. Genuine processing failures count against the
retry limit. A failed content handoff, quarantine write, or archive rolls back
the claim and all writes. The next delivery recomputes the result without
spending an attempt on the outage.
Classified write conflicts are retried once under the same claim. If they recur,
the entire claim rolls back without spending an attempt.
Malformed packets remain reception evidence;
unknown content remains opaque. Verified ADVERTs upsert
nodes by public key with strictly newer signed timestamps; duplicates/equal timestamps
do not churn metadata. See the persistence README for omission/reset and clock rules.
Original reports remain in queue archives. No domain events are notified to GraphQL.
Observer identity is taken only from the MQTT topic; JSON `origin_id` is ignored.
Receptions deduplicate by observer, raw bytes, reported timestamp, RSSI and SNR;
duplicate deliveries log their existing reception ID and incoming transport context
without scheduling content processing again. Region IDs are operator-defined,
subject only to MQTT topic-segment limits at ingress. See the persistence README
for timestamp precision and historical-row limitations.
GroupText uses configured channel keys; exactly one successful channel decode is
required. Unknown, malformed and ambiguous matches stay opaque. Chat messages
deduplicate by channel, message timestamp and exact decoded text, excluding the
attempt counter and packet path; all packets/receptions remain separate evidence.
An exact encoding keeps its first successful association across key changes for the
same configured channel identity. All receptions of those encoded bytes share the
link, including those captured before a match. A new handoff can reconsider a prior
no-match under changed configuration; no archived content is replayed automatically.
Sender prefixes remain unverified text, not authenticated node identities.
Logs omit raw report bytes and chat text. Queue archives/quarantine contain report data
and require database-level access protection. On each history write, the Worker trims
that history to the newest 5,000 entries per source archive or 500 terminal failures
in quarantine by default. Quarantine is diagnostic history, not a replay queue.
It requests QoS 1, retries connection/subscription failures every five seconds,
and resubscribes after disconnects. Messages sent while disconnected can be lost;
QoS 1 can deliver duplicates. An enqueue failure logs a warning without report
data and leaves the MQTT packet unacknowledged. Worker `/ready` is unhealthy until subscribed.

Aspire supplies `DummyMqtt__Endpoint`. For standalone development it defaults to
`ws://localhost:9001/mqtt`; `DummyMqtt__Region` defaults to `VNO`. If you change the
generator region, set the Worker region to match. Delivery is disabled in Production
unless explicitly enabled as described below.
Standalone Worker also requires `ConnectionStrings:pulsas` for the migrated database;
Aspire injects it and waits for migrations before starting Worker.
`ReportDelivery` configures attempts, retry and poll delays, content concurrency,
`ArchiveRetentionCount`, and `QuarantineRetentionCount`. Queue names are fixed to
the migration-provisioned topology; application configuration does not override
them. Tests explicitly inject isolated queues. No per-node ADVERT queue is used.

Before consumers start, Worker atomically reconciles configured channels. Removed
channels become inactive and non-public; historical messages and links remain.
Workers sharing the database must use the same authoritative startup configuration.
Roll out channel/key configuration changes separately from overlapping Worker versions.
Channel keys remain in memory and are never persisted. Configuration changes do not
automatically replay archived content or reassign existing message links.
No channels are enabled by default: select a channel configuration through
`PULSAS_SECRETS_PATH` as described in [configuration](configuration/README.md).

The read-only [Channels workspace](projects/Web/src/routes/channels/README.md)
uses `MeshChannel` and `MeshChannelMessage` GraphQL reads for active public channels.
History follows server arrival, with separate
sender timestamps; evidence exposes direct receptions and their exact total.
The existing payload-browser backlink still requires Public and Active.
Stored-message lifecycle cleanup remains deferred.

### Rolling Worker upgrades

Run one Worker replica normally and keep the API at one replica. Each Worker
independently subscribes to MQTT and consumes both PGMQ queues. Configure the
Deployment with `RollingUpdate`,
`maxSurge: 1`, and `maxUnavailable: 0`. In Production opt in using
`ReportDelivery__Enabled=true`, configure the real `DummyMqtt__Endpoint`, region and
database, and bind the HTTP listener for pod probes. Use `/ready` for readiness
(MQTT subscription, PostgreSQL queue access and applied migrations), `/alive`
for liveness, and give the process time to handle SIGTERM. Do not send live
traffic to the probe endpoints or expose them through a public ingress.

Apply additive migrations once before starting the new pods, using DatabaseSetup.
Keep both versions' queue names, envelopes, grouping keys and database reads/writes
compatible. Do not drop columns or retire formats until no running or rollback
version needs them. Path candidates are recomputed from each assessment's knowledge;
the legacy cache columns remain in PostgreSQL for older Workers.
Both pods can receive a copy of the same report; existing
reception identity deduplicates matching reports with frame bytes while distinct
receptions stay separate. Captures without usable bytes may retain both copies.
Ordering and exact path resolution can differ, but a queue claim and its writes
still commit together. With no broker buffering, overlap reduces planned gaps; it
cannot recover messages sent while neither pod can receive and durably enqueue.

**Do not treat direct overlap from `debcc3d` as qualified for contention safety.**
The two executables passed a local handoff with the same decoder, channel
configuration and keys, but the old Worker can quarantine valid work if it loses
a write race at its attempt limit. PGMQ grouped-head claims are not a lock on the
whole content group: a lower-ID message can commit after a higher-ID claim.

This rollout assumes no intermediate build with deferred-delivery persistence
was deployed. If one was, drain pending deferred dispositions with that build
before switching; this Worker does not read them.

Do not treat the earlier `StorePacketContentResults` migration as rolling-compatible
with builds that still read its removed columns. That pre-release cutover requires
matching Worker and Gateway versions and has no historical backfill or legacy read.

Captured frames can be read immediately; payload interpretation remains null until
the Worker commits a stored result. If cutover fails, stop the affected services,
retain captured work and queues, and fix forward rather than restoring wire decoding.

## MQTT and MeshCore

Mosquitto **2.0.22** is anonymous, unencrypted, loopback-only, and in-memory.
Use synthetic data only. MQTT **3.1.1** and QoS **0–2** are supported by the
generator. Mosquitto also accepts MQTT 5. The
[reference MeshCore broker](https://github.com/michaelhart/meshcore-mqtt-broker/tree/4c0496b15a0473045d289527f2ffbe39f73271c5)
has no QoS 1 cap; its authentication, authorization, filtering, and `/status`
retain handling are **not** reproduced here. Use that broker for those behaviors.

The standalone [MeshCore library](libraries/Pulsas.MeshCore/README.md) contains
packet encoding/decoding and payload codecs. It has no MQTT, hosting, or database dependency.

## Check changes

```sh
dotnet tool restore
dotnet restore Pulsas.slnx
dotnet csharpier format . --include-generated
dotnet csharpier check . --include-generated
dotnet build Pulsas.slnx --no-restore
dotnet test Pulsas.slnx --no-build --no-restore
```

After the final edits, run Slopwatch from the repository root:

```sh
dotnet tool run slopwatch -- analyze --fail-on warning \
  --exclude '.tmp/**,.aspire/**,.repowise/**,.serena/**,.claude/**,.codex/**,.cursor/**,.kiro/**,**/TestResults/**'
```

The pinned local tool uses `.slopwatch/baseline.json` to distinguish existing
findings from regressions. Fix new findings rather than updating the baseline
to pass the check.

CSharpier **1.4.0** is pinned. Codec tests include independent cryptographic
vectors and malformed-input cases. Broker integration tests are opt-in; see
the [generator](tests/Pulsas.TrafficGenerator.Tests/README.md) and
[Worker](tests/Pulsas.Worker.Tests/README.md) test instructions.

### Web GraphQL types

GraphQL Code Generator validates the operations listed in `projects/Web/codegen.yml`
against `projects/Web/graphql/gateway.graphql`. Edit the operations, not the
generated output at `projects/Web/src/generated/graphql.ts`. The schema exporter
builds the actual Gateway schema without starting the host, using real
credentials, or connecting to a database.

From the repository root, with the normal Gateway dependencies already in the
local NuGet cache and the locked Web dependencies installed, refresh the schema
and generate the documents and types without live introspection:

```sh
dotnet restore tools/GatewaySchemaExport --source tools/GatewaySchemaExport -p:NuGetAudit=false
dotnet run --project tools/GatewaySchemaExport --no-restore -- --write projects/Web/graphql/gateway.graphql
npm --prefix projects/Web run codegen
```

Check both artifacts without rewriting them:

```sh
dotnet run --project tools/GatewaySchemaExport --no-restore -- --check projects/Web/graphql/gateway.graphql
npm --prefix projects/Web run codegen:check
```
