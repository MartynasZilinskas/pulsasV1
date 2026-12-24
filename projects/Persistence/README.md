# Persistence operations

## Schema and cutovers

Use the existing DatabaseSetup resource to migrate the retained development
database. Keep its credentials and volume paired. Do not use `EnsureCreated` or
reset the volume to update the schema. `TrackingDbContextFactory` is for design
time, not for connecting to that database. Inspect generated migrations first:

```sh
dotnet ef migrations add <Name> --project projects/Persistence --output-dir src/Migrations --namespace Pulsas.Persistence.Migrations
dotnet ef migrations has-pending-model-changes --project projects/Persistence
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
- `ResolvedHops`: stop older Worker writers before running DatabaseSetup. It
  indexes previously saved selections in transactions of up to 100 assessments.
  Re-run setup after an interruption; completed pages are skipped. To explicitly
  rebuild the lookup from retained assessments run DatabaseSetup with
  `--RebuildResolvedHops=true`. This does not reassess packets, rematch deleted
  nodes or change the original evidence. A missing assessment is not a zero-hop
  result. Readers apply the active prefix minimum to the index.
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
