# Worker integration tests

`mise run check-dotnet` runs the offline tests. The suites below require separate
approval and disposable loopback services. Never point them at retained Aspire,
shared development, or provider databases or brokers.

## Disposable PostgreSQL

Run the local PostGIS/PGMQ image with a unique test container name, an ephemeral
loopback port, and synthetic database identity. A cold image build needs registry
and source access. The example uses trust authentication only inside this
disposable loopback setup; never reuse it for normal development or deployment.

```sh
podman build -t localhost/pulsas-pgmq-test -f projects/AppHost/containers/postgres/Containerfile projects/AppHost/containers/postgres
podman run -d --name pulsas-pgmq-test --pull=never \
  -e POSTGRES_USER=pgmq_test -e POSTGRES_HOST_AUTH_METHOD=trust \
  -p 127.0.0.1::5432 \
  --health-cmd='pg_isready -h 127.0.0.1 -U pgmq_test -d postgres' \
  --health-interval=1s --health-retries=30 localhost/pulsas-pgmq-test
podman wait --condition=healthy pulsas-pgmq-test
podman port pulsas-pgmq-test 5432
```

Run the database suites using that port. Tests create, migrate, and drop only
their own UUID-named databases or queues. Remove the named disposable container
and its anonymous volume even if a test fails.

```sh
PULSAS_PGMQ_TEST_PORT=<printed-port> dotnet test tests/Pulsas.Worker.Tests --no-restore
podman rm -f -v pulsas-pgmq-test
```

Use `--filter 'FullyQualifiedName~PathAssessmentIntegrationTests.Live_'` for the
native WebSocket cases. Set `PULSAS_CHANNEL_WEB_SMOKE=1` and filter to
`Mesh_channels_read_real_projected_messages_and_direct_receptions` to exercise
browser, Vite, Gateway and database together; this requires locked Web dependencies,
Chromium, and a free loopback port 5182. The tests own their listeners. The
intercepted browser checks do not qualify that integration.

For hop policy, set `PULSAS_PATH_WEB_SMOKE=1` with the disposable database port
and filter to `FullyQualifiedName~Flood_path_widths`. This checks the recorded
one-byte path in Web via Gateway with Chromium and system Firefox (Playwright
BiDi). It uses the same loopback port 5182; run the two smoke tests separately.

For repeater traffic, set `PULSAS_REPEATER_WEB_SMOKE=1` and filter to
`FullyQualifiedName~Repeater_traffic_uses` with the same prerequisites. This checks
all three windows and follows the scoped share into the packet browser. The
`Mesh_traffic_reads_stay` test measures all three windows on a synthetic month.

For directed neighbors and flood hop quality, set `PULSAS_EVIDENCE_WEB_SMOKE=1`
and filter to `FullyQualifiedName~Directed_evidence` with the same prerequisites.

For traffic totals, signals, distributions and filtered arrival drill-down, use
`PULSAS_TRAFFIC_WEB_SMOKE=1` with `FullyQualifiedName~Mesh_traffic_analytics`.

For observer activity, exact packet and shared payload comparisons, use
`PULSAS_OBSERVER_WEB_SMOKE=1` with `FullyQualifiedName~Observer_comparison`.

For signed and status readings, direct signal, source switching, interval statistics
and empty history, use `PULSAS_TELEMETRY_WEB_SMOKE=1` with `FullyQualifiedName~Node_telemetry`.
For scheduled deletion warnings under a controlled Gateway clock, use
`PULSAS_LIFECYCLE_WEB_SMOKE=1` with `FullyQualifiedName~Node_lifecycle_uses`.

## Path assessment summary upgrade and growth measurement

Path assessments store a directional summary instead of one support object per
historical hearing. `DatabaseSetup` converts any pending assessments before it
rebuilds resolved-hop projections: the conversion is paged, streams one page into
converted summaries, closes the reader, then replaces the page in one
transaction. Unconverted rows keep their readiness marker false; live path reads
and hop quality treat them as pending rather than as zero support, and compaction
and retention do not treat them as complete. An interrupted page rolls back, so
a retry starts at the first pending page without double counting converted rows.
A malformed legacy assessment fails the page closed with the offending reception
ID; an operator repairs the row and reruns setup. Admin restoration may decode a
compact legacy archive before rewriting. See `projects/Persistence/README.md` for
backup, irreversibility and recovery steps.

The disposable PostgreSQL suite includes a bounded regression: it compares matching
candidate/path assessment text after 64 and 512 real directional evidence
receptions and asserts that the text does not grow with support history. To
measure larger real workloads on a disposable database, opt in with a reception
target. The harness advertises a 15-hop chain, adds growing evidence, and
assesses real flood receptions; it does not fabricate copies of stored support.

```sh
PULSAS_PGMQ_TEST_PORT=<printed-port> PULSAS_PATH_GROWTH_MEASURE=100000 \
PULSAS_PATH_GROWTH_OUT=$PWD/.tmp/path-growth.txt \
dotnet test tests/Pulsas.Worker.Tests --no-restore \
  --filter 'FullyQualifiedName~Path_assessment_growth_measurement'
```

Each round reports actual assessments, per-round assessment latency and the
round's assessment JSON text bytes; the final line reports the sample size,
assessment-text distribution, total assessment text bytes and the last-round
latency. These are text bytes, not PostgreSQL storage or WAL. Use 1000, 10000 and
100000 as separate disposable runs and keep the output files as evidence.

## Neighbour and bridge benchmark

Use the disposable PostgreSQL setup above. The test starts its own Gateway.

```sh
PULSAS_PGMQ_TEST_PORT=<printed-port> PULSAS_PATH_ADJACENCY_RECEPTIONS=32000 \
PULSAS_PATH_ADJACENCY_OUT=$PWD/.tmp/adjacency.txt \
dotnet test tests/Pulsas.Worker.Tests --no-restore \
  --filter 'FullyQualifiedName~Path_evidence_adjacency_benchmark'
```

The test compares both readers before and after hourly compaction on the same
traffic. It times a rolling day and checks a whole-hour window for queries
against `resolved_hops`. `compaction` includes the existing traffic, quality
and relay work for the target hours. `linkBytes` measures the PostgreSQL link
table and its indexes, not the parent hour marker or the write-ahead log.
The cold bridge request includes polling for the first report at 100 ms intervals.

## Broker and executable

Set `PULSAS_WORKER_MQTT_ENDPOINT` to the approved disposable WebSocket broker
(`ws://127.0.0.1:<port>/mqtt`) for MQTT transport. With the disposable database
port also set, select `--filter 'FullyQualifiedName~WorkerPipelineIntegrationTests'`
for the real hosted Worker. The harness launches and stops its own Worker with
a synthetic hashtag channel, without importing operator keys or Aspire secrets.
An optional `PULSAS_PREVIOUS_WORKER_DLL` points at the built `debcc3d` Worker for
the mixed-version case. This is a local handoff probe, not production contention
or deployment qualification.

## Interpreting qualification

The network inventories and fixture signing seeds are synthetic. Fixture
hearing/forwarding order is ground truth for generating reports, not preloaded
path evidence, physical RF, or firmware timing. Test timing on a synthetic month
does not qualify production load. Before adding traffic rollups, profile the
30-day trend with higher packet cardinality and concurrent reads/writes. Preserve
window-level distinct totals; adding per-bucket distinct counts is incorrect.
Investigate per-parent SQL batch cost and path-prefix matching from real workloads
before changing typed queries or reviving persisted candidate caches. Historical
measurements, methods and test names remain in this file's Git history.
