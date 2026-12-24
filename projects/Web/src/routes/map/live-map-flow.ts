import type { PreviewFlow } from "../../components/map/map-preview-flow";
import { liveActivityStore } from "../../live-activity";
import { packetFeed, type LivePacket } from "../../receptions/live-receptions";
import { matchesPacketFilters, receptionRow } from "../../receptions/packet-data";
import { excludedByHopPolicy } from "../../receptions/path-prefix";
import type { InvestigationSearch } from "../../receptions/investigation-search";
import { resolvedHop, routeSource } from "./group-geography";
import type { LocatedMapAnchor } from "./map-active-panel";

function liveRoutes(
    { id, packet, observer, pathAssessment: assessment }: LivePacket,
    anchors: ReadonlyMap<string, LocatedMapAnchor>,
    minimumHopPrefixBytes: number,
) {
    if (
        packet.__typename !== "MeshPacket" ||
        !packet.pathHops?.length ||
        assessment?.pathKind !== "FLOOD_HISTORY" ||
        assessment.status.startsWith("UNSUPPORTED") ||
        excludedByHopPolicy(packet.pathPrefixWidth, assessment, minimumHopPrefixBytes)
    )
        return [];
    const source = routeSource(packet.payload)?.toLowerCase();
    const receiver = observer?.publicKey.toLowerCase();
    let first: LocatedMapAnchor | undefined, last: LocatedMapAnchor | undefined;
    for (const anchor of anchors.values()) {
        const key = anchor.publicKey.toLowerCase();
        if (key === source) first = anchor;
        if (key === receiver) last = anchor;
    }
    const hops = new Map(assessment.hops.map((hop) => [hop.position, hop]));
    const relays = packet.pathHops.map(({ prefix }, i) => {
        const node = resolvedHop(hops.get(i), prefix);
        return node ? anchors.get(node) : undefined;
    });
    const routes: PreviewFlow[] = [];
    let stops: LocatedMapAnchor[] = [];
    for (const anchor of [first, ...relays, last, undefined]) {
        if (!anchor) {
            if (stops.length > 1) routes.push({ id: `${id}:${routes.length}`, stops });
            stops = [];
        } else if (anchor.id !== stops.at(-1)?.id) stops.push(anchor);
    }
    return routes;
}

export function subscribeLiveMap(
    search: InvestigationSearch,
    anchors: () => ReadonlyMap<string, LocatedMapAnchor>,
    minimumHopPrefixBytes: number,
    accept: (routes: PreviewFlow[]) => void,
    availableSlots: () => number,
) {
    function clear() {
        accept([]);
    }
    const activity = liveActivityStore.subscribe(({ packetLivePaused, transportStatus }) => {
        if (packetLivePaused || transportStatus !== "connected") clear();
    });
    const feed = packetFeed.subscribe(({ receptions }) => {
        const event = receptions[0];
        if (!event || document.hidden || !availableSlots() || !anchors().size) return;
        const { packet } = event;
        if (
            packet.__typename !== "MeshPacket" ||
            packet.payload?.__typename === "TracePayload" ||
            (packet.routeType !== "FLOOD" && packet.routeType !== "TRANSPORT_FLOOD") ||
            !matchesPacketFilters(receptionRow(event), search)
        )
            return;
        const flows = liveRoutes(event, anchors(), minimumHopPrefixBytes);
        if (flows.length) accept(flows);
    });
    document.addEventListener("visibilitychange", clear);
    return () => {
        document.removeEventListener("visibilitychange", clear);
        activity();
        feed();
    };
}
