# Packet processing

Ingestion validates observer reports, captures outer-frame and reception evidence,
and hands off content work. The asynchronous Worker interprets payloads, including
shallow and opaque types, and reuses committed results for identical encoded content.
Core owns packet interpretation, ingestion, ADVERT node projection, chat projection,
channel reconciliation, and path-assessment policy. Worker durably queues reports
and invokes those operations inside its delivery and startup transactions.

| Project | Responsibility |
| --- | --- |
| Contracts | Shared data and operation interfaces |
| Core | Packet processing operations and reads for receptions, packets and payloads, traffic, chat, and the node registry |
| [Persistence](../Persistence/) | EF Core context, storage models, mappings, and migrations |
| GraphQL | Queries and live subscriptions over stored results; no packet or payload wire decoding |

Worker owns MQTT input, configuration loading, queue ordering, transactions,
retries, and archival. It passes the same validated channel snapshot to both chat
managers and commits catalogue reconciliation before starting queue consumers.
Gateway hosts GraphQL. The Worker publishes committed reception, channel-message,
and node identifiers to PostgreSQL for Gateway subscriptions.

The content queue groups work by payload type, version and digest. Content facts,
derived writes and archival commit together. Malformed or invalid ADVERT payloads
retain the finished interpretation with quarantine evidence and source archival,
without admitting node or path evidence. Transient failures roll back the work and
retain the capture for bounded retry. Shared ADVERT verdicts authenticate only the
signed payload; node metadata and path-evidence admission remain per reception.

Gateway wires the read managers from `Core/src/Paths` to the interfaces in
`Contracts/src/Paths`. The managers query `TrackingDbContext` directly; GraphQL
depends on the contracts, while Persistence owns the EF model and provider mappings.

## Reception path assessment

`Contracts/Paths` owns `IPathAssessmentManager` and immutable assessment records.
`Core/Paths/PathAssessmentManager` owns prefix matching, directed neighbour
support, reasons, confidence and selection,
as well as unsupported-path and evidence-admission policy.

The manager uses `Persistence/TrackingDbContext` directly through EF Core for shared
trie rows, neighbour observations and immutable JSONB reception snapshots.
Supported paths with hops read the catalogue and eligible independent observations
in one statement, memoize prefix matches for that assessment, and index resolved
observations by directed endpoints. Unsupported
and empty paths skip that read. There is no additional store/repository layer.
Worker supplies the existing context and transaction, retaining grouped ordering,
rollback, retries and archival.

Assessment saving stages any qualifying ADVERT observation (including an empty flood)
and the snapshot, then saves once. EF update failures from that save
return the `AssessReceptionError.SaveFailed` union case with the original cause;
cancellation and unexpected exceptions propagate. Delivery maps save failure to a
safe reason and retains its existing bounded retry and rollback policy, without
logging the exception's message.
