import { skipToken, useQuery } from "@tanstack/react-query";
import { ClientError } from "graphql-request";
import {
    use,
    useCallback,
    useLayoutEffect,
    useRef,
    type ComponentProps,
    type ReactNode,
    type Ref,
} from "react";
import { useStore } from "zustand";
import type { ReceptionScrollRef } from "./packet-inspector";
import type { PacketTableRow } from "../../components/packets/packet-table";
import {
    PathDetails,
    ReceptionPacketOverview,
} from "../../components/packets/reception-packet-overview";
import { nodeRoles, type NodeRole } from "../../components/nodes/node-role";
import { PacketPathSection } from "../../components/packets/packet-path-section";
import type {
    PacketPathHop,
    PacketPathSelection,
} from "../../components/packets/packet-path-chain";
import {
    type Coordinates,
    PathSession,
    pathCandidateName,
    usePathInvestigation,
} from "../../components/packets/path-investigation";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import {
    PacketPathCandidatesDocument,
    PacketReceptionOverviewDocument,
    type PacketPathCandidatesQuery,
    type PacketReceptionOverviewQuery,
    type PathCandidateReason,
    type ReceptionObserverFragment,
} from "../../generated/graphql";
import { nodeRegistryStore, type MeshNodeRecord } from "../../nodes/node-registry";
import {
    advertSignatureWarnings,
    packetGraphQL,
    receptionObserver,
    receptionRow,
} from "../../receptions/packet-data";
import { useInvestigationSearch } from "../../receptions/investigation-search";
import { groupSelection, readGroup } from "../../receptions/packet-groups";
import { ParentGroup } from "./group-overview";
import { excludedByHopPolicy, pathPrefixBytes } from "../../receptions/path-prefix";
import { mapCoordinates } from "../map/map-data";
import { routeSource } from "../map/group-geography";
import { usePacketSummary } from "./use-group-evidence";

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
    status: (typeof pathStatus)[Assessment["status"]] | "Unavailable";
    prefixWidth: number | null;
    empty?: boolean;
    hops: readonly {
        id: string;
        prefix: string;
        preferredPublicKey?: string;
        outcome: (typeof outcomes)[Assessment["hops"][number]["outcome"]];
        candidates?: readonly Candidate[];
    }[];
};
type Hearing = { row: PacketTableRow; observer: string; samePacket: boolean };

export type PacketOverviewData = {
    reception: {
        row: PacketTableRow;
        observer: string;
        observerKey?: string;
        matchingNode?: ReceptionObserverFragment["matchingNode"];
        broker: string;
        heardAt: string | null;
        rssi: number | null;
        snr: number | null;
    };
    packet: null | {
        id: string;
        code: string;
        summary?: ReturnType<typeof usePacketSummary>;
        facts: readonly { label: string; value: string }[];
        path: Path;
    };
    otherHearings?: readonly Hearing[];
};

export type ReceptionPreview = Pick<PacketTableRow, "region" | "arrivedAt" | "code"> &
    Pick<
        PacketOverviewData["reception"],
        "observer" | "observerKey" | "matchingNode" | "rssi" | "snr"
    >;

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
    POLICY_EXCLUDED: "Excluded by policy",
    RESOLVED: "Resolved",
    AMBIGUOUS: "Ambiguous",
    UNRESOLVED: "Unresolved",
    UNKNOWN: "Unknown",
} as const;
const pathStatus = {
    POLICY_EXCLUDED: "Excluded by policy",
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

function payloadFacts(payload: Packet["payload"], inInspector: boolean) {
    const facts: { label: string; value: string }[] = [];
    const add = (name: string, value: string | number | null | undefined) => {
        if (value !== null && value !== undefined && value !== "")
            facts.push({ label: name, value: String(value) });
    };
    switch (payload?.__typename) {
        case "AdvertPayload":
            if (!inInspector) {
                add("Advert name", payload.name);
                add("Role", payload.role && label(payload.role));
                add("Signature", advertSignatureWarnings[payload.signatureStatus]);
            }
            break;
        case "TextPayload":
            add("Source hash", payload.sourceHash);
            add("Destination hash", payload.destinationHash);
            add("Message", "Encrypted contents unavailable");
            break;
        case "GroupTextPayload":
            if (!inInspector) {
                add("Channel hash", payload.channelHash);
                add("Message", "Message text not shown in packet details");
            }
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
    try {
        const { meshPacketReceptionById: result, minimumHopPrefixBytes } =
            await packetGraphQL().request({
                document: PacketReceptionOverviewDocument,
                variables: { id },
                signal,
            });
        return result?.__typename === "MeshPacketReception"
            ? { ...result, minimumHopPrefixBytes, assessmentFailed: false }
            : null;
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

        const data = error.response.data as PacketReceptionOverviewQuery | null | undefined;
        if (data?.meshPacketReceptionById?.__typename !== "MeshPacketReception") throw error;
        return {
            ...data.meshPacketReceptionById,
            pathAssessment: null,
            minimumHopPrefixBytes: data.minimumHopPrefixBytes,
            assessmentFailed: true,
        };
    }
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

function ReceptionParent({
    group,
    id,
    inInspector,
}: {
    group: string;
    id: string;
    inInspector: boolean;
}) {
    const { search, updateSearch } = useInvestigationSearch();
    const selection = search.forwarding ? groupSelection(search) : undefined;
    const query = useQuery({
        queryKey: ["packet-groups", group, "parent", selection],
        queryFn: ({ signal }) => readGroup(group, selection ?? { filter: {} }, signal),
        retry: false,
    });
    if (query.isPending) return <LoadingState label="Loading packet group" />;
    if (!query.data)
        return (
            <SectionError
                title="Group unavailable"
                description="Couldn’t load the packet group."
                onRetry={query.refetch}
            />
        );
    return (
        <ParentGroup
            group={query.data.group}
            matching={!!selection}
            inInspector={inInspector}
            refreshing={query.isFetching}
            retryRefresh={query.isError ? () => void query.refetch() : undefined}
            onView={() =>
                updateSearch((current) => ({
                    ...current,
                    group,
                    packetMode: "groups",
                    reception: id,
                    node: undefined,
                    inspect: undefined,
                }))
            }
        />
    );
}

function packetPath(
    packet: Packet,
    assessment: Assessment | null,
    candidates: ReadonlyMap<number, readonly StoredCandidate[]> | undefined,
    nodeName: (id: string) => string | null | undefined,
    inspectPrefixes: boolean,
): Path {
    const trace =
        assessment?.pathKind === "TRACE_PROGRESS" || packet.payload?.__typename === "TracePayload";
    const direct =
        assessment?.pathKind === "DIRECT_REMAINING_ROUTE" ||
        (!assessment && (packet.routeType === "DIRECT" || packet.routeType === "TRANSPORT_DIRECT"));
    const prefixWidth = pathPrefixBytes[packet.pathPrefixWidth];
    // Direct routes can have recorded prefixes even though the server does not assess them.
    const assessed = new Map(assessment?.hops.map((hop) => [hop.position, hop]));
    const length = Math.max(
        packet.pathHops?.length ?? 0,
        ...Array.from(assessed.keys(), (position) => position + 1),
    );
    const hops: Path["hops"] = Array.from({ length }, (_, index) => {
        const hop = assessed.get(index);
        const prefix = packet.pathHops?.[index]?.prefix ?? hop?.prefix ?? "—";
        if (assessment?.status === "POLICY_EXCLUDED")
            return { id: String(index), prefix, outcome: outcomes.POLICY_EXCLUDED, candidates: [] };
        if (!hop || hop.prefix.toLowerCase() !== prefix.toLowerCase())
            return {
                id: String(index),
                prefix,
                outcome: "Unknown",
                candidates: inspectPrefixes ? undefined : [],
            };
        return {
            id: String(index),
            prefix,
            preferredPublicKey: hop.preferredCandidate?.publicKey,
            outcome: outcomes[hop.outcome],
            candidates: candidates?.get(index)?.map((candidate) => ({
                id: candidate.nodeId,
                publicKey: candidate.publicKey,
                name: nodeName(candidate.nodeId) || candidate.publicKey,
                confidence: candidate.confidence === "STRONG" ? "Strong" : "Weak",
                selected: hop.outcome === "RESOLVED" && candidate.selected,
                reasons: candidate.reasons.map((reason) => reasons[reason]),
                supportCount: candidate.supportCount,
            })),
        };
    });
    return {
        kind: trace
            ? "trace"
            : !packet.pathHops && !hops.length
              ? "unavailable"
              : direct
                ? "direct"
                : "flood",
        status: assessment
            ? pathStatus[assessment.status]
            : packet.pathHops?.length === 0 && !trace
              ? "Empty"
              : "Unavailable",
        prefixWidth,
        empty: !trace && packet.pathHops?.length === 0,
        hops: trace ? [] : hops,
    };
}

function InspectorPath({
    path,
    nodes,
    reception,
    onInspectNode,
    onViewMap,
    onFocusPoints,
    ...details
}: ComponentProps<typeof PathDetails> & {
    nodes: ReadonlyMap<string, MeshNodeRecord>;
    reception: Reception;
    onInspectNode: (nodeId: string, hopId: string) => void;
    onViewMap?: () => void;
    onFocusPoints?: (points: readonly Coordinates[]) => void;
}) {
    const session = use(PathSession);
    const packet = reception.packet;
    const history =
        path.kind === "flood" &&
        path.status !== "Unsupported" &&
        packet.__typename === "MeshPacket" &&
        (packet.routeType === "FLOOD" || packet.routeType === "TRANSPORT_FLOOD");
    function endpoint(key?: string | null, name?: string | null) {
        if (!key) return;
        const publicKey = key.toLowerCase();
        for (const node of nodes.values()) {
            if (node.publicKey.toLowerCase() === publicKey)
                return {
                    name: node.name || name || "Unnamed node",
                    coordinates: mapCoordinates(node.location),
                };
        }
        return { name: name || "Unnamed node" };
    }
    const source = history
        ? endpoint(
              routeSource(packet.payload),
              packet.payload?.__typename === "AdvertPayload" ? packet.payload.name : undefined,
          )
        : undefined;
    const observer = history
        ? endpoint(reception.observer?.publicKey, reception.observer?.name)
        : undefined;
    const hops: PacketPathHop[] = path.hops.map(({ candidates, ...hop }) => ({
        ...hop,
        candidateNote:
            details.candidateStatus?.state === "loading"
                ? "Loading candidates…"
                : details.candidateStatus
                  ? "Couldn’t load candidates."
                  : !candidates
                    ? "Candidates unknown"
                    : undefined,
        candidates:
            candidates?.map(
                ({ id, name, publicKey, confidence, reasons, selected, supportCount }) => {
                    const node = nodes.get(id);
                    const role = node?.role;
                    return {
                        name: pathCandidateName({ name, publicKey }),
                        role: role && Object.hasOwn(nodeRoles, role) ? (role as NodeRole) : "NONE",
                        observer: node?.actsAsObserver,
                        coordinates: history && node ? mapCoordinates(node.location) : undefined,
                        publicKey,
                        confidence,
                        reasons,
                        reason: reasons.join(" · "),
                        assessment: { nodeId: id, selected, supportCount },
                    };
                },
            ) ?? [],
    }));
    const investigation = usePathInvestigation({ hops, source, observer });
    function show(points: readonly Coordinates[]) {
        if (!points.length) return;
        if (onFocusPoints) onFocusPoints(points);
        else if (onViewMap) {
            session?.setTarget(points);
            onViewMap();
        }
    }
    function showPath() {
        show(
            [source, ...investigation.steps.map((step) => step.active), observer].flatMap((point) =>
                point?.coordinates ? [point.coordinates] : [],
            ),
        );
    }
    function showHop({ candidate }: PacketPathSelection) {
        if (candidate.coordinates) show([candidate.coordinates]);
    }
    return (
        <PacketPathSection
            investigation={investigation}
            source={source}
            observer={observer}
            onShowEndpoint={onFocusPoints || onViewMap ? (point) => show([point]) : undefined}
            onInspectNode={({ candidate, hop }) => {
                if (candidate.assessment) onInspectNode(candidate.assessment.nodeId, hop.id);
            }}
            map={
                onFocusPoints
                    ? { onFocusPath: showPath, onFocusHop: showHop }
                    : { onViewPath: showPath, onViewHop: showHop }
            }
        >
            <PathDetails path={path} {...details} />
        </PacketPathSection>
    );
}

export function useReceptionDetail(id?: string, enabled = true) {
    const minimum = useStore(nodeRegistryStore, (state) => state.minimumHopPrefixBytes);
    return useQuery({
        queryKey: ["packet-reception-overview", id],
        queryFn: id ? ({ signal }) => readOverview(id, signal) : skipToken,
        enabled: Boolean(id) && enabled,
        select: (detail) => {
            const assessment = detail?.pathAssessment;
            if (!assessment || detail.packet.__typename !== "MeshPacket") return detail;
            const threshold = Math.max(minimum ?? 0, detail.minimumHopPrefixBytes);
            if (!excludedByHopPolicy(detail.packet.pathPrefixWidth, assessment, threshold))
                return detail;
            return {
                ...detail,
                pathAssessment: { ...assessment, status: "POLICY_EXCLUDED" as const },
            };
        },
        staleTime: Infinity,
        retry: false,
    });
}

export function ReceptionDetailStatus({
    status,
    retry,
    onBack,
    onClear,
}: {
    status: "loading" | "error" | "success";
    retry: () => void;
    onBack?: () => void;
    onClear?: () => void;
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
            onRetry={onBack ?? onClear}
            retryLabel={onBack ? "Back to group" : "Clear selection"}
        />
    );
}

export function PacketOverview({
    id,
    scrollRef,
    onViewMap,
    onFocusPoints,
    onSelectReception,
    fallback,
    onFallbackFocusLost,
    onInspectNode,
    groupContext,
    groupAction,
    now,
    onBack,
    onClear,
}: {
    id: string;
    scrollRef: ReceptionScrollRef;
    onViewMap?: () => void;
    onFocusPoints?: (points: readonly Coordinates[]) => void;
    onSelectReception: (row: PacketTableRow) => void;
    fallback?: (ref: Ref<HTMLDivElement>, status?: ReactNode, loading?: boolean) => ReactNode;
    onFallbackFocusLost?: () => void;
    onInspectNode?: (nodeId: string, hopId: string) => void;
    groupContext?: ComponentProps<typeof ReceptionPacketOverview>["groupContext"];
    groupAction?: ReactNode;
    now?: string;
    onBack?: () => void;
    onClear?: () => void;
}) {
    const nodes = useStore(nodeRegistryStore, (state) => state.nodesById);
    const query = useReceptionDetail(id);
    const reception = query.data;
    const packet = reception?.packet.__typename === "MeshPacket" ? reception.packet : null;
    const inInspector = Boolean(onInspectNode);
    const summary = usePacketSummary(packet?.payload ?? null, inInspector);
    const hasAssessmentHops = Boolean(
        reception?.pathAssessment?.hops.length &&
        reception.pathAssessment.status !== "POLICY_EXCLUDED",
    );
    const candidates = useQuery({
        queryKey: ["packet-path-candidates", id],
        queryFn: ({ signal }) => readCandidates(id, signal),
        enabled: hasAssessmentHops,
        staleTime: Infinity,
        retry: false,
    });
    const focusedFallback = useRef<Element | null>(null);
    const trackFallback = useCallback(
        (element: HTMLDivElement | null) => {
            if (!element) return;
            const saveScroll = scrollRef(element);
            return () => {
                saveScroll?.();
                const active = element.ownerDocument.activeElement;
                focusedFallback.current = element.contains(active) ? active : null;
            };
        },
        [scrollRef],
    );
    const hasReception = Boolean(reception);
    const detailStatus = query.isFetching || query.isPending ? "loading" : query.status;
    const showStatus = !fallback || detailStatus !== "loading" || Boolean(onInspectNode);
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
            <ReceptionDetailStatus
                status={detailStatus}
                retry={query.refetch}
                onBack={onBack}
                onClear={onClear}
            />
        ) : undefined;
        return fallback ? (
            fallback(trackFallback, status, detailStatus === "loading")
        ) : (
            <div ref={trackFallback}>{status}</div>
        );
    }
    const pathStatus = {
        assessmentFailed: reception.assessmentFailed,
        retryAssessment: query.refetch,
        candidateStatus:
            hasAssessmentHops && !candidates.data
                ? ({
                      state: candidates.isError ? "error" : "loading",
                      retry: candidates.refetch,
                  } as const)
                : undefined,
    };
    const overview: PacketOverviewData = {
        reception: {
            row: receptionRow(reception),
            ...receptionObserver(reception.observer),
            broker: reception.broker?.name ?? "Unavailable",
            heardAt: reception.heardAt,
            rssi: reception.rssi,
            snr: reception.snr,
        },
        packet: packet
            ? {
                  id: packet.id,
                  code: packet.displayAlias ?? packet.shortHash,
                  summary,
                  facts: payloadFacts(packet.payload, inInspector),
                  path: packetPath(
                      packet,
                      reception.pathAssessment,
                      candidates.data,
                      (id) => nodes.get(id)?.name,
                      inInspector,
                  ),
              }
            : null,
    };
    return (
        <ReceptionPacketOverview
            key={id}
            scrollRef={scrollRef}
            overview={overview}
            onSelectReception={onSelectReception}
            onInspectNode={onInspectNode}
            inspector={inInspector}
            pathSection={
                overview.packet &&
                onInspectNode &&
                (onViewMap || onFocusPoints) && (
                    <InspectorPath
                        path={overview.packet.path}
                        reception={reception}
                        nodes={nodes}
                        onInspectNode={onInspectNode}
                        onViewMap={onViewMap}
                        onFocusPoints={onFocusPoints}
                        {...pathStatus}
                    />
                )
            }
            now={now}
            groupContext={groupContext}
            {...pathStatus}
            fixture={false}
            parentGroup={
                groupContext ? (
                    groupAction
                ) : reception.sharedPayloadId ? (
                    <ReceptionParent
                        group={reception.sharedPayloadId}
                        id={id}
                        inInspector={inInspector}
                    />
                ) : null
            }
        />
    );
}
