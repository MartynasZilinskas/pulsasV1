import { replaceEqualDeep } from "@tanstack/react-query";
import { createStore } from "zustand/vanilla";
import type { RegistryNodeFragment } from "../generated/graphql.ts";

export type MeshNodeRecord = RegistryNodeFragment;
type Lifecycle = NonNullable<MeshNodeRecord["lifecycle"]>;

// Anchor each response on receipt, not when a user first opens the node.
const receivedAt = new WeakMap<Lifecycle, number>();

export function lifecycleState(schedule: Lifecycle, now = performance.now()) {
    const anchor = receivedAt.get(schedule);
    if (anchor === undefined) return schedule.state;
    const time = Date.parse(schedule.asOf) + (now - anchor);
    if (time >= Date.parse(schedule.deleteAt)) return "DELETION_DUE";
    if (time >= Date.parse(schedule.pendingAt)) return "PENDING_DELETION";
    if (time >= Date.parse(schedule.staleAt)) return "STALE";
    return schedule.state;
}

type NodeRegistryState = {
    nodesById: ReadonlyMap<string, MeshNodeRecord>;
    minimumAdvertPrefixBytes: number | null;
    minimumHopPrefixBytes: number | null;
    loadGeneration: number;
    loadStatus: "idle" | "loading" | "complete" | "error" | "interrupted";
    syncStatus: "idle" | "requested" | "receiving" | "stale";
    loadError: unknown;
    syncError: unknown;
};

export const nodeRegistryStore = createStore<NodeRegistryState>(() => ({
    nodesById: new Map(),
    minimumAdvertPrefixBytes: null,
    minimumHopPrefixBytes: null,
    loadGeneration: 0,
    loadStatus: "idle",
    syncStatus: "idle",
    loadError: null,
    syncError: null,
}));

export function upsertMeshNode(node: MeshNodeRecord) {
    const { nodesById } = nodeRegistryStore.getState();
    const previous = nodesById.get(node.id);
    if (previous && replaceEqualDeep(previous, node) === previous) return;
    if (node.lifecycle) receivedAt.set(node.lifecycle, performance.now());
    nodeRegistryStore.setState({ nodesById: new Map(nodesById).set(node.id, node) });
}

export function applyRegistryPage(
    nodes: readonly MeshNodeRecord[],
    minimumAdvertPrefixBytes: number | null,
    minimumHopPrefixBytes: number,
    completedIds?: ReadonlySet<string>,
) {
    nodeRegistryStore.setState((state) => {
        const nodesById = new Map(state.nodesById);
        const now = performance.now();
        for (const node of nodes) {
            if (node.lifecycle) receivedAt.set(node.lifecycle, now);
            nodesById.set(node.id, node);
        }
        const page = { nodesById, minimumAdvertPrefixBytes, minimumHopPrefixBytes };
        if (!completedIds) return page;

        for (const id of nodesById.keys()) {
            if (!completedIds.has(id)) nodesById.delete(id);
        }
        return { ...page, loadStatus: "complete" };
    });
}

export function getMeshNode(id: string) {
    return nodeRegistryStore.getState().nodesById.get(id);
}

export function searchMeshNodes(nodesById: ReadonlyMap<string, MeshNodeRecord>, text: string) {
    const term = text.trim().toLowerCase();
    return Array.from(nodesById.values()).filter(
        (node) =>
            node.name?.toLowerCase().includes(term) ||
            node.publicKey.toLowerCase().includes(term) ||
            node.id.toLowerCase().includes(term),
    );
}
