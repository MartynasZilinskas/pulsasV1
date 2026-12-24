# Worker configuration

Set `PULSAS_SECRETS_PATH` to one JSON file or a directory's immediate `*.json`
files. Restart to apply changes. `chat.json` is shipped in Worker build/publish
output. The Aspire development fixture loads it automatically and adds the
synthetic `#pulsas-lab` channel only when no `chat` section is declared. An explicit `chat` section, even
an empty one, keeps the existing Aspire `#test` fixture but suppresses the other
defaults. The fixture also recognizes `#eu` and `#lab` alongside the public
geography scopes. YAML is not supported.
Use absolute paths where possible; relative paths resolve from the process's
working directory. Keep secrets out of source control and command-line arguments.

```sh
PULSAS_SECRETS_PATH="$PWD/configuration/chat.json" mise exec -- dotnet run --project projects/Worker.ApiService
```

```json
{
  "chat": {
    "standard_public": true,
    "hashtags": ["test", "#emergency"],
    "explicit_key_revision": "1",
    "explicit": {
      "team": {"name": "Team", "key": "<Base64 secret>", "public": false}
    }
  },
  "scopes": [
    {"name": "eu"},
    {"name": "$team", "key": "<Base64 16-byte secret>"}
  ],
  "regions": {
    "east": {
      "name": "Rytų Lietuva", "country": "LT",
      "center": [55.03610755, 25.6102797],
      "border_file": "/etc/pulsas/borders/east.geojson"
    }
  },
  "region_groups": {
    "lithuania": {"name": "Lietuva", "regions": ["east"], "center": [55.2, 23.75], "zoom": 6}
  },
  "default_view": {"region_group": "lithuania"}
}
```

- Standard public defaults off; inclusion enables other channels. Publication
  defaults true; explicit-key entries may override it. Explicit map keys are stable
  channel identities, not wire hashes. Keys contain 16 or 32 bytes; keep them secret.
- `explicit_key_revision` is an optional non-secret marker for caching failed or
  ambiguous GroupText matches when explicit keys are enabled. Keep it stable
  across unchanged restarts and replace it whenever any explicit key changes.
  Without it, new receptions reconsider explicit-key misses rather than risking a
  stale miss. Standard public and hashtag catalogs need no marker. Successful
  associations are retained regardless of the marker.
- Public chat/scope names accept one optional `#`, normalized before duplicate
  checks and key derivation. Case/spelling are preserved; no trimming. `$` scopes
  retain their names and require 16-byte keys. Routing is not geography.
- Regions use operator-defined IDs, not enforced IATA codes. Country is a two-letter
  uppercase code; centers are `[latitude, longitude]`. Regions can stand alone or
  belong to multiple groups. Region/group zoom is optional and nonnegative.
- `default_view` must reference exactly one `region` or `region_group`. Omit it for
  an all-regions overview. No frontend/API delivery is wired yet.

Each top-level section may belong to only one selected file. Worker treats
`chat.hashtags`, `chat.explicit`, `scopes`, `regions`, `region_groups`, and
`default_view` as complete declarations: a later file/in-memory provider replaces
the earlier catalogue. Omission inherits; empty arrays/maps or null clear a
catalogue (an empty default view is invalid). Environment variables and CLI patch
individual fields afterward, with CLI last. For example,
`chat__explicit__team__public=false` overrides publication without replacing keys.
Do not use environment/CLI array overrides to remove entries. Map keys follow
.NET configuration's case-insensitive, colon-delimited key semantics.

Old `Chat:Channels` and `Transport:Scopes` formats fail startup with a migration
error. Unknown fields within the owned sections are rejected.

`ReportDelivery__ContentConcurrency` controls the upper bound per Worker, not
throughput or serialization. Grouped-head claims cannot serialize work whose
producers commit out of order. Follow [rolling Worker upgrades](../README.md#rolling-worker-upgrades)
when changing a shared startup snapshot.

The Worker retains `regions.*.border_file` as supplied. It does not import
geometry from a secret file. Use the separate [public geography catalogue](../geography/README.md)
for DatabaseSetup, Gateway and Worker. In that catalogue, relative paths resolve
from the catalogue directory. Its public scope names supplement the Worker's
configured transport scopes. An MQTT topic segment has stricter limits than a
stored region ID.
