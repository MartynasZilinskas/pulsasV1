# Replaying synthetic MeshCore traffic

For normal local development, run `aspire run` and select **Start traffic** on
`traffic-generator`. The default `Lithuania` profile needs no manual region setup.
Aspire runs database setup before the Worker, then starts the generator once
the Worker is ready. This adds missing region rows to the local development
database without changing existing IDs, names or shapes.

For live activity in **Channels**, select **Run scenario…** on `traffic-generator`,
choose **Lithuania**, leave the numeric defaults and check **Run continuously
until stopped**. Use **Status** to see the run ID, settings, completed cycles,
rounds and report counts. **Stop traffic** cancels the run. **Replay** starts
the last accepted settings under a new ID; it does not replay identical bytes.
**Start traffic** still uses startup settings and runs once.

The Development dashboard posts to `/traffic/run` with the following defaults:

```json
{"scenario":"Lithuania","rounds":12,"intervalMilliseconds":5000,"speed":1,"maxReportsPerSecond":25,"seed":42,"continuous":false}
```

Run and `POST /traffic/replay` require a loopback broker and return 409 while
busy. An invalid selection does not replace the replay settings. Interactive
runs use the current time, 1–1000 rounds, intervals of 1000–3600000 ms, speed
0.01–1000 (Kaunas: 1) and 1–100 packet reports per second. The configured
duration limit applies to each cycle. Only completed cycles repeat; a timeout
or error ends the run. Observer identities persist but radio state resets.
Configure `TrafficGenerator__Inventory` at startup to make Custom available.

For isolated tests, use a disposable local MQTT broker and database, not a retained stack. The
[Worker test setup](../../tests/Pulsas.Worker.Tests/README.md) describes the
PostGIS/PGMQ image and required loopback endpoints. For manual runs migrate the
database first, then add each receiving region once (new UUID, `Code` such as
`KUN`, `CountryCode` `LT`). A region describes the receiver, not the origin.
Start the Worker with `DummyMqtt__Endpoint=ws://127.0.0.1:9001/mqtt`,
`DummyMqtt__Region=KUN`, report delivery enabled, and the same database as
Gateway for the single-region example below. For the default [`Lithuania`](#lithuania)
scenario, use [all four receiving regions](#regional-runs) and the
[Lithuania chat settings](#lithuania). Configure `#test` for the Kaunas example.
Wait for the Worker subscription.
Replace the example ports with those of your own disposable services.

From the repository root, after restoring the declared dependencies:

```sh
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5300 \
TrafficGenerator__Endpoint=ws://127.0.0.1:9001/mqtt TrafficGenerator__Region=KUN \
TrafficGenerator__Scenario=KaunasV2 TrafficGenerator__Rounds=60 \
TrafficGenerator__StartAt=2026-11-02T10:00:00Z TrafficGenerator__Seed=42 \
TrafficGenerator__IntervalMilliseconds=60000 TrafficGenerator__Speed=60 \
TrafficGenerator__SimulatedStatus=true \
dotnet run --project projects/TrafficGenerator --no-restore --no-launch-profile

curl http://127.0.0.1:5300/traffic/status
curl -X POST http://127.0.0.1:5300/traffic/start
curl http://127.0.0.1:5300/traffic/observers
curl -X POST http://127.0.0.1:5300/traffic/stop
```

Startup connects but publishes nothing. Start is idempotent while running.
Stop cancels queued sends; the next start has a new run ID and fresh queue.
`OriginEvents` counts original transmissions, including those nobody heard.
`PublishedPacketReports` counts completed MQTT calls, not stored receptions.
For a replay, keep the same build, inventory, seed, UTC start, interval and
round count. `Speed=1` is real time; `60` plays one minute per second. Signal,
loss, routes and ordering use simulated time. The report timestamp is a
publisher claim based on simulated hearing, not a trusted `heardAt`. Worker
arrival and status use wall time. Replaying into the same database can deduplicate
reports. Use a fresh database to compare counts. An old simulated start may
leave newer advert metadata in place. Check `State` and `Error` for a failed run.

## Scenario choices

**Start traffic** runs `Lithuania` by default. To change the startup profile, set
`TrafficGenerator__Scenario` before launch. The examples below are synthetic
choices, not reconstructed Beacon conversations or device outages.

* `Kaunas` is the lightweight alternative. It uses the original wall-clock pacing,
  random chat and observer behavior (defaults: 12 rounds, 5000 ms, 3 observers).
  Seeded playback and directed links apply to the network scenarios below.
* `Repeater`: use two rounds. Listener reports Relay's signed advert. Relay then
  reports Sender before appending its two-byte prefix. Listener sees the same
  payload with that prefix. Listener has no advert in this run.
* `Outages`: 12 rounds. Relay joins late, stops forwarding in round 2, stops
  reporting in 3, loses radio in 5, reboots in 7, delays publication in 8 and
  leaves briefly in 10 (zero-based). A reporting outage does not cut the link.
* `KaunasV2`: 29 rounds cover all sources. Fourteen repeaters include the five
  original signing identities. One repeater, four room servers and one of
  eleven clients report. Links and positions beyond the fixture are invented.
  Each round starts one advert and one chat, scoped or unscoped. The station
  links drop 12% of arrivals on average by design, not by measurement.
* [`Lithuania`](#lithuania): 12 rounds cover ten city clusters, twenty relay
  towns and a mobile client. Use all four receiving regions below.
* `Conversations`: 12 rounds include signed local and scoped adverts, role and
  position changes, a stale advert, overlapping chats and a quiet opening.
  The Aspire fixture includes `#pulsas-lab`; omit it from a standalone Worker
  to see opaque traffic alongside `#test`.
* `Peers`: 13 rounds. Requests, responses, anonymous requests and PATH returns
  precede direct text and ACK cases. Routes include flood discovery, scoped
  direct, delay, no reply, stale routes, retries, replacement and flood fallback.
  A retry has a new attempt flag. Only a delivered message earns its checksum.
  The pair secret is a public fixture, not ECDH. The block transform and MAC
  use the protocol format. ACKs use the four-byte form. Only the simulator knows
  these relationships; the browser shows header facts, not proof of delivery.
* `Probes`: 12 rounds cover discovery filters and response tags, a reboot burst,
  completed, partial and unreachable TRACE routes, and MULTIPART ACKs. TRACE
  progress bytes are signal samples, not ordinary path prefixes. After direct
  text delivery, the listener sends a MULTIPART ACK with one transmission
  remaining, then an ordinary ACK 300 ms later with the same checksum. This
  follows MeshCore `81dbae5`, `BaseChatMesh::sendAckTo` with extra ACKs enabled.
* `Sensors`: 32 rounds give 22 reports before propagation, with a slower interval
  and a gap in rounds 20–23. MeshCore `81dbae5` (`docs/payloads.md`,
  `src/helpers/BaseChatMesh.cpp`, `src/helpers/sensors/LPPDataHelpers.h`) defines
  the GRP_DATA envelope and reading formats. The developer type `0xffff` carries
  a synthetic CayenneLPP application: position, temperature, humidity, voltage,
  charging and uptime. `SensorTrafficTests` decodes it independently. Pulsas
  exposes only group data and the `#test` channel hash, not decoded telemetry.
* `Custom`: pass `TrafficGenerator__Inventory` as the absolute path to
  [example-network.json](example-network.json), with at least seven rounds.
  Use distinct public **fixture** seeds only. Each neighbour is an outgoing
  link; add the reverse direction explicitly. Link delays and jitter are in ms,
  loss is a probability, and RSSI and SNR may be null. `fadePerRound` and
  `interferenceEvery` vary the link. Advert and chat weights choose one event
  per round, rotating through sources. Timed changes can set `radio`,
  `forwarding`, `reporting` and `publishDelayMilliseconds`. The process endpoint,
  not inventory metadata, selects the broker. Set the same region on each
  observer and the generator (`KUN` for this example).

## Regional runs

For standalone runs, create `VNO`, `KUN`, `PLQ` and `SQQ` in the disposable database. Use
`DummyMqtt__Region=VNO`, `DummyMqtt__AdditionalRegions__0=KUN`,
`DummyMqtt__AdditionalRegions__1=PLQ`, `DummyMqtt__AdditionalRegions__2=SQQ`.
These are literal topic segments, not MQTT wildcards. The generator chooses
regions per station. In the three profiles below, two SQQ repeaters report.
A moving client switches its first hop midway through each twelve-round cycle.
Its signal weakens as it moves.

| Scenario | Cross-cluster payloads in rounds 0–3 / 4–7 / 8–11, seed 42 |
| --- | --- |
| `Regional` | 20 / 20 / 20 with the bridge up |
| `Partition` | 20 / 0 / 20 as the bridge loses and regains radio |
| `LongLink` | 0 / 10 / 0 with temporary weak links from SQQ to VNO and KUN |

Overlap counts a payload seen on both sides, not every reception. Both sides
keep local traffic. The temporary links have 15% and 30% simulated loss. West
and East share a one-byte prefix but differ at two bytes. Alternating widths
show the ambiguity. Removing a link affects future traffic, not stored paths.
These are not historical boundaries, outage reports or RF predictions.

### Lithuania

Aspire configures the four Worker subscriptions unless you specify your own
`DummyMqtt__AdditionalRegions` list. In Development it also enables the
[25 public channels](../../configuration/chat.json) plus the other profiles’
`#pulsas-lab` channel unless you supply your own
`chat` section. For a standalone Worker with no other configuration, set the
subscriptions as above, `PULSAS_SECRETS_PATH` to the absolute path of
`configuration/chat.json`, `GeographyCatalogue` to the absolute path of
`geography/catalogue.json` and `scopes__0__name=eu`.

Each 12-round cycle sends 30 group messages, two or three per round, using the
[channel guide](https://atvirastinklas.lt/zinynas/pokalbiu-kanalai). City channels
use county scopes, regional channels use `#vno`, `#kun`, `#plq` or `#sqq`, and
`#eu` and `#baltics` use `#eu`. `Public` and national channels use `#lt`.
The extra `#testing` channel uses `#kun`, `#wardriving` has no fixed scope, and
the `#emergency` message is a drill. Each rotation shuffles channels without
replacement and draws new messages from a seeded sequence. Change the seed for
a different sequence. County traffic stays in its city cluster, and regional
traffic can traverse only that region’s corridors. Link loss still applies.

The default run uses 12 rounds five seconds apart. To simulate a longer trip,
start the generator on a disposable loopback broker, replacing
`9001` with its WebSocket port. Keep the Worker and Gateway on the same
migrated database. Wait for the Worker and simulated status subscriptions.

```sh
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5300 \
TrafficGenerator__Endpoint=ws://127.0.0.1:9001/mqtt \
TrafficGenerator__SimulatedStatus=true \
TrafficGenerator__StartAt=2026-11-02T10:00:00Z TrafficGenerator__Seed=42 \
TrafficGenerator__Rounds=12 TrafficGenerator__IntervalMilliseconds=600000 \
TrafficGenerator__Speed=120 \
dotnet run --project projects/TrafficGenerator --no-restore --no-launch-profile
```

In another terminal, run `curl -X POST http://127.0.0.1:5300/traffic/start`.
The generator schedules ten-minute steps five wall seconds apart. The
[publication limit](#bounded-runs) can delay them. Watch the node map populate from signed adverts.
`LT Mobile` travels between Vilnius and Kaunas on a four-hour return trip.
For a simulated day use `TrafficGenerator__Rounds=144` and
`TrafficGenerator__DurationSeconds=1200` at the same interval and speed.
Keep the simulated end in the past: Worker rejects future-dated metadata beyond
its clock tolerance. Playback does not backdate the Worker's arrival clock.

| Receiving feed | City clusters | Reporting identities |
| --- | --- | ---: |
| VNO | Vilnius, Utena | 5 |
| KUN | Kaunas, Alytus, Marijampolė | 7 |
| PLQ | Klaipėda, Tauragė, Telšiai | 7 |
| SQQ | Šiauliai, Panevėžys | 6 |

Each city has a reporting repeater and room server. A field client in each
of the five largest cities also reports. Another 20 repeaters connect the
clusters. All 51 identities and links are synthetic. Coordinates approximate
town centres, not real equipment. Loss and jitter vary by direction. A missed
advert can leave a relay off the map until the next cycle.

* Local direct messages go from a field client to its room server. The city
  repeater can hear them but does not forward them. Expect zero per round from
  midnight to 06:00, three from 17:00 to 22:00 and one otherwise, in Vilnius
  local time. The larger five cities are twice as likely to originate one.
* In rounds 0, 4 and 8, look for a `#test` flood from Vilnius. The shortest
  observed path at Kaunas changes from two prefixes to four and back to two.
  Elektrėnai loses radio in rounds 4–7, so traffic detours through Širvintos,
  Ukmergė and Jonava. In rounds 8–9 a temporary weak link also carries some
  traffic directly from Klaipėda to Telšiai. Round numbers start at zero.

## Bounded runs

`Lithuania`, `Busy` and `Faults` require a disposable loopback broker. They stop
after the configured rounds or `TrafficGenerator__DurationSeconds` (default 120, maximum
3600 wall seconds), whichever comes first. The latter reports `DurationLimit`,
not successful completion. `TrafficGenerator__MaxReportsPerSecond` caps packet
reports independently of playback speed (default 25, maximum 100). Status is
separate. Use 1–1000 rounds at least 1000 simulated milliseconds apart.

`Busy` has sixteen observers. Each six-round cycle includes discovery, two
quiet rounds, concurrent chats, a peer exchange and a burst. To play an hour
in real time use 60 rounds, interval 60000, speed 1 and duration 3600. To load
test separately, use 12 rounds, interval 5000 and speed 100. Stop during a
burst to cancel pending work. Restart reuses identities, not the pending queue.

`Faults` sends twelve events to two receivers per cycle. Only this profile
corrupts reports. Counts below cover one cycle on a fresh database.

| Round | Expected result |
| --- | --- |
| 0 | Bad signature: store both receptions, quarantine both content jobs, accept no node metadata. |
| 1 | Malformed JSON: quarantine both ingestion jobs, no receptions. |
| 2, 3 | Invalid hex and truncated frame: store the decode errors without packet links. |
| 4 | Unsupported version: store the frame, do not interpret the advert. |
| 5, 6 | Missing signal stays null. Invalid time remains an invalid publisher claim. |
| 7, 8 | Send a valid sample in round 7. In round 8 publish each receiver's report twice. Keep one reception per observer for each event. |
| 9, 10 | Delay the earlier hearing until after the later one. Keep both timestamps. |
| 11 | Retain the MULTIPART header. Its empty nested ACK has no checksum. |

The 26 packet publications yield 22 stored receptions, nine wire packets and
nine payloads. Four jobs go to quarantine, but two are **content** jobs for
already stored receptions. Two duplicate deliveries add no rows. Only status
reports refresh live presence, not packet reports.

## Development view

Run the development Web server with `PULSAS_GATEWAY_URL` pointing to the local
read-enabled Gateway.
Set `Gateway__WebSocketFrontendOrigin` to the exact Vite origin. In Packets,
select a reception and open **Full overview → Reception**. The advertised node
requires full key equality and accepted signed metadata. This does not
authenticate the publisher or prove presence or forwarding.

By default, network scenarios on `localhost`, `127.0.0.1` or `::1` publish
`meshcore/{region}/{publicKey}/status`. The Worker persists these synthetic
reports for **Nodes → Observers**. Reporting stations send a heartbeat every
15 wall-clock seconds, independent of playback speed. An explicit disconnect
ends the online session, including when a run stops or completes. The original `Kaunas`
fixture still sends only start and end statuses. Use an isolated broker and
database; anyone on the development broker can publish synthetic reports.

Built-in scenarios report synthetic board models (`model`), firmware versions
(`firmware_version`) and publishing software (`client_version`). For example,
a RAK4631 running v1.17.0 might report via `meshcore-dev/meshcore-ha:3.0.7`.
Custom inventories can set `clientVersion` alongside `model` and `firmwareVersion`.
The Worker retains the last reported values across disconnects. Node overview
shows the firmware, board, publishing client and last reported device uptime under
**Observer info**. Synthetic `stats.uptime_secs` advances with wall time from a
per-device simulated boot and is independent of MQTT reconnects and playback speed.

For the separate in-memory snapshot, use `TrafficGenerator__SimulatedStatus=true`
as in the examples above and set `PULSAS_SIMULATOR_URL=http://127.0.0.1:5300`
on Web. This mode requires a loopback broker and sends status only to
`pulsas/simulation/{region}/{publicKey}/status`, bypassing Worker presence.
Refresh `/simulated-observers` to see the snapshot. Its stale threshold is
90 seconds, compared with one minute for Worker presence.

## Qualification and comparison

The December 21, 2026 run predates the 25-channel rotation and used the uncommitted `pulsas-106-traffic-generator`
worktree based on `ce86dac28cb39e00f206f8f2c93cc397a426896f`, .NET SDK 11.0.101,
Node 24.22.1, the locked Web dependencies, `/usr/bin/chromium`, the repository's
PostGIS/PGMQ image and Eclipse Mosquitto 2.0.22. No shared stack is needed.
Use the disposable database setup linked above. After approval, start a separate
broker and use the printed host ports in place of `DB_PORT` and `MQTT_PORT`:

```sh
podman run -d --name pulsas-simulator-mqtt -p 127.0.0.1::9001 \
  -v "$PWD/projects/AppHost/configuration/mosquitto.conf:/mosquitto/config/mosquitto.conf:ro" \
  docker.io/library/eclipse-mosquitto:2.0.22
podman port pulsas-simulator-mqtt 9001

mise run check-dotnet
mise run check-web
dotnet test tests/Pulsas.TrafficGenerator.Tests --no-build --no-restore \
  --filter 'FullyQualifiedName~NetworkScenarioTests|FullyQualifiedName~LithuaniaNetworkTests' --logger 'console;verbosity=detailed'
PULSAS_SIMULATOR_BROWSER=1 PULSAS_PGMQ_TEST_PORT=DB_PORT \
PULSAS_WORKER_MQTT_ENDPOINT=ws://127.0.0.1:MQTT_PORT/mqtt \
dotnet test tests/Pulsas.Worker.Tests --no-build --no-restore \
  --filter 'FullyQualifiedName~WorkerPipelineIntegrationTests|FullyQualifiedName~Historical_ingestion|FullyQualifiedName~Observer_matching_node|FullyQualifiedName~Prefix_edge_is_invalidated|FullyQualifiedName~Flood_path_widths|FullyQualifiedName~Evidence_waiting_ahead|FullyQualifiedName~Independent_advert_support' \
  --logger 'console;verbosity=detailed'
mise run check-slop
podman rm -f -v pulsas-simulator-mqtt
```

Use a free loopback port 5183 for Vite. Remove both disposable containers after
testing, even on failure. The harness creates and migrates a fresh database for
each case, adds receiving regions and starts the Worker, Gateway and generator.
It checks the idle state before starting traffic. It waits for ingestion and
content queues to drain before checking stored facts. Without the browser flag,
the pipeline still exercises the executable and Gateway but not Chromium.

The browser runs use the normal subscription and history query, not intercepted
responses. In `Repeater` the old online report first showed **Stale**, then
**Online** on startup and **Offline** on completion. The 16-second interval
allowed one heartbeat per observer. Both incoming and forwarded copies appeared
live and after reload. Only the repeater had a matching advert. A separate
ingestion test submits a historical report and replays it with a fresh arrival
time. Neither observer nor broker gained a live timestamp.

### Results through MQTT and PostgreSQL

Network runs used seed 42, start `2026-11-02T10:00:00Z`, five-second intervals
and speed 100 unless noted. `Repeater` ran at speed 1 with 16-second intervals,
`KaunasV2` and the `Lithuania` browser run at speed 12. `Kaunas` uses the original random chat schedule and
1,200 ms intervals here, so its counts can vary. The table excludes status and
restart traffic. The Worker can store several reports for one wire packet and
several wire packets for one payload. Unheard events produce no stored payload.

| Scenario | Rounds | Origins | Published | Stored receptions | Wire packets | Payloads |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Kaunas | 12 | 19 | 74 | 74 | 74 | 19 |
| Repeater | 2 | 2 | 3 | 3 | 3 | 2 |
| Outages | 12 | 12 | 16 | 16 | 16 | 10 |
| KaunasV2 | 29 | 58 | 320 | 320 | 320 | 58 |
| Conversations | 7 | 13 | 70 | 70 | 35 | 13 |
| Peers | 13 | 35 | 154 | 154 | 77 | 34 |
| Probes | 12 | 34 | 74 | 74 | 37 | 34 |
| Sensors | 32 | 22 | 132 | 132 | 66 | 22 |
| Custom | 12 | 12 | 10 | 10 | 10 | 7 |
| Regional | 12 | 60 | 492 | 492 | 372 | 60 |
| Lithuania | 12 | 69 | 1243 | 1243 | 870 | 68 |
| Partition | 12 | 60 | 392 | 392 | 302 | 60 |
| LongLink | 12 | 60 | 225 | 225 | 182 | 60 |
| Busy | 12 | 28 | 325 | 325 | 59 | 28 |
| Faults | 12 | 12 | 26 | 22 | 9 | 9 |

At speed 100 without a rate cap, Mosquitto dropped messages queued for the
Worker during `Lithuania`. With the default cap of 25 reports per second,
the Worker stored all 1,243 reports at both tested speeds. Gateway returned
50 nodes with coordinates, including all ten city repeaters. Chromium showed
live receptions and history, and map search found Vilnius, Klaipėda, Šiauliai
and Kaunas with external requests blocked.

`Conversations` stopped after the stale advert to check that the newer name
survived. `Peers` produced seven requests, seven responses, one anonymous
request, six PATH returns, eight texts and five standalone ACK payloads.
`Probes` produced 18 CONTROL, four TRACE, four direct text, four MULTIPART and
four ordinary ACK payloads. Gateway returned matching checksums for both ACKs.
The fault table above accounts for all rejections. The remaining profiles had
no quarantines. No generator run reported a publication failure.

The harness restarted `KaunasV2`, `Outages` and `Busy` with the same simulated
start, then stopped each during replay. Each had a new run ID, the original
observer keys and the same stored reception count after the queues drained.
Replaying the same reports did not add duplicate receptions. A separate `Busy`
run at four reports per second reached `DurationLimit` after two seconds, with
eight reports stored. The limit is a ceiling, not a throughput guarantee.

The original 26 selected integration checks passed. We ran `Lithuania`
separately. After correcting the MULTIPART
sequence, we repeated the affected `Probes` case through Gateway. The table
uses the corrected result. The broader database suite has three known failures
also reproduced on the base revision: two out-of-order assessment cases and
the channel message-page SQL assertion. The simulator checks do not qualify
mixed-version deployment, production load or live presence.

### What the simulation matches

The `KaunasV2` and `Busy` distribution checks use seed 42, Unix start 1760000000, sixty
one-minute rounds and unaccelerated simulated time. `KaunasV2` originated 60
adverts and 60 chats. Its 654 reports contained 654 wire variants and 120
payloads. For comparison with Beacon we grouped copies by payload and counted
distinct receivers. This is not an assertion that Beacon's hash is a Pulsas ID.

| Measure | Synthetic | November 2 Beacon reference |
| --- | ---: | ---: |
| KUN median receivers per group | 5 | 5 |
| KUN median flood hops | 5 | 6 |
| Flood hops, p95 | 12 (KUN) | 13 (all regions) |
| Reports/minute, median / p95 | 11 / 12 (KUN) | 6 / 24 (KUN) |
| One / two / three byte widths | 198 / 389 / 67 (30% / 59% / 10%) | 31% / 67% / 2% overall |
| Median RSSI / SNR | −92 dBm / 4.5 dB (KUN) | −86 dBm / 9.8 dB overall |
| Busy reports/minute, median / p95 / max | 17 / 78 / 120 | 25 / 86 / 198 overall |

The fixed KUN cadence gives less variation than the export. Weak station links
lower both signal medians. `Busy` generated 1,557 hearings from 133 origins,
including quiet minutes. These figures describe simulated minutes, not broker
throughput. The accelerated test limits publication separately.

The offline `Lithuania` day (seed 42, `2026-11-02T10:00:00Z`, 144 ten-minute
rounds) produced 15,104 reports from 852 transmissions. All 51 identities
advertised successfully at least once. All four feeds heard 405 of the 427
distinct flood payloads. Flood paths had a median of 5 hops and a p95 of 10,
versus 5 and 13 in Beacon. Median RSSI and SNR were −88 dBm and 7.5 dB.
The ten-minute schedule bunches activity together: reports per simulated
minute were 0 / 111 / 191 (median / p95 / max), versus 25 / 86 / 198 in
Beacon. Use this profile to test geographic reach, not sustained traffic.

Beacon retained 1,362,133 observations across 227,140 hashes, at most one per
observer and hash, without original MQTT directions. Its request, response,
anonymous request and PATH traffic accounted for 59.38% of observations and
55.18% of hashes. The generator exercises those exchanges in `Peers` rather
than imposing that fraction on every profile. Beacon's 65,658 group data
observations do not establish which applications sent them. No profile infers
actual packet loss or radio latency from the export.
