const id = (number) => `feb10000-0000-4000-8000-${String(number).padStart(12, "0")}`;
const prefixes = ["2c", "b4", "e7"];
const candidate = (prefix, ordinal, selected) => ({
    nodeId: id(1000 + ordinal),
    publicKey: prefix + String(ordinal).repeat(62),
    confidence: selected ? "STRONG" : "WEAK",
    selected,
    reasons: selected ? ["PREFIX_MATCH", "NEIGHBOUR_SUPPORT"] : ["PREFIX_MATCH"],
    supportCount: selected ? 3 : 0,
});

export const mapReceptions = Array.from({ length: 64 }, (_, index) => {
    const packetNumber = index === 3 ? 2 : index;
    return {
        __typename: "MeshPacketReception",
        id: id(index),
        arrivedAt: new Date(Date.UTC(2026, 10, 20, 14, 0, 0) - index * 1000).toISOString(),
        observer: { id: id(500 + index), name: `Observer ${index}`, publicKey: "ca00" },
        region: { code: "KUN" },
        broker: { name: "Local test broker" },
        heardAt: null,
        rssi: index === 7 ? null : -90,
        snr: index === 7 ? null : 2,
        packet:
            index === 5
                ? { __typename: "MeshPacketDecodeError", message: "Packet decode failed" }
                : {
                      __typename: "MeshPacket",
                      id: id(100 + packetNumber),
                      shortHash: packetNumber.toString(16).padStart(6, "0").toUpperCase(),
                      routeType:
                          index === 0 ? "TRANSPORT_DIRECT" : index === 8 ? "DIRECT" : "FLOOD",
                      pathPrefixWidth: "ONE_BYTE",
                      pathHops:
                          index === 7
                              ? null
                              : index === 6
                                ? []
                                : prefixes.map((prefix) => ({ prefix })),
                      payload:
                          index === 1
                              ? { __typename: "TracePayload", type: 9, tag: 1, flags: 0 }
                              : {
                                    __typename: "TextPayload",
                                    type: 2,
                                    sourceHash: "aa",
                                    destinationHash: "bb",
                                },
                  },
        pathAssessment:
            index === 5 || index === 7
                ? null
                : {
                      assessedAt: "2026-11-20T14:00:00Z",
                      pathKind:
                          index === 1
                              ? "TRACE_PROGRESS"
                              : index === 0 || index === 8
                                ? "DIRECT_REMAINING_ROUTE"
                                : "FLOOD_HISTORY",
                      status: index === 6 ? "EMPTY" : "PARTIAL",
                      hops:
                          index === 6
                              ? []
                              : prefixes.map((prefix, position) => ({
                                    position,
                                    width: "ONE_BYTE",
                                    prefix,
                                    outcome: ["RESOLVED", "AMBIGUOUS", "UNRESOLVED"][position],
                                    candidates: {
                                        hasMore: false,
                                        items:
                                            position === 0
                                                ? [candidate(prefix, 1, true)]
                                                : position === 1
                                                  ? [
                                                        candidate(prefix, 2, false),
                                                        candidate(prefix, 3, false),
                                                    ]
                                                  : [],
                                    },
                                })),
                  },
    };
});

export function receptionConnection(nodes, endCursor = null) {
    return {
        edges: nodes.map((node) => ({ node })),
        pageInfo: { hasNextPage: endCursor !== null, endCursor },
    };
}

const hearings = mapReceptions.slice(2, 5);
const hearingGroups = [
    hearings,
    ...mapReceptions
        .filter((row) => row.packet.__typename === "MeshPacket" && !hearings.includes(row))
        .map((row) => [row]),
];

export function mapReceptionResponse(operationName, variables) {
    if (operationName === "PacketHistory") {
        if (variables.after && variables.after !== "next-receptions")
            throw new Error("Unexpected history cursor");
        return {
            meshPacketReceptions: variables.after
                ? receptionConnection(mapReceptions.slice(32))
                : receptionConnection(mapReceptions.slice(0, 32), "next-receptions"),
        };
    }
    if (operationName === "PacketReceptionOverview" || operationName === "PacketPathCandidates") {
        const reception = mapReceptions.find(({ id }) => id === variables.id);
        if (!reception) throw new Error(`Unexpected reception ${variables.id}`);
        return { meshPacketReceptionById: reception };
    }
    if (operationName === "PacketHearingPayload") {
        const index = hearingGroups.findIndex((group) =>
            group.some(({ packet }) => packet.id === variables.id),
        );
        if (index < 0) throw new Error(`Unexpected packet ${variables.id}`);
        return {
            meshPacketById: { __typename: "MeshPacket", sharedPayload: { id: id(2000 + index) } },
        };
    }
    if (operationName === "PacketOtherHearings") {
        const group = hearingGroups.find((_, index) => id(2000 + index) === variables.id);
        if (!group || variables.after) throw new Error("Unexpected hearing continuation");
        return {
            meshPacketPayloadById: {
                __typename: "MeshPacketPayload",
                receptions: receptionConnection(
                    group.map((row) => ({ ...row, packetId: row.packet.id })),
                ),
            },
        };
    }
}

export function mapOverviewExample(reception) {
    const row = (item) => ({ id: item.id, code: item.packet.shortHash, arrivedAt: item.arrivedAt });
    const packet = reception.packet.__typename === "MeshPacket" ? reception.packet : null;
    const kind =
        packet?.payload.type === 9
            ? "trace"
            : packet?.routeType.includes("DIRECT")
              ? "direct"
              : "flood";
    return {
        reception: { row: row(reception), rssi: reception.rssi },
        packet: packet
            ? {
                  path: {
                      kind,
                      status:
                          reception.pathAssessment?.status === "EMPTY"
                              ? "Empty"
                              : reception.pathAssessment
                                ? "Partial"
                                : "Unavailable",
                      hops: reception.pathAssessment?.hops ?? [],
                  },
              }
            : null,
        otherHearings: packet
            ? (hearings.includes(reception) ? hearings : [reception])
                  .filter(({ id }) => id !== reception.id)
                  .map((other) => ({
                      row: row(other),
                      observer: other.observer.name,
                      samePacket: other.packet.id === packet.id,
                  }))
            : [],
    };
}
