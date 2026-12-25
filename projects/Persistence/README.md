# Persistence operations

## Schema and cutovers

`CompactReceptionPaths` requires a fresh database. DatabaseSetup refuses an
existing pre-cutover schema. Do not bypass it with `dotnet ef database update`:
that drops the old path tables without converting historical assessments.
Keep the old database separately if you need its history.

For subsequent migrations, use DatabaseSetup. Keep credentials and volume
paired. Do not use `EnsureCreated` or reset the volume to update the schema.
`TrackingDbContextFactory` is for design
time, not for connecting to that database. Inspect generated migrations first:

```sh
dotnet ef migrations add <Name> --project projects/Persistence --context TrackingDbContext --output-dir src/Migrations --namespace Pulsas.Persistence.Migrations
dotnet ef migrations has-pending-model-changes --project projects/Persistence --context TrackingDbContext
```

- `DurableReportQueues` deliberately refuses to drop accepted work on downgrade.
  Drain and explicitly retire queues before rollback.
- Downgrading `ReceptionIdentityAndRegionIdentifiers` loses captured identity and
  report timestamp evidence. It can fail on region IDs the old schema rejects.
  Legacy receptions without captured identity cannot safely be backfilled.
- `ReceptionPathAssessments` is forward-only for evidence: old receptions are
  not backfilled. A snapshot represents processing-time knowledge, not historical
  replay. Don't infer a route from coordinates, unverified associations, or an
  absent assessment.
- The packet stores prefix width and ordered prefixes. Each reception records
  its own decisions, candidate identities, original uniqueness and directed
  support counts. The Worker writes the assessment and `resolved_hops` index
  together. Only explicitly selected strong candidates receive forwarding
  credit. Readers apply the current minimum width using the packet.
- To repair the index, run DatabaseSetup with `--RebuildResolvedHops=true`.
  It reads retained assessments in batches of 100 without matching against
  today's catalogue. Normal startup does not rebuild the index. A missing
  assessment is not a zero-hop result.

  The Worker retries previously failed closed hours at startup and hourly.
  Verify that the affected hours have complete coverage, not just an old totals
  row. Check pending delivery and missing assessments if they still fail. Never
  mark a failed hour complete by hand or rebuild a pruned hour from partial data.
- `DeviceMeasurements` starts empty. Migrate before starting the new Worker.
  Previously interpreted payloads and the observer's last uptime are not a
  measurement history. Downgrading drops all detailed device measurements.
- For `LinkChatMessagesToSinglePayloads`, back up first, stop old Worker writers,
  migrate, and start matched Worker and Gateway versions. The old message ID stays
  on the earliest retained payload (lowest payload ID without receptions).
  The migration cannot recover links discarded by `StorePacketContentResults`.
  Downgrade would merge distinct messages and is unsupported.

`transport_scopes.Shape` describes intended coverage, not reception location or
radio routing. ADVERT metadata is a claim: an omitted location preserves the
stored value, while explicit `(0,0)` clears it; `(0,0)` is otherwise a valid
geographic coordinate. GroupText sender names and `SentAt` are unverified claims,
not authenticated nodes or radio-hearing timestamps.

## Hourly traffic history

Run DatabaseSetup through `HourlyLinkDetail` before starting the updated
Worker and Gateway. The Worker fills in missing path quality and link detail after
processing newly closed hours. It skips pruned hours, hours outside the detail
window and hours recorded under a different prefix policy. This backfill leaves
published totals and relay credit unchanged. Until it finishes, the Gateway can
read retained receptions. Configure `Retention:Detail`
(default `30.00:00:00`) and `Retention:Total` (default `730.00:00:00`) on the
AppHost or identically on Worker and Gateway. Use positive invariant `[days.]hh:mm:ss` durations. Total age
includes the detail period, not two more years after it. The Worker checks for
unfinished UTC hours at startup and on the hour. A whole hour expires once its
end is at or before the total-age cutoff.

`traffic_hours` contains network counts, signal ranges and path quality by
width, with no identity, region, scope, prefix or packet keys. Identifiable
observer and relay results live separately and cascade on identity removal.
Relay shares use distinct credited non-advert flood payloads divided by all
distinct non-advert flood payloads in the hour, including unattributed traffic.
Do not sum distinct counts or average shares across hours. Missing hours do not
prove silence. Even completed hours cannot establish coverage outside Pulsas.

Path Quality can add hop counts across complete UTC hours. The Worker records
counts by region and prefix width for each observer. It also records ambiguous
prefixes and the distinct candidate IDs that the assessments reported. The
Gateway merges these results with retained receptions for partial or unfinished
hours. It still reads the current repeater catalogue for possible collisions.
The region and observer lists describe the whole window, even when a filter
limits the counts.

This shortcut does not extend the detail retention window. The Gateway ignores
hourly path detail after pruning starts, when the configured minimum prefix
width differs, or when the hour lacks the required data. In those cases it
reads the retained receptions. The first pruning transaction clears the hourly
path detail for all observers in that hour. The anonymous totals remain subject
to `Retention:Total`.

Neighbour lists and bridge calculations share `link_traffic_hours`. Direct
adverts keep the listening observer and separate signal sums and sample counts.
First hops keep the prefix so the Gateway can check whether it still identifies
one repeater. Consecutive hops use the strong selections saved for the reception.
The Gateway never resolves those hops again against a newer catalogue.
It uses relay credit for bridge eligibility even when a hop has no adjacent link.

The Worker sets `LinksCompletedAt` even for an hour with no links. The Gateway
uses only whole, complete hours with that marker and a matching prefix policy.
It reads retained receptions for the rest of the window. The first prune clears
the marker and deletes the link rows. Deploy the matching Web client with the
Gateway. `MeshNeighbourLink` now exposes `activeHours` and `activeDays` in UTC
instead of `payloadCount` and `observerCount`.

`TrafficCoverage.Complete` checks both the saved hour and the absence of
uncompacted arrivals. A late reception starts unmarked. Linked receptions need
an assessment or a per-reception terminal advert rejection. Historical
missing assessments and legacy rejections without terminal evidence keep their
hours ineligible for cleanup. Investigate pending work rather than setting flags
by hand. Correct retained reports and call `TrafficCoverage.InvalidateAsync` in
one transaction; the next run replaces the hour from detail. Hop rebuilds also
invalidate their affected receptions. Failed replacements roll back together
with the markers. Hourly summaries are not a substitute for source evidence.

## Experimental bridge estimates

Apply `BridgeRevision` before starting the matching Gateway, Worker and
operator tools. The Gateway starts a background calculation on first demand
for each rolling 24-hour, 7-day or 30-day window, clipped to retained detail.
It refreshes every 20 minutes. Only per-repeater results and calculation
metadata are cached in memory. Policy, hop correction and deletion transactions
advance a database revision so a subsequent lookup cannot reuse an affected
snapshot. A cold `meshNodeBridge` report is pending; a calculated report with
no impact means no eligible repeater evidence, not zero importance.

The model counts each supported directed link once. It uses admitted direct
adverts, unique first-hop prefixes and consecutive selected hops, never an
unknown intermediate. Only repeaters may be transit vertices. Stale nodes
need resolved forwarding in the window; observer exemptions match lifecycle
rules. Betweenness splits credit among shortest paths and normalizes by all
ordered pairs of other vertices, including unreachable pairs. A supported
vertex in a two-node graph scores zero. Removing the repeater can leave a
pair unreachable or require a longer path. Equal-length alternatives do
neither. These are structural estimates, not measured traffic or radio reach.

## Identity policy and corrections

Stop old writers and apply `IdentityPolicy` before using the matching Worker,
Gateway and DatabaseSetup. Use a trusted operator environment with the intended
`ConnectionStrings__pulsas` and the **same** `Paths__MinimumHopPrefixBytes`,
`Retention__Detail` and `Retention__Total` as the services. The `identity`
subcommand runs neither migrations nor fixture imports. It defaults to a
read-only preview. Verify authority, database, full 64-hex public key and
affected records before repeating the command with `--confirm` and that same
lowercase key. Omit confirmation to cancel. Never use a prefix or name.

```sh
dotnet run --project projects/DatabaseSetup -- identity exclude "$key"
dotnet run --project projects/DatabaseSetup -- identity exclude "$key" --confirm "$key"
dotnet run --project projects/DatabaseSetup -- identity removeSample "$key" "$measurement_id"
dotnet run --project projects/DatabaseSetup -- identity invalidateHop "$key" "$reception_id" 0
dotnet run --project projects/DatabaseSetup -- identity recalculate "$key"
```

`exclude` keeps evidence and ingestion but suppresses statistical and topology
participation as observer, verified advertiser, reporter, target or selected
relay. `include` reverses it. `block` also stops new observer reports, signed
adverts and discovery, including queued replays. `unblock` removes only the
block. A separate exclusion remains until `include`. Neither action deletes
old evidence. A reception already captured when content processing encounters
a block is terminally suppressed, not a signature failure. Discarded reports
are not reconstructed on reversal. Shared prefixes remain collision candidates.

`removeSample` requires the target key and the exact device measurement UUID.
It erases the value, retaining a removed marker for replay protection, and
refreshes cached uptime when needed. Telemetry statistics and counter intervals
are calculated from the remaining readings on read. `invalidateHop` requires
the selected key, reception UUID and zero-based position. Only that selection
is cleared, including on index rebuild. No other candidate is promoted. These
corrections are not undone by `include` or `unblock`.

The report shows pre-change counts and policy, proposed effects and completion
counts. Policy and traffic invalidation commit together **before** rebuilding
completed hours. On interruption, preview again and use `recalculate` with
confirmation to retry. The Worker also retries incomplete hours. `PrunedHours`
is database-wide: once any of an hour's inputs are gone, exact replacement
is unsafe. Neither expired inputs nor their attribution can be recovered from
anonymous totals. Do not downgrade after moderation: that drops policy and
suppression markers.

## Packet retention

Gateway history and statistics use server arrival at or after `now − Detail`,
even before cleanup. The Worker runs cleanup after startup compaction and once
per UTC day in transactions of up to 100 receptions. It reports the remaining
backlog and retries failed runs at the next hourly tick. Within total retention,
the complete aggregate must exist. Even beyond total age, each hearing must
have been successfully processed and compacted. Overdue hours can still be
compacted, but their out-of-date totals are discarded in the same transaction.

The first deletion permanently marks the UTC hour in `traffic_pruning_hours`.
This timestamp alone cannot reconstruct traffic. After pruning, late arrivals
or invalidation block further pruning of that hour and produce a warning:
do not replace totals with the remaining subset or treat them as complete.
Investigate this backlog before retrying cleanup.
Extending the configured window cannot recover deleted data. Do not downgrade
across `PacketRetention` after pruning: it would lose the pruning record.

The latest accepted advert stays linked to its node, regardless of age, without
keeping expired duplicates or their path assessments. Replacement releases this
exception on the next cleanup. The job never removes registry entries, messages
or measurements. It keeps content needed for measurement provenance and channel
deduplication. Channel history requires retained packet evidence: a message with
no remaining reception is absent from the feed, but a new hearing of that same
payload links to the original message. Queue archives have separate limits.

## Advert age and expiry dates

`meshNodes`, `meshNodeById` and `meshNodeChanged` expose `lifecycle` from the
last accepted signed advert timestamp. A newer accepted timestamp advances the
schedule even if the name, location and path width are unchanged. Receptions,
telemetry and forwarding do not refresh it. Stale describes advert age, not
confirmed downtime. An observer identity (even with another role), unknown role
or missing timestamp has no automatic schedule.

Configure the Gateway and Worker identically, or use AppHost, with `NodeLifecycle:<role>:<field>` using
invariant `[days.]hh:mm:ss` durations, e.g. `NodeLifecycle__Sensor__StaleAfter=3.00:00:00`.
`Repeater`, `RoomServer` and `Sensor` independently default to `StaleAfter`
50 hours and `PendingAfter` 30 days. `Companion` (client) defaults to 30 and
90 days. Both are measured from the advert. `GracePeriod` defaults to 14 days
from pending. Each threshold is inclusive. Durations must be positive, stale
must precede pending and the deletion date must be representable. A due date
alone neither removes a node nor excludes it from path evidence. When backup
handling is confirmed, the Worker checks on startup and daily after packet
cleanup. It rechecks the ID, role, signed timestamp, current deadline and
observer exemption under the same exclusive transaction as removal. Pending
reports defer expiry. Expiration never creates a block.

## Verified removal requests

Verify the requester's authority and the **full** public key outside the CLI.
Use the identity command prerequisites above with matching service versions and
the standard migrated queues only. Preview is read-only. Check the database,
operation, affected counts and existing restrictions. Pass the resulting
`Preview` digest, **not the key**, to confirm that plan. A change of operation
or evidence can require a new preview. Stop on any blocker. Omit confirmation
to cancel. Use the same preview/confirmation sequence for `delete-and-block`.

`IdentifiedHours` counts affected observer, relay and telemetry summary rows
plus one per UTC hour with links naming the node or listener. The same hour can
contribute to several of these counts.

```sh
dotnet run --project projects/DatabaseSetup -- identity delete "$key"
dotnet run --project projects/DatabaseSetup -- identity delete "$key" --confirm "$preview"
dotnet run --project projects/DatabaseSetup -- identity delete-and-block "$key"
```

Removal is **disabled by default** for both commands and expiry. Set
`Deletion__BackupHandling` only after the responsible operator verifies
`NoCopies` (no external copies) or `ManagedExpiryAndRestore` (documented
expiry deadlines for backups, replicas, exports, logs and retained broker
data, with a controlled deletion record and restore procedure). Before
connecting a restored database to readers or writers, reapply removals and
blocks in isolation and verify the outcome; do not restore old queues into a
running service. This setting attests to external controls; it does not purge
backups. If controls are unknown, leave it unset and report the constraint.
Never certify erasure while identifiable copies remain.

Manual requests bypass age and observer exemptions. Plain deletion permits
rediscovery unless a prior block remains. Delete-and-block retains the key
and suppression flag, not the profile. The transaction removes identifying
adverts (including protected variants), discovery responses with full keys,
anonymous requests carrying the key, observer receptions, linked delivery
work, archives, quarantine, target readings and identity-specific summaries.
Independent readings lose the reporter reference; shared packets, unrelated
hearings and anonymous prefixes survive. A name or prefix alone cannot
establish identity. Review ambiguous mentions, opaque data, external stores
and any nonstandard queues separately. Do not bypass a shared-data refusal.
Use a maintenance window: snapshot and queue inspection can delay delivery.

Path support is counted by direction and basis, not by source ID. Deletion
removes the identity and conservatively drops affected support counts, including
links inferred from a retained advert heard by the deleted reporter. This can
remove credit even if another observation also supported the same link. It never
promotes a different candidate. After observations expire, the summary cannot
reconstruct which reporters contributed to a forwarded link.

After commit, closed unpruned hours are rebuilt from remaining evidence;
unfinished hours are retried by the Worker. Pruned anonymous totals cannot be
corrected from partial detail. If interrupted, preview again to determine
whether the transaction committed and check Worker compaction diagnostics.

## Passive device measurements

`device_measurements` stores a row per reported metric, not per reception.
`DeviceMetric.Definition()` specifies units and semantics. Times are UTC:
`SampledAt` is the claimed status or signed advert time, not proof of clock
accuracy. `ArrivedAt` is the server arrival of the accepted report. Use sample
time for order, then arrival and ID for ties. A heartbeat without a metric does
not refresh it. Late values remain history. Compare sources separately.

- `ObserverStatus`: full topic key matching `origin_id`, not authentication.
  Target and reporter are the same node. The first valid value per metric and
  timestamp wins, regardless of broker. `stats` takes precedence over top-level
  fields. `battery_mv` and `supply_mv` convert to volts; `battery_percent`,
  `charging` (boolean or 0/1) and `temperature_c` are optional explicit values.
  Never estimate charge from voltage. `uptime_secs` is device uptime, not time
  online. `noise_floor`, `queue_len`, `errors` (flags), `recv_errors`,
  `tx_air_secs`, `rx_air_secs`, `packets_sent`/`sent`, `packets_recv`/`recv`,
  `direct_tx`, `direct_rx`, `flood_tx`, `flood_rx` follow the
  [MeshCore stats units](https://docs.meshcore.io/stats_binary_frames/).
  These are device reports, not observed traffic. The generator's status
  currently supplies uptime only.
- `SignedSensorAdvert`: verified role 4 with a UTF-8 name, NUL and exactly four
  bytes per the [CoreScope sensor decoder](https://github.com/Kpa-clawbot/CoreScope/blob/660cbbf5ff22177dd37b81de227a04f1977655f1/cmd/ingestor/decoder.go):
  unsigned little-endian 1–10000 mV (zero is unavailable in this format), then
  signed little-endian hundredths of °C (−50 to 100 °C). The signer is the
  target. The first accepted report supplies arrival and, if associated, the
  reporting node. Other hearings of the same content do not multiply samples.
  Normal adverts and reserved features supply no such values. Anonymous
  `Sensors` group datagrams have neither a device identity nor sample time;
  they stay opaque. No request/reply polling or third-party feeds are used.

RSSI and SNR stay on receptions with their receiving observers. Only use
supported transmitter evidence (e.g. a direct verified advert), never assign
the final signal to the advertiser across relays or to each hop.

`meshNodeTelemetry` orders dated readings by sample time, arrival, then ID.
It shows each source's last value before the upper bound even when the selected
period is empty. The most recent sample wins across sources; a signed advert
wins a tie. Direct signal uses server arrival and the receiving observer, never
the advert timestamp. Unknown timestamps cannot establish timed device readings.

Gauge averages weight individual samples. Changes belong to the later endpoint:
the first interval may start before the window, and missing fields leave the
previous endpoint intact. Coverage sums the full elapsed seconds of valid pairs;
it does not establish uninterrupted observation. A counter drop, observed uptime
reset, nonpositive interval or airtime increase greater than elapsed seconds
invalidates that pair. The next comparison uses the new baseline. TX and RX
utilization are separate percentages of covered time. No valid pair means no
change estimate, not zero. Device counts do not measure observed forwarding.

## Hourly device history

Stop old writers and apply `HourlyTelemetry` before starting the matching
Worker, Gateway and identity commands. The Worker uses the same `Retention:Detail`
and `Retention:Total` durations as traffic (30 and 730 days by default). At
startup and hourly, it groups completed UTC **sample** hours by target, metric,
source and reporter. A late reading or correction invalidates that target's
affected hour and later comparisons, including sparse counters. The Worker
replaces these groups and marks their inputs in one transaction per target.
The target lock excludes concurrent writes only for that device. A failed
transaction keeps the inputs and is logged for hourly retry.

Daily cleanup removes only fully covered whole hours whose end has reached
the detail cutoff. `telemetry_boundaries` records the resulting exclusive
boundary per target, independent of aggregate expiry. Undated readings and
arrivals behind a pruned boundary are held outside statistics and reported as
pending: a replay and a new reading cannot always be distinguished or merged
exactly after pruning. Do not clear the boundary or mark these rows processed
by hand. `removeSample` can correct retained detail, not reconstruct pruned
samples. Removed status markers keep no value; on cleanup a corrected signed
advert retains only its target and payload hash for replay protection.

Read `EligibleTelemetryHours` rather than the unfiltered storage table.
Exclusions apply to both target and reporter. Deleting a target removes its
history and markers; deleting a reporter detaches that attribution without
losing another device's readings. Groups without a reporter may therefore
have several independent contributions. Combine gauges by total sum divided
by total sample count, never by averaging averages. Use only valid increments
and their measured seconds for counters. The hourly records expire when
their end reaches the total cutoff, not a second retention period after cleanup.

The same 24-hour, 7-day and 30-day views use detail where available and
hourly groups only before the pruning boundary. A group must fit entirely
inside the selected range to count toward its summary, and entirely inside a
chart bucket to count there. Totals can thus include samples that cannot be
placed on a finer chart. No partial-hour values are interpolated. Signal
history continues to use retained receptions, not device sample rows.

## Region edits and repair

The PostGIS triggers own the derived node region. Do not set it directly. Reload
previously tracked nodes after a region change; the triggers may have updated them.
Write at `READ COMMITTED` and keep transactions short. When editing both regions
and nodes in one transaction, take the exclusive geography advisory lock before
either operation. Retry deadlocks from the beginning of the transaction.

For an explicitly authorized reconcile:

```sql
BEGIN;
SELECT pg_advisory_xact_lock(1347767379, 1);
CALL public.rebuild_node_location_regions();
COMMIT;
```

Preserve the deferred node region foreign key in replacement migrations; don't
force it immediate during deletion. Other historical references can still block
deletion. Import valid SRID 4326 MultiPolygons that do not overlap; a shared edge
is allowed. `ST_Multi(ST_GeomFromGeoJSON(...))` accepts a geometry object, not a
FeatureCollection. GeoJSON coordinates are `[longitude, latitude]`. DatabaseSetup
imports the [geography catalogue](../../geography/README.md) when configured.
[`examples/geography-demo.sql`](examples/geography-demo.sql)
is opt-in synthetic data and does not run on startup. See the [disposable Worker
test setup](../../tests/Pulsas.Worker.Tests/README.md) for PostGIS qualification.
