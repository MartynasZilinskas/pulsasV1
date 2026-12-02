# Dummy Worker tests

## Broker-free path assessment

`Mesh_channels_read_real_projected_messages_and_direct_receptions` also covers
active public channel reads, inactive/private lookups, encrypted
GroupText ingestion and projection, traversal from the message's single payload
to packets and receptions, and direct reception counts/paging. It uses the same
disposable database setup below.
Add `PULSAS_CHANNEL_WEB_SMOKE=1` to run its opt-in real browser → Vite → Gateway
smoke path on loopback port 5182; this requires the existing Web dependencies and
Chromium. The test starts/stops those task-owned listeners and drops its UUID-named
database. This is separate from the intercepted Web browser suites.

`PathAssessmentIntegrationTests` submits synthetic reports to the real durable
receiver, processes both queues, and inspects persisted reception assessments.
It exercises the Core assessment manager using `TrackingDbContext` directly,
including the shared delivery transaction and single-command knowledge read.
It uses the disposable loopback PostgreSQL container below, creates UUID-named
`path_test_*` databases, applies production migrations, and drops only those databases.
Neither MQTT nor a running Worker executable is required. One case starts Gateway
on an ephemeral loopback HTTP port and queries the same stored packet through two
different receptions before and after evidence changes. It also runs the unchanged
reception-browser operations copied from the old client into
`tests/fixtures/graphql/reception-browser.graphql`. Do not set a retained database
connection for this suite.

For the narrow packet cutover smoke test, start with
`Recorded_control_receptions_are_read_from_durable_ingestion` on the authorized
disposable database. It applies the migrations to an empty database and reads a
captured CONTROL frame through Gateway before and after production content work.
The other content-cutover cases cover real enqueue success and failure at the
MQTT callback, ADVERT verdict reuse and quarantine rollback, shallow/opaque
payload reads, and per-payload chat evidence across channel key changes and removal.
The queue-history cases exercise the three retention limits under concurrent
completion and verify archive ordering when workers finish out of start order.
The broker-backed Worker executable test below separately checks MQTT transport
and hosted delivery.

Run the `Live_` tests against the same disposable PostgreSQL container to verify
the Worker → PostgreSQL → native Gateway WebSocket path and registry pagination.
The stalled-send test injects a blocked write below the Gateway's socket adapter
and verifies that the deadline aborts the connection and releases subscriptions.

```sh
PULSAS_PGMQ_TEST_PORT=<disposable-database-port> mise exec -- dotnet test tests/Pulsas.Worker.Tests \
  --filter 'FullyQualifiedName~PathAssessmentIntegrationTests.Live_'
```

The `Mesh_traffic_` Gateway tests cover the summary, trend, and distributions.
The summary fixture checks that two observers hearing the same frame in different
hours contribute to both trend buckets but count as one wire packet in the window
summary. A different path adds a wire packet without adding a shared payload.

For timing output, run `Mesh_traffic_reads_stay_within_gateway_limits_on_a_synthetic_month`
against the disposable database with `--logger 'console;verbosity=detailed'`.
It ingests the canonical packet and observer identities through durable delivery,
then seeds bulk receptions via EF for read qualification: 2,000 receptions/day
for 30 days, eight observers, one region, 128 wire packets over 32 payloads,
75% of arrivals in a roughly 30-minute daily burst, and independent missing
SNR (10%) and RSSI (20%) samples. It measures each full GraphQL read at 24h, 7d,
and 30d after warm-up, with and without an observer filter, three times. On a
local PostgreSQL 18 run, the slowest observed unfiltered HTTP reads were:

| Read | SQL reads | 24h (2,000 rows) | 7d (14,000 rows) | 30d (60,000 rows) |
| --- | ---: | ---: | ---: | ---: |
| Summary | 3 | 9.2 ms | 14.6 ms | 53.0 ms |
| Trend | 1 | 19.6 ms | 80.8 ms | 369.0 ms |
| Distributions | 2 | 11.2 ms | 6.7 ms | 25.6 ms |

The slowest SQL read was the unfiltered 30-day trend (286.3 ms).
All measured requests fit the 2-second command and 3-second Gateway timeout
settings. This workload does not justify rollups. Before adding them, profile
the 30-day trend with higher packet cardinality and concurrent ingestion and reads,
and the summary with a denser tag catalogue. If those reads approach the limits,
inspect the query plans first. Any rollup must preserve exact window totals:
adding per-bucket distinct counts would double-count packets and payloads seen
in several buckets. These timings do not qualify production load or ingestion throughput.

`Shared_payloads_expose_canonical_packets_and_earliest_retained_representative`
ingests repeat receptions and distinct wire packets through production delivery.
It checks payload ordering, totals, representative selection (including backfill,
ties, and removal), canonical packet and reception nodes, and scoped history
cursors through Gateway HTTP.

```sh
PULSAS_PGMQ_TEST_PORT=<disposable-database-port> dotnet test tests/Pulsas.Worker.Tests --no-restore \
  --filter 'FullyQualifiedName~PathAssessmentIntegrationTests|FullyQualifiedName~PathAssessmentMigrationTests|FullyQualifiedName~NetworkPacketGeneratorTests|FullyQualifiedName~ReceptionGraphQLTests'
```

The network inventories and generator are adapted from the previous repository's
fixture-driven harness. Their signing seeds are synthetic test identities. Directed
links, hearing-before-forwarding, deterministic virtual-time ordering, duplicate
hearings and per-execution forwarding suppression are test ground truth, never
preloaded resolver evidence. Only generated packet reports enter production ingestion.
The adapter translates the fixture broker to a synthetic WebSocket endpoint without
connecting; simulated hearing time is a report claim, separate from local arrival.
Normal persistence still leaves `HeardAt` null. This qualifies analyzer behavior,
not physical RF or firmware timing.

### Backend review verification (PULSAS-70)

Verified at `cdcde7b` plus the PULSAS-79 patch on disposable Podman PostgreSQL
18.6 / PGMQ 1.13.1. Plans below came from the actual parameterized EF commands
replayed with `EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)` after `ANALYZE`. These are
single warm-buffer samples on synthetic data, not production timings.

**PULSAS-71:** The histogram used a seven-day range in the existing 60,000-row
traffic fixture (eight observers, 128 packets), with one-hour UTC buckets.
Both plans hash-aggregate on `date_bin` and packet type after joining packets.
The unfiltered plan preserves the left join and uses the arrival index; the
observer/region/type case uses the observer/arrival index and an inner hash
join. The region and packet type are additional predicates; the observer is
what makes this fixture selective.

| Histogram | Input receptions | Groups | Shared hits / reads | Planning / execution (ms) |
| --- | ---: | ---: | ---: | ---: |
| Arrival range only | 14,000 | 168 | 321 / 0 | 0.306 / 2.215 |
| Observer, `TST`, `RawCustom` | 1,750 | 168 | 255 / 0 | 0.206 / 0.666 |

`Reception_histogram_shares_filter_membership_and_refreshes_only_the_tail`
also passed, confirming the prior membership, precise bounds, unclassified
receptions, and refresh evidence.

**PULSAS-72:** The plan fixture used 32 public channels with 128 messages each,
two receptions per message, tied first arrivals, and distinct parent cursors
and limits of 3–11. The manager issued one command per batch and returned the
expected ordered page for every parent. PostgreSQL used one page `Limit` per
branch (under `Append` for 8 and 32), with each cursor-bearing branch applying
its own first-arrival and ID comparison before the limit. The limit is a page
bound, not an index seek on the computed first arrival. The sampled plans scan
and filter `chat_messages` per branch and use `IX_packets_ChatMessageId` and
`IX_packet_receptions_PacketId_ArrivedAt_Id` for evidence. The 32-parent plan
triggered JIT (976 functions); the smaller plans did not.

| Parents | Cursor branches | Rows returned | Shared hits / reads | Planning / execution (ms) |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 1 | 3 | 1,804 / 0 | 0.472 / 0.828 |
| 8 | 6 | 52 | 14,326 / 0 | 1.880 / 6.730 |
| 32 | 24 | 214 | 57,434 / 0 | 6.741 / 226.206 |

`Mesh_channels_read_real_projected_messages_and_direct_receptions` also passed:
one command each for batches 1, 8, and 32 on its smaller fixture, including
empty pages, independent cursors/limits, ties, and channel visibility.

**PULSAS-75:** Seven cases in `AdvertIntegrationTestsDelivery` passed through
the real receiver and both queues with a synthetic `KUN` region.

| Passing case | Persisted fields and outcome |
| --- | --- |
| `Verified_advert_and_appdata_bytes_survive_queue_ingestion` (`""`, `82`, `82ff`, `02ff`) | `Verified`, no failure reason, check time set; wire payload preserved and node projected. `Signed_advert_flows_through_queues_and_archives_reception_snapshot` separately confirmed admitted neighbour evidence and both archives for a valid ADVERT. |
| `Unverified_adverts_preserve_signature_fields_and_delivery` (`invalid`) | `InvalidSignature` / `SignatureMismatch`, check time set; no node, assessment, or admitted evidence; quarantined on the first attempt. |
| Same test (`malformed`) | `NotChecked`, no failure reason or check time; no node, assessment, or admitted evidence; quarantined on the first attempt. |
| Same test (`unsupported`) | `NotChecked`, no failure reason or check time; assessment persisted without evidence admission; no node or quarantine. |

**PULSAS-76/77:** Reused the payload, packet-page, and reception-history
qualification below; those queries are unchanged. The shared batched snapshot
run, `Prefix_edge_is_invalidated_by_new_collision_without_rewriting_prior_snapshot`,
passed through PostgreSQL and Gateway HTTP: exactly 4 MiB resolves, one byte over
returns `PATH_ASSESSMENT_TOO_LARGE`, a missing snapshot is null, and the valid
sibling still resolves. The captured batched SQL uses `ANY (@keys)` and
`CASE WHEN octet_length(text("Result")) <= 4194304 THEN text("Result") END`.
Repeated aliases for the 4 MiB snapshot used one SQL load. The test also
confirmed that an over-budget request is rejected before database access.

**PULSAS-79:** The independent-cancellation regression failed against the
pre-fix processor with an escaping `OperationCanceledException`, then passed
with the fix. PostgreSQL confirmed partial-work rollback, a committed attempt
increment and retry delay, quarantine at the configured maximum, progress for
the unrelated group, and FIFO resumption for both followers. The separate
shutdown regression confirmed that both the effects and the attempt rolled
back, with no delay, archive, or quarantine, and that redelivery succeeded.

### Application read qualification (PULSAS-76)

On disposable PostgreSQL 18.6, the comparison used the migrated schema with
15,002 synthetic payloads, 60,004 packet variants and 180,000 receptions, plus
one ingested fixture for the snapshot. Three packet histories had 15,000 rows
each; one variant per synthetic payload had no retained receptions. These are
median server execution times over three `EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)`
runs, not production latency measurements:

| Read | Existing SQL | EF candidate | Outcome |
| --- | ---: | ---: | --- |
| Payload list, first 30 | 49.6 ms | 52.6 ms | Replaced |
| Payload list, cursor, up to 30 | 49.8 ms | 51.1 ms | Replaced |
| Payload list, cursor reaching heavy histories | 51.1 ms | 54.7 ms | Replaced |
| Payload by ID, two hits including a heavy history | 0.81 ms | 1.71 ms | Replaced |
| Assessment snapshot by reception ID | 0.011 ms | 0.010 ms | Replaced |
| Packet pages, 1,024 requests (direct stress test) | 6.7 ms | 41.4 ms | Replaced |
| Reception history, 1,024 requests (direct stress test) | 143.4 ms | 29.5 ms | Replaced |

The payload query retains indexed per-packet `LIMIT 1` lookups to find eligible
payloads and limits the page before representative and aggregate lookups. The
by-ID plan still uses the content and reception indexes (184 to 215 shared block
accesses in the sample). An earlier `ROW_NUMBER` translation ranked across the
packet catalogue and was rejected. The snapshot query retains the primary-key
lookup and projects only the result of the database-side byte guard.

Both batched reads use one LINQ `Concat` (`UNION ALL`) branch per request,
with independent cursors and limits before hydration in the same statement.
At 1,024 direct read-manager requests, the packet statement grew from 1 KB to
285 KB and the history statement from 2.4 KB to 366 KB. First manager calls,
including EF translation, planning and materialization, rose from 20 to
1,059 ms and from 161 to 610 ms respectively. This was a stress test, not a
batch size observed through the cost-limited GraphQL gateway. Keep the typed
queries and revisit batching performance if real reads show a slowdown.

### Candidate matching cost (PULSAS-74)

A .NET 11 Release comparison on disposable PostgreSQL 18.6 used the nine width
1–3 paths from `branching.json` (15 shared trie steps), seeded through the real
delivery fixture. The comparison variant used the same per-assessment ordinal
prefix memo but did not read or update candidate membership in the matcher.
It retained the trie and schema. The larger catalogue added 4,092 synthetic
repeater keys that did not match the fixture paths.

The timed section was the assessment manager, including EF reads and writes,
not queue delivery or commit. Each run removed the existing snapshot within a
transaction, timed reassessment, checked that the stored JSON matched the original,
and rolled back. Cold runs also cleared the step cache columns before timing.
These are median milliseconds per assessment from 13 alternating batches of all
nine paths after warm-up, with tiered compilation disabled:

| Catalogue size | Cache state | Per-assessment memo | Persisted cache |
| ---: | :--- | ---: | ---: |
| 4 | Warm | 2.16 | 2.15 |
| 4 | Cold | 2.09 | 2.34 |
| 4,096 | Warm | 3.85 | 5.91 |
| 4,096 | Cold | 3.56 | 5.74 |

The small warm case was within run-to-run noise; the cache was slower in the
other cases. An isolated matcher run at 4,096 nodes also measured about 2.3 MiB
allocated per assessment for all cache hits, versus 2.2 KiB for memoization. Hits
avoid path-prefix scans but still fingerprint the entire catalogue and build an
ID lookup. These short, sparse paths do not justify the current cache; measure
longer paths and denser evidence before a separate cache-removal decision. The
stored cache and schema are unchanged.

### Migration and schema tests

`PathAssessmentMigrationTests` checks an upgrade containing pre-existing synthetic
reception evidence by comparing canonical rows before/after migration and repeat
application. It creates and removes only its own `path_migration_*` database.

`ReceptionGraphQLTests` checks the local schema, ID behavior, paging, and query
cost limits with the production GraphQL executor and no database or network.

Normal solution tests validate configuration and callback acknowledgment after
durable acceptance. The opt-in broker test exercises the production consumer,
both subscriptions, forwarding to a test-only receiver, and shutdown.
It publishes only synthetic, non-retained data in region `TST`.

Against an isolated local WebSocket broker:

```sh
PULSAS_WORKER_MQTT_ENDPOINT=ws://127.0.0.1:9001/mqtt \
  mise exec -- dotnet test tests/Pulsas.Worker.Tests --no-restore
```

Do not point this at a shared or external broker. This proves transport receipt
and durable-acceptance forwarding using a test-only receiver, not database persistence.
For the real generator path, run Aspire, wait for Worker health, start traffic,
and inspect `packet_receptions`, queue archives and `node_information` in Drizzle.

## Cached PostGIS geography

Run the opt-in suite through Aspire so it receives the existing database connection
without extracting passwords. From the repository root, start Aspire with:

```sh
./aspire.sh run -- --GeographyTests=true
```

The `geography-tests` resource waits for migrations, runs against **the same
retained `pulsas_dev` database**, and exits. Inspect it in the dashboard or use
`./aspire.sh logs geography-tests`; rerun with
`./aspire.sh resource geography-tests restart`. Normal startup omits this resource.
With a separately authorized local connection, the equivalent test filter is:

```sh
mise exec -- dotnet test tests/Pulsas.Worker.Tests \
  --filter 'FullyQualifiedName~GeographyIntegrationTests|FullyQualifiedName~AdvertIntegrationTests'
```

Set `PULSAS_GEOGRAPHY_TEST_CONNECTION` securely for that invocation; tests skip if
it is missing. Never point the suite at a remote/shared database. Tests use reserved
synthetic region codes `ZQA`, `ZQB`, `ZQC`, `ZQR` around coordinates 0–5 degrees.
Most roll back; concurrency cases commit UUID-tagged rows and remove only those
rows afterward. Two rollback-only cases temporarily instrument a database function
or procedure to prove unchanged inputs skip recomputation. They restore definitions
on transaction rollback. No databases, schemas, volumes, or existing rows are reset.

Coverage includes EF hydration, interior/outside/null positions, shared boundaries,
shape/code edits, direct/bulk deletion, protected historical references, assignment
tampering, unchanged-input caching, repeatable migration application, and concurrent
node/region writes and deletions in both lock orders. Lock assertions observe real
PostgreSQL advisory-lock waits, not timing-only sleeps. Repeatable-read writes are
explicitly rejected by the current implementation.

The same Aspire resource runs `AdvertIntegrationTests`, exercising the real manager,
codec, signature verification, atomic node writer and PostGIS assignment. The fixture
requires the retained KUN/PLQ/SQQ/VNO regions and never imports or replaces them.
It verifies ordering, concurrent public-key upserts, omissions/reset, malformed metadata,
coordinate bounds, signature rejection and future-skew policy. Each case removes only
its own random-key node. Generated demonstration nodes are not removed by this suite.

`AdvertIntegrationTestsDelivery` exercises the production queue receiver and processor
against test-owned random PGMQ queues in the migrated database. It verifies durable
acceptance, transactional ingestion/content rollback, retry exhaustion/quarantine,
per-reception clock context and malformed-packet evidence. It drops only its queues
and removes its own generated entities. It does not drain or purge production queues.

The GroupText cases in the same fixture use synthetic in-memory channel
configuration, test-owned channel rows and the real encryption codec. They exercise
configured matching, canonical message deduplication across attempts/paths, packet
links through shared encoded content, transaction rollback and retries. The reception race test seeds
the observer, broker and packet first, synchronizes two inserts, then asserts that
the exact `ux_receptions_identity` conflict is retried without duplicate content work.
Tests never read operator key files.

## Real Worker executable qualification

`WorkerPipelineIntegrationTests` requires both `PULSAS_PGMQ_TEST_PORT` and
`PULSAS_WORKER_MQTT_ENDPOINT`. Use only the separate disposable, loopback database
container described below and an isolated Mosquitto WebSocket broker. It creates
and migrates a UUID-named database, launches the built Worker executable with a
clean environment, and enables one synthetic hashtag channel. No operator secret
files, user-secrets settings, Aspire services or telemetry exporters are inherited.
The database user is the synthetic `pgmq_test` role; no credentials are extracted.

The real MQTT callback, durable receiver, ingestion queue and four-task content
pool process ADVERT and encrypted GroupText reports. The cases verify Unicode and
whitespace-only region IDs, ignored missing/malformed/mismatched `origin_id`,
100 ns timestamp distinctions, duplicate logs, canonical chat links, queue
archives and empty pending/quarantine queues. Worker logs must not contain raw
packet bytes or chat text. The test terminates its own Worker, drops only its
database and removes its ignored `.tmp/` scratch directory.

Set `PULSAS_PREVIOUS_WORKER_DLL` to the built `debcc3d` Worker DLL to add the
mixed-version case. It applies the additive migrations while the old Worker is
running, starts the Production replacement, and
checks probe behavior, dual capture, deduplication, and continued capture after
SIGTERM of the old Worker. This qualifies the two executables with the same
decoder and channel catalogue on disposable services, not a Kubernetes deployment.

For example, with the disposable services' actual published ports:

```sh
PULSAS_PGMQ_TEST_PORT=<database-port> \
PULSAS_WORKER_MQTT_ENDPOINT=ws://127.0.0.1:<mqtt-port>/mqtt \
  dotnet test tests/Pulsas.Worker.Tests --no-restore \
  --filter 'FullyQualifiedName~WorkerPipelineIntegrationTests'
```

Migration safety is also checked against pre-migration synthetic evidence: apply
through `DurableReportQueues`, insert region/observer/broker/reception rows, run
the production `DatabaseSetup` executable, and compare canonical JSON checksums
of all pre-existing fields. Legacy identity/timestamp fields must remain null;
running `DatabaseSetup` again must be a no-op. This check must not target a
retained database. Synthetic geography rectangles can qualify the existing
KUN/PLQ/SQQ/VNO test expectations; they are not administrative border evidence.

## PGMQ transaction and ordering spike

Npgmq **1.13.0** is used by Worker and this boundary spike. These opt-in tests use the
production EF model but do not wire MQTT ingestion, path assessment, or frontend
events. They create randomly named databases and drop **only those databases**
afterward. Never point them at an existing development or provider database.

From the repository root, provision a separate disposable local container:

```sh
podman build -t localhost/pulsas-pgmq-spike:pg18-pgmq1.13.1 \
  -f projects/AppHost/containers/postgres/Containerfile projects/AppHost/containers/postgres
podman run -d --name pulsas-pgmq-spike --pull=never \
  -e POSTGRES_USER=pgmq_test -e POSTGRES_HOST_AUTH_METHOD=trust \
  -p 127.0.0.1::5432 \
  --health-cmd='pg_isready -h 127.0.0.1 -U pgmq_test -d postgres' \
  --health-interval=1s --health-retries=30 \
  localhost/pulsas-pgmq-spike:pg18-pgmq1.13.1
podman wait --condition=healthy pulsas-pgmq-spike
podman port pulsas-pgmq-spike 5432
```

Use the printed port for `PULSAS_PGMQ_TEST_PORT` (tests always connect to
`127.0.0.1` as the synthetic `pgmq_test` role, without a password):

```sh
PULSAS_PGMQ_TEST_PORT=<printed-port> mise exec -- dotnet test tests/Pulsas.Worker.Tests \
  --filter 'FullyQualifiedName~PgmqIntegrationTests'
podman rm -f -v pulsas-pgmq-spike
```

The trust-authenticated container is loopback-only, disposable, and contains only
synthetic data; never reuse these authentication settings for normal development
or deployment. Remove the container and its anonymous volume even if a test fails.

The tests enable PGMQ **1.13.1** in their new databases and verify:

- Same-group FIFO and cross-group progress on separate connections, including
  an immediately expired visibility timeout and archive-before-commit.
- Queue completion and actual packet/content/reception writes share EF's
  connection/transaction and commit or roll back atomically.
- Native enums, NodaTime timestamps, signal and signature field groups survive
  a PostgreSQL round trip.

No throughput, restart recovery of a real consumer, reception deduplication,
frontend outbox, or provider deployment is established by this spike.
