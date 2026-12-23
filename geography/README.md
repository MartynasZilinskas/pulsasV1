# Lithuanian boundaries

The map uses [25 outlines](lithuania.geojson): Lithuania, four macroregions,
ten counties and their capitals. Select a scoped packet and choose **Fit area**.
For example, `#kun` shows Pietų Lietuva, `#ka` Kauno apskritis and `#km` Kaunas.
This is the intended forwarding area, not measured radio coverage. Border
repeaters can forward traffic beyond the outline. No mapping means no outline.

Only KUN, VNO, PLQ and SQQ classify node positions in **Nodes → All**. PostGIS
uses the advertised coordinates and the existing shared-edge tie-break. A node
outside all boundaries or without coordinates is unassigned. **Observers** uses
the MQTT declaration, even if it differs for the same key. Neither uses packet scope.

## Run and reload

The default `Lithuania` development scenario reads [catalogue.json](catalogue.json)
from the checkout. No download or Python installation is needed. After the
[usual setup](../README.md#run-locally), use this for a disposable worktree run:

```sh
aspire start --isolated --non-interactive --apphost projects/AppHost/Pulsas.AppHost.csproj -- --DisposableData=true
aspire wait web --apphost projects/AppHost/Pulsas.AppHost.csproj
aspire describe web --apphost projects/AppHost/Pulsas.AppHost.csproj
```

Open the reported Web origin. `GET /geography/areas.geojson` returns one
`application/geo+json` collection with `associations.scopes`,
`associations.territories` and territory `metadata`. The ETag covers the entire
response, including feature properties. The browser revalidates it with
`If-None-Match` and uses its cached body on `304`. No geometry goes through GraphQL.
Stop with `aspire stop --apphost projects/AppHost/Pulsas.AppHost.csproj`.
Disposable runs omit the normal named volumes; stopping discards their data.

For **retained** development data, stop the stack, edit the catalogue, then
restart normally. DatabaseSetup migrates first and imports before Worker and
Gateway start. For a separate, already migrated installation:

1. Stop Gateway and Worker. Stage one immutable catalogue directory for all
   three processes. Set `GeographyCatalogue` to its absolute `catalogue.json`
   path. Supply the existing `ConnectionStrings__pulsas` through normal secure
   configuration. Never put credentials in the public catalogue.
2. From the repository root, run `dotnet run --project projects/DatabaseSetup`
   for initial setup, or `dotnet run --project projects/DatabaseSetup -- --ReloadGeography=true`
   to import only, without migrations or backfills. Run one writer at a time.
   Validation precedes writes. One transaction preserves IDs and reception
   history and updates existing node assignments without replaying adverts.
   A repeat import reports zero changed territories. A failed import leaves the
   previous catalogue in the database; restore the previous files before restart.
3. After success, start Worker and Gateway on the same files. If startup fails,
   keep Gateway offline and fix startup or reimport the previous version before
   switching files back. There is no file watcher or public write endpoint.
   An open, connected Web app checks once a minute and reloads the registry and
   filter data on an ETag change. Reload the tab if the Web origin changed.

## Catalogue format

- `files` lists public GeoJSON FeatureCollections. The optional territory field
  `border_file` also contributes a file. Absolute paths are accepted; relative
  paths resolve beside the catalogue, not beside the running executable. A
  shared file is loaded once. Do not mix in Worker secret configuration.
- Each feature has a unique string `id`, a valid WGS84 Polygon or MultiPolygon
  in `[longitude, latitude]` order, and `properties` with a `name`, `level` and
  `parent` (another ID or `null`). All properties are public. Parents can be
  in another file. Nested geographic areas may overlap.
- `territories` maps stable codes to `name`, two uppercase letters in `country`,
  and `geoJsonAreaId`. Only assigned territory interiors must not overlap.
  Set `geoJsonAreaId` to `null` to remove a boundary but keep its code available
  for MQTT and history. Omission of an existing code is rejected; do not rename
  or recycle a code. The loader never deletes a territory.
- `scopes` maps public names to `geoJsonAreaId`, independently of territories.
  For instance, adding `"#pq": {"geoJsonAreaId":"LT"}` would reuse Lithuania's
  outline. `#eu` is not mapped. Group membership and connectivity are not
  inferred from the hierarchy.

## Sources and regeneration

Adapted from Registrų centras, Lithuanian Address Register,
[counties](https://data.gov.lt/datasets/1344/) and
[settlements](https://data.gov.lt/datasets/1347/), releases dated 2026-12-01,
[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The macroregions follow
the [Lithuanian network conventions](https://atvirastinklas.lt/zinynas/tinklo-regionai).
The outlines are guidance, not survey data.

From the repository root with Python 3.13, Shapely 2.1.2 and pyproj 3.8.0:

```sh
mkdir -p .tmp/geo
curl -fL https://data.gov.lt/datasets/1344/distribution/9362/download/ -o .tmp/geo/counties.geojson
curl -fL https://data.gov.lt/datasets/1347/distribution/9368/download/ -o .tmp/geo/settlements.geojson
python tools/prepare_lithuania.py .tmp/geo geography/lithuania.geojson
```

The links can change. For an exact rebuild use the archived originals under
the same filenames. The 2026-12-23 backup contains these three files:

| File | Bytes | SHA-256 |
| --- | ---: | --- |
| counties.geojson | 9,590,360 | `63df82e2f97f9f9a5f39200aa78bc939a9a13cefd85ac5317781fa0cf16fd456` |
| settlements.geojson | 190,786,466 | `da9cff65588b642dc11d9c3105418c4483672c8e2e4f2a6442701705130a2a4f` |
| lithuania.geojson | 254,174 | `ba5668f2f4766233edb4352f6f59b4973f8125114f721d0651411a2d125bd92d` |

The same 25 features before simplification and rounding took 24,099,074 bytes
in compact WGS84 JSON. The optimized file takes 69,705 bytes with `gzip -nc`.
The script selects registry IDs, simplifies county coverage together at 300 m
in EPSG:3346, dissolves internal edges and simplifies settlement limits at 35 m.
It converts to WGS84, rounds coordinates and clips Klaipėda to the simplified
coast. It checks validity, parent containment, gap-free coverage, both Vilnius
parts and the hole in Panevėžys. City coordinates retain extra decimals to keep
the register's tiny second Vilnius polygon valid.
