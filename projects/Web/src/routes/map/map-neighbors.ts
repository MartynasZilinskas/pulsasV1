import type { MapPreviewScene } from "../../components/map/map-preview";
import type { LocatedMapAnchor } from "./map-active-panel";

export type NeighborMode = "on" | "selected" | "off";
type Line = NonNullable<MapPreviewScene["neighbors"]>[number];

export function neighborLines(
    links: readonly { fromId: string; toId: string }[],
    anchors: ReadonlyMap<string, LocatedMapAnchor>,
    mode: NeighborMode,
    selected?: string,
) {
    if (mode === "off" || (mode === "selected" && !selected)) return [];
    const lines = new Map<string, Line>();
    for (const { fromId, toId } of links) {
        if (mode === "selected" && fromId !== selected && toId !== selected) continue;
        const from = anchors.get(fromId);
        const to = anchors.get(toId);
        if (!from || !to || fromId === toId) continue;
        const reverse = lines.get(`${toId}>${fromId}`);
        if (reverse) {
            reverse.bidirectional = true;
        } else {
            const id = `${fromId}>${toId}`;
            if (!lines.has(id))
                lines.set(id, {
                    id,
                    coordinates: [from.coordinates, to.coordinates],
                    bidirectional: false,
                });
        }
    }
    return [...lines.values()];
}
