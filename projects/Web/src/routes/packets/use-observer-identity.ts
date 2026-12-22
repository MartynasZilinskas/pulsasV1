import { useMemo } from "react";
import { useStore } from "zustand";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { advertSummary } from "../../receptions/packet-data";
import type { ReceptionPreview } from "./packet-overview";

export function useObserverIdentity({
    observer,
    observerKey,
    matchingNode,
}: Pick<ReceptionPreview, "observer" | "observerKey" | "matchingNode">) {
    const nodes = useStore(nodeRegistryStore, (state) =>
        !matchingNode && observerKey ? state.nodesById : undefined,
    );
    const registered = useMemo(() => {
        if (!nodes || !observerKey) return;
        const key = observerKey.toLowerCase();
        for (const node of nodes.values()) if (node.publicKey.toLowerCase() === key) return node;
    }, [nodes, observerKey]);
    const node = matchingNode ?? registered;
    const name = observer !== observerKey && observer.trim();
    const advertised = matchingNode ?? (registered?.hasAcceptedAdvert ? registered : undefined);
    return {
        observer: name || node?.name?.trim() || observerKey || "Unknown",
        observerKey,
        observerNodeId: node?.id,
        observerRole: advertised ? advertSummary(advertised).role : "NONE",
    } as const;
}
