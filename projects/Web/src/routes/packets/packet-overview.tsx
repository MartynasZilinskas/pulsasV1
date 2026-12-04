import { skipToken, useQuery } from "@tanstack/react-query";
import { ClientError } from "graphql-request";
import { useCallback, useLayoutEffect, useRef, type ReactNode, type Ref } from "react";
import { useStore } from "zustand";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { ReceptionPacketOverview } from "../../components/packets/reception-packet-overview";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import {
    PacketHearingPayloadDocument,
    PacketOtherHearingsDocument,
    PacketPathCandidatesDocument,
    PacketReceptionOverviewDocument,
    type PacketPathCandidatesQuery,
    type PacketReceptionOverviewQuery,
    type PathCandidateReason,
} from "../../generated/graphql";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { nextPage, observerLabel, packetGraphQL, receptionRow } from "../../receptions/packet-data";

type Candidate = {
    id: string;
    publicKey: string;
    name: string;
    confidence: "Strong" | "Weak";
    selected: boolean;
    reasons: readonly string[];
    supportCount: number;
};
type Path = {
    kind: "flood" | "direct" | "trace" | "unavailable";
    status: "Resolved" | "Partial" | "Unresolved" | "Empty" | "Unavailable" | "Unsupported";
    prefixWidth: number | null;
    assessedAt: string | null;
    hops: readonly {
        id: string;
        prefix: string;
        outcome: "Resolved" | "Ambiguous" | "Unresolved" | "Unknown";
        candidates?: readonly Candidate[];
    }[];
};
type Hearing = { row: PacketTableRow; observer: string; samePacket: boolean };

export type PacketOverviewData = {
    reception: {
        row: PacketTableRow;
        observer: string;
        broker: string;
        heardAt: string | null;
        rssi: number | null;
        snr: number | null;
    };
    packet: null | {
        id: string;
        code: string;
        facts: readonly { label: string; value: string }[];
        path: Path;
    };
    otherHearings?: readonly Hearing[];
};

type Reception = Extract<
    PacketReceptionOverviewQuery["meshPacketReceptionById"],
    { __typename: "MeshPacketReception" }
>;
type Packet = Extract<Reception["packet"], { __typename: "MeshPacket" }>;
type Assessment = NonNullable<Reception["pathAssessment"]>;
type CandidateReception = Extract<
    PacketPathCandidatesQuery["meshPacketReceptionById"],
    { __typename: "MeshPacketReception" }
>;
type StoredCandidate = NonNullable<
    CandidateReception["pathAssessment"]
>["hops"][number]["candidates"]["items"][number];

const reasons = {
    PREFIX_MATCH: "Prefix match",
    UNIQUE_KNOWN_PREFIX_MATCH: "Unique known prefix match",
    NEIGHBOUR_SUPPORT: "Neighbour support",
} satisfies Record<PathCandidateReason, string>;
const outcomes = {
    RESOLVED: "Resolved",
    AMBIGUOUS: "Ambiguous",
    UNRESOLVED: "Unresolved",
    UNKNOWN: "Unknown",
} as const;
const widths = { ONE_BYTE: 1, TWO_BYTES: 2, THREE_BYTES: 3, RESERVED: null } as const;
const pathStatus = {
    RESOLVED: "Resolved",
    PARTIAL: "Partial",
    UNRESOLVED: "Unresolved",
    EMPTY: "Empty",
    UNSUPPORTED_DIRECT_ASSESSMENT: "Unsupported",
    UNSUPPORTED_TRACE_ASSESSMENT: "Unsupported",
    UNSUPPORTED_VERSION: "Unsupported",
    UNSUPPORTED_WIDTH: "Unsupported",
} as const;
const label = (value: string) => value[0] + value.slice(1).toLowerCase().replaceAll("_", " ");

function payloadFacts(payload: Packet["payload"]) {
    const facts: { label: string; value: string }[] = [];
    const add = (name: string, value: string | number | null | undefined) => {
        if (value !== null && value !== undefined && value !== "")
            facts.push({ label: name, value: String(value) });
    };
    switch (payload?.__typename) {
        case "AdvertPayload":
            add("Advert name", payload.name);
            add("Role", payload.role && label(payload.role));
            add("Signature", label(payload.signatureStatus));
            break;
        case "TextPayload":
            add("Source hash", payload.sourceHash);
            add("Destination hash", payload.destinationHash);
            add("Message", "Encrypted contents unavailable");
            break;
        case "GroupTextPayload":
            add("Channel hash", payload.channelHash);
            add("Message", "Message text not shown in packet details");
            break;
        case "AckPayload":
            add("Checksum", payload.checksumHex);
            break;
        case "TracePayload":
            if (typeof payload.tag === "number" || typeof payload.tag === "string")
                add("Trace tag", payload.tag);
            add("Flags", payload.flags);
            break;
    }
    return facts;
}

async function readOverview(id: string, signal: AbortSignal) {
    let result: PacketReceptionOverviewQuery["meshPacketReceptionById"];
    try {
        ({ meshPacketReceptionById: result } = await packetGraphQL().request({
            document: PacketReceptionOverviewDocument,
            variables: { id },
            signal,
        }));
    } catch (error) {
        if (
            !(error instanceof ClientError) ||
            error.response.status !== 200 ||
            !error.response.errors?.length ||
            !error.response.errors.every(
                ({ path }) =>
                    path?.[0] === "meshPacketReceptionById" && path[1] === "pathAssessment",
            )
        )
            throw error;

        const partial = (error.response.data as PacketReceptionOverviewQuery | null | undefined)
            ?.meshPacketReceptionById;
        if (partial?.__typename !== "MeshPacketReception") throw error;
        return { ...partial, pathAssessment: null };
    }
    return result?.__typename === "MeshPacketReception" ? result : null;
}

async function readCandidates(id: string, signal: AbortSignal) {
    const client = packetGraphQL();
    const candidateCount = 8;
    let offset = 0;
    const candidates = new Map<number, StoredCandidate[]>();
    while (true) {
        const { meshPacketReceptionById: result } = await client.request({
            document: PacketPathCandidatesDocument,
            variables: { id, candidateOffset: offset, candidateCount },
            signal,
        });
        if (result?.__typename !== "MeshPacketReception" || !result.pathAssessment)
            throw new Error("Packet candidate evidence is unavailable");
        const { hops } = result.pathAssessment;
        for (const hop of hops) {
            const previous = candidates.get(hop.position);
            if (previous) previous.push(...hop.candidates.items);
            else candidates.set(hop.position, [...hop.candidates.items]);
        }
        if (!hops.some((hop) => hop.candidates.hasMore)) return candidates;
        offset += candidateCount;
    }
}

async function readOtherHearings(packetId: string, receptionId: string, signal: AbortSignal) {
    const client = packetGraphQL();
    const { meshPacketById: packet } = await client.request({
        document: PacketHearingPayloadDocument,
        variables: { id: packetId },
        signal,
    });
    if (packet?.__typename !== "MeshPacket" || !packet.sharedPayload)
        throw new Error("Related receptions are unavailable");

    const otherHearings = new Map<string, Hearing>();
    let after: string | null = null;
    do {
        const { meshPacketPayloadById: result } = await client.request({
            document: PacketOtherHearingsDocument,
            variables: { id: packet.sharedPayload.id, after },
            signal,
        });
        if (result?.__typename !== "MeshPacketPayload")
            throw new Error(result?.message ?? "Related receptions are unavailable");
        for (const { node } of result.receptions.edges) {
            if (node.id !== receptionId && !otherHearings.has(node.id)) {
                otherHearings.set(node.id, {
                    row: receptionRow(node),
                    observer: observerLabel(node.observer),
                    samePacket: node.packetId === packetId,
                });
            }
        }
        after = nextPage(result.receptions.pageInfo, after);
    } while (after !== null);
    return [...otherHearings.values()];
}

function packetPath(
    packet: Packet,
    assessment: Assessment | null,
    candidates: ReadonlyMap<number, readonly StoredCandidate[]> | undefined,
    nodeName: (id: string) => string | null | undefined,
): Path {
    const trace =
        assessment?.pathKind === "TRACE_PROGRESS" || packet.payload?.__typename === "TracePayload";
    const direct =
        assessment?.pathKind === "DIRECT_REMAINING_ROUTE" ||
        (!assessment && (packet.routeType === "DIRECT" || packet.routeType === "TRANSPORT_DIRECT"));
    const prefixWidth = widths[packet.pathPrefixWidth];
    const hops: Path["hops"] = assessment
        ? assessment.hops.map((hop) => ({
              id: String(hop.position),
              prefix: hop.prefix,
              outcome: outcomes[hop.outcome],
              candidates: candidates?.get(hop.position)?.map((candidate) => ({
                  id: candidate.nodeId,
                  publicKey: candidate.publicKey,
                  name: nodeName(candidate.nodeId) || candidate.publicKey,
                  confidence: candidate.confidence === "STRONG" ? "Strong" : "Weak",
                  selected: candidate.selected,
                  reasons: candidate.reasons.map((reason) => reasons[reason]),
                  supportCount: candidate.supportCount,
              })),
          }))
        : (packet.pathHops ?? []).map(({ prefix }, index) => ({
              id: String(index),
              prefix,
              outcome: "Unknown",
              candidates: [],
          }));
    return {
        kind: trace ? "trace" : direct ? "direct" : "flood",
        status: assessment
            ? pathStatus[assessment.status]
            : packet.pathHops?.length === 0 && !trace
              ? "Empty"
              : "Unavailable",
        prefixWidth,
        assessedAt: assessment?.assessedAt ?? null,
        hops: trace ? [] : hops,
    };
}

export function useReceptionDetail(id?: string, enabled = true) {
    return useQuery({
        queryKey: ["packet-reception-overview", id],
        queryFn: id ? ({ signal }) => readOverview(id, signal) : skipToken,
        enabled: Boolean(id) && enabled,
        staleTime: Infinity,
        retry: false,
    });
}

export function ReceptionDetailStatus({
    status,
    retry,
}: {
    status: "loading" | "error" | "success";
    retry: () => void;
}) {
    if (status === "loading") return <LoadingState label="Loading reception details" />;
    if (status === "error")
        return (
            <SectionError
                title="Couldn’t load reception details"
                description="Try again to load this reception."
                onRetry={retry}
            />
        );
    return (
        <SectionError
            title="Reception unavailable"
            description="This reception could not be found."
        />
    );
}

export function PacketOverview({
    id,
    onSelectReception,
    fallback,
    onFallbackFocusLost,
}: {
    id: string;
    onSelectReception: (row: PacketTableRow) => void;
    fallback?: (ref: Ref<HTMLDivElement>, status?: ReactNode) => ReactNode;
    onFallbackFocusLost?: () => void;
}) {
    const nodes = useStore(nodeRegistryStore, (state) => state.nodesById);
    const query = useReceptionDetail(id);
    const reception = query.data;
    const packet = reception?.packet.__typename === "MeshPacket" ? reception.packet : null;
    const candidates = useQuery({
        queryKey: ["packet-path-candidates", id],
        queryFn: ({ signal }) => readCandidates(id, signal),
        enabled: Boolean(reception?.pathAssessment?.hops.length),
        staleTime: Infinity,
        retry: false,
    });
    const otherHearings = useQuery({
        queryKey: ["packet-other-hearings", id, packet?.id],
        queryFn: ({ signal }) => readOtherHearings(packet!.id, id, signal),
        enabled: packet !== null,
        staleTime: Infinity,
        retry: false,
    });
    const focusedFallback = useRef<Element | null>(null);
    const trackFallback = useCallback((element: HTMLDivElement | null) => {
        if (!element) return;
        return () => {
            const active = element.ownerDocument.activeElement;
            focusedFallback.current = element.contains(active) ? active : null;
        };
    }, []);
    const hasReception = Boolean(reception);
    const detailStatus = query.isFetching || query.isPending ? "loading" : query.status;
    const showStatus = !fallback || detailStatus !== "loading";
    useLayoutEffect(() => {
        const removed = focusedFallback.current;
        focusedFallback.current = null;
        if (
            removed &&
            !removed.isConnected &&
            removed.ownerDocument.activeElement === removed.ownerDocument.body
        )
            onFallbackFocusLost?.();
    }, [hasReception, onFallbackFocusLost, showStatus]);

    if (!reception) {
        const status = showStatus ? (
            <ReceptionDetailStatus status={detailStatus} retry={query.refetch} />
        ) : undefined;
        return fallback ? fallback(trackFallback, status) : <div ref={trackFallback}>{status}</div>;
    }
    const overview: PacketOverviewData = {
        reception: {
            row: receptionRow(reception),
            observer: observerLabel(reception.observer),
            broker: reception.broker?.name ?? "Unavailable",
            heardAt: reception.heardAt,
            rssi: reception.rssi,
            snr: reception.snr,
        },
        packet: packet
            ? {
                  id: packet.id,
                  code: packet.displayAlias ?? packet.shortHash,
                  facts: payloadFacts(packet.payload),
                  path: packetPath(
                      packet,
                      reception.pathAssessment,
                      candidates.data,
                      (id) => nodes.get(id)?.name,
                  ),
              }
            : null,
        otherHearings: otherHearings.data,
    };
    return (
        <ReceptionPacketOverview
            overview={overview}
            onSelectReception={onSelectReception}
            fixture={false}
        />
    );
}
