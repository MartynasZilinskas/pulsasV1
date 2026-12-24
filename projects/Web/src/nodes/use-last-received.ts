import { create } from "zustand";
import { sortableInstant } from "../receptions/packet-data.ts";

// Updating reception times must not rebuild the registry's map markers.
export const useLastReceivedByKey = create<ReadonlyMap<string, string>>(() => new Map());

export function mergeLastReceived(
    arrivals: readonly { publicKey: string; lastReceivedAt: string | null }[],
) {
    const current = useLastReceivedByKey.getState();
    let updated: Map<string, string> | undefined;
    for (const { publicKey, lastReceivedAt } of arrivals) {
        if (!lastReceivedAt) continue;
        const key = publicKey.toLowerCase();
        const previous = (updated ?? current).get(key);
        if (previous && sortableInstant(previous) >= sortableInstant(lastReceivedAt)) continue;
        updated ??= new Map(current);
        updated.set(key, lastReceivedAt);
    }
    if (updated) useLastReceivedByKey.setState(updated, true);
}

export function pruneLastReceived(nodes: Iterable<{ publicKey: string }>) {
    const keys = new Set(Array.from(nodes, (node) => node.publicKey.toLowerCase()));
    const current = useLastReceivedByKey.getState();
    const retained = new Map([...current].filter(([key]) => keys.has(key)));
    if (retained.size !== current.size) useLastReceivedByKey.setState(retained, true);
}
