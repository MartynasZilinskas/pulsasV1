# Read-only Channels workspace

Normal `/channels` uses `channel-data.ts` queries against same-origin `/graphql`.
Synthetic `channel-fixtures.ts` examples are confined to [Storybook](../../../stories/channels/);
request failures never fall back to them. There are no sending mutations or
subscriptions.

## GraphQL boundary

- `meshChannels`, `meshChannelById`, and `meshChannelMessageById` expose
  `MeshChannel` and `MeshChannelMessage`. Channel visibility requires `Public`,
  independently of `Active`. Private channel names and keys are not exposed.
- History is newest-first by first retained server arrival, with ID tie-breakers;
  the view presents it chronologically and automatically loads older pages while
  preserving the reading position. `sentAt` remains a separate sender clock.
- Evidence follows message → directly linked receptions → packet. The reception
  connection supplies exact `totalCount`; loaded pages never imply packet-variant
  or distinct-observer totals. Packet groups describe loaded receptions only.
- `firstPacket` is required and is the directly linked packet with the earliest
  retained reception. Shared-payload siblings do not expand message evidence.
- Connections default to 20 items, cap at 100, and use opaque parent-scoped
  cursors. Empty public channels remain distinguishable from missing/private ones.

The existing payload-browser `GroupTextPayload.chatMessage` backlink retains its
Public **and Active** visibility join, intentionally unchanged. Its target is now
`MeshChannelMessage`; this exception does not constrain the new channel queries.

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
When reception reads are enabled in Aspire, AppHost supplies the Gateway endpoint
as `PULSAS_GATEWAY_URL`; showcase-only mode does not start a backend.

Focused checks from `projects/Web`:

```sh
mise exec -- node --test tests/channel-proxy.test.mjs
PULSAS_WEB_TEST_PORT=5179 mise exec -- node --test tests/channels-api.browser.mjs
mise exec -- npm run test:storybook -- stories/channels/channels.stories.tsx
```

The route suite intercepts GraphQL and does not establish live integration.
The provider-backed channel test in `Pulsas.Worker.Tests` exercises ingestion,
projection, Gateway reads, visibility, direct evidence, and paging against the
approved disposable test database.
With that separately provisioned database's port, `PULSAS_CHANNEL_WEB_SMOKE=1`
also exercises the actual browser/proxy/Gateway/database chain on port 5182; see
the [test setup](../../../../../tests/Pulsas.Worker.Tests/README.md).
