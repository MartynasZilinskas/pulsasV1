# Read-only Channels workspace

Normal `/channels` uses `channel-data.ts` queries against same-origin `/graphql`.
Synthetic `channel-fixtures.ts` examples are confined to [Storybook](../../../stories/channels/);
request failures never fall back to them. The selected channel also requests best-effort
`meshChannelMessageUpserted` events on the app's shared socket. There are no sending mutations.

## GraphQL boundary

- `meshChannels`, `meshChannelById`, and `meshChannelMessageById` expose
  `MeshChannel` and `MeshChannelMessage`. Channel visibility requires `Public`
  and `Active`. Private channel names and keys are not exposed.
- History is newest-first by first retained server arrival, with ID tie-breakers;
  the view presents it chronologically and automatically loads older pages while
  preserving the reading position. `sentAt` remains a separate sender clock.
- Live messages and hearing totals merge by canonical message ID without modifying the history pages
  or cursors. Leaving or switching channels and pausing activity stop only the
  channel operation. There is no replay or catch-up; the evidence inspector still pages over HTTP.
- A message represents one encoded `packetPayload`, which has packets and their
  receptions. The Channels UI reads the direct message reception connection. It
  supplies exact `totalCount`; loaded pages never imply packet-variant
  or distinct-observer totals. Packet groups describe loaded receptions only.
- `firstPacket` is required and is the packet with the earliest retained reception
  for that payload. The timeline scope describes only that packet; the inspector
  shows scope per exact packet. Unresolved badges show only the observed scope code.
- Connections default to 20 items, cap at 100, and use opaque parent-scoped
  cursors. Empty public channels remain distinguishable from missing/private ones.

The existing payload-browser `GroupTextPayload.chatMessage` backlink to
`MeshChannelMessage` also requires the channel to be public and active.

An empty packet path differs from an unavailable path. Path prefixes and claimed
sender names are not verified node identities. Stored-message lifecycle cleanup
is deferred: reads exclude messages without retained direct reception evidence,
but do not delete orphaned stored messages.

## Local integration

The Vite development server proxies exactly `/graphql` to
`PULSAS_GATEWAY_URL` (default `http://127.0.0.1:5100`). The target must be an HTTP
loopback origin. Requests must use the configured Vite port and a loopback Host;
an Origin, when supplied, must match that authority. Gateway's development-only,
opt-in read guards remain enabled. Gateway also needs its migrated database and
`Gateway__EnableReceptionReads=true`; do not point checks at retained data without
approval. This proxy is not production deployment routing.
`aspire run` supplies the Gateway endpoint as `PULSAS_GATEWAY_URL`. Running
`npm run dev` directly in `projects/Web` does not start a backend.

Focused checks from `projects/Web`:

```sh
mise exec -- node --test tests/channel-proxy.test.mjs
mise exec -- node --test tests/channels-api.browser.mjs
mise exec -- npm run test:storybook -- stories/channels/channels.stories.tsx
```

The route suite starts only its own loopback Vite server and intercepts GraphQL
HTTP and WebSocket traffic. It does not establish live integration.
The provider-backed channel test in `Pulsas.Worker.Tests` exercises ingestion,
projection, Gateway reads, visibility, direct evidence, and paging against the
approved disposable test database.
With that separately provisioned database's port, `PULSAS_CHANNEL_WEB_SMOKE=1`
also exercises the actual browser/proxy/Gateway/database chain on port 5182; see
the [test setup](../../../../../tests/Pulsas.Worker.Tests/README.md).
