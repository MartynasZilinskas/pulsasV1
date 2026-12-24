import { Link } from "@tanstack/react-router";
import { useStore } from "zustand";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { observerName } from "./observer-values";

export function NodeLink({ id }: { id: string }) {
    const node = useStore(nodeRegistryStore, (state) => state.nodesById.get(id));
    return (
        <Link to="/nodes/$nodeId" params={{ nodeId: id }} title={id}>
            <bdi>{node ? observerName(node.name, node.publicKey) : id}</bdi>
        </Link>
    );
}
