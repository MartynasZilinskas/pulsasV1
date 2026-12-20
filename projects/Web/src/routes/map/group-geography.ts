import type { MapPreviewScene } from "../../components/map/map-preview";
import type { GroupMapPageQuery, MapAssessmentFragment } from "../../generated/graphql.ts";
import { observerLabel } from "../../receptions/packet-data.ts";
import type { LocatedMapAnchor } from "./map-active-panel";

export type MapEdge = Extract<
    GroupMapPageQuery["meshPacketGroupById"],
    { __typename: "MeshPacketGroup" }
>["evidence"]["receptions"]["edges"][number];
export type StoredRoute = Extract<
    MapAssessmentFragment,
    { __typename: "MeshPacketReception" }
>["pathAssessment"];
type Support = { id: string; pathKey: string; observer: string; arrivedAt: string };
type Segment = { id: string; from: string; to: string; support: Support[] };
type Marker = MapPreviewScene["markers"][number];

export function groupGeography(
    rows: readonly MapEdge[],
    assessments: ReadonlyMap<string, StoredRoute>,
    anchors: ReadonlyMap<string, LocatedMapAnchor>,
    selected?: string,
    isolated = false,
) {
    const registry = new Map(
        [...anchors.values()].map((node) => [node.publicKey.toLowerCase(), node]),
    );
    const markers = new Map<string, Marker>();
    const lines = new Map<string, MapPreviewScene["paths"][number]>();
    const segments = new Map<string, Segment>();
    const paths = new Map<string, { label: string; notes: string[] }>();
    const resolutions = new Map<string, string>();
    for (const { pathKey, node } of rows) {
        const { id, packet, arrivedAt } = node;
        if (!assessments.has(id)) continue;
        const assessment = assessments.get(id);
        const highlighted = !selected || selected === pathKey;
        const visible = !isolated || highlighted;
        const flood = packet.routeType === "FLOOD" || packet.routeType === "TRANSPORT_FLOOD";
        const trace = packet.payload?.__typename === "TracePayload";
        const prefixes = packet.pathHops?.map((hop) => hop.prefix);
        const label = trace
            ? "TRACE progress"
            : !flood
              ? "Direct remaining route"
              : !prefixes
                ? "Unknown path"
                : prefixes.join(" → ") || "No recorded hops";
        const path = paths.get(pathKey) ?? { label, notes: [] as string[] };
        paths.set(pathKey, path);
        function note(text: string) {
            if (!path.notes.includes(text)) path.notes.push(text);
        }
        function mark(anchor: LocatedMapAnchor | undefined, role: string) {
            if (!anchor || !visible) return;
            const previous = markers.get(anchor.id);
            const labels = new Set(previous?.label.split(" · ") ?? []);
            labels.add(role);
            markers.set(anchor.id, {
                ...anchor,
                label: [...labels].join(" · "),
                confidence: highlighted || previous?.confidence === "strong" ? "strong" : "weak",
            });
        }
        const observer = observerLabel(node.observer);
        const receiver = node.observer
            ? registry.get(node.observer.publicKey.toLowerCase())
            : undefined;
        const payload = packet.payload;
        const sourceKey =
            (payload?.__typename === "AdvertPayload" && payload.signatureStatus === "VERIFIED") ||
            payload?.__typename === "AnonymousRequestPayload"
                ? payload.publicKey
                : undefined;
        const source = sourceKey ? registry.get(sourceKey.toLowerCase()) : undefined;
        if (sourceKey) note(`Source: ${source?.name ?? "unlocated"}`);
        note(`Observer: ${observer}${receiver ? "" : " (unlocated)"}`);
        mark(source, "Source");
        mark(receiver, "Observer");
        if (
            !flood ||
            trace ||
            !prefixes?.length ||
            assessment?.pathKind !== "FLOOD_HISTORY" ||
            assessment.status.startsWith("UNSUPPORTED")
        ) {
            note(
                !flood || trace
                    ? "Not a travelled history"
                    : !prefixes?.length
                      ? "No recorded relay edges"
                      : "No usable flood assessment",
            );
            continue;
        }
        const seen = new Set<string>();
        function connect(a: LocatedMapAnchor | undefined, b: LocatedMapAnchor | undefined) {
            if (!visible || !a || !b || a.id === b.id) return;
            const key = `${a.id}>${b.id}`;
            if (seen.has(key)) return;
            seen.add(key);
            const segment = segments.get(key) ?? {
                id: key,
                from: a.name,
                to: b.name,
                support: [] as Support[],
            };
            segment.support.push({ id, pathKey, observer, arrivedAt });
            segments.set(key, segment);
            if (a.coordinates[0] === b.coordinates[0] && a.coordinates[1] === b.coordinates[1])
                return;
            if (highlighted || !lines.has(key))
                lines.set(key, {
                    id: key,
                    coordinates: [a.coordinates, b.coordinates],
                    confidence: highlighted ? "strong" : "weak",
                });
        }
        let previous = source;
        const hops = new Map(assessment.hops.map((hop) => [hop.position, hop]));
        for (const [position, prefix] of prefixes.entries()) {
            const hop = hops.get(position);
            const matches = hop?.prefix.toLowerCase() === prefix.toLowerCase();
            const candidate =
                matches && hop?.outcome === "RESOLVED" ? hop.selectedCandidate?.nodeId : undefined;
            const anchor = candidate ? anchors.get(candidate) : undefined;
            const key = `${pathKey}:${position}`;
            const resolution = candidate ?? (matches ? hop?.outcome : "UNKNOWN") ?? "UNKNOWN";
            if (resolutions.has(key) && resolutions.get(key) !== resolution)
                note(`Conflicting assessments at hop ${position + 1} (${prefix})`);
            resolutions.set(key, resolution);
            note(
                `Repeater ${position + 1} · ${prefix}: ${anchor?.name ?? (candidate ? "unlocated" : resolution.toLowerCase())}`,
            );
            mark(anchor, `R${position + 1}`);
            connect(previous, anchor);
            previous = anchor;
        }
        connect(previous, receiver);
    }
    return {
        scene: { markers: [...markers.values()], paths: [...lines.values()] },
        segments: [...segments.values()],
        paths,
    };
}
