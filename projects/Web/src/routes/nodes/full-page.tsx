import { useStore } from "zustand";
import { Panel } from "../../components/ui/panel";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { FullNodeHeader, MissingNode, NodeContent } from "./node-overview";
import "../packets/packet-traffic-workspace.css";

export default function FullPage({ nodeId }: { nodeId: string }) {
    const node = useStore(nodeRegistryStore, (state) => state.nodesById.get(nodeId));
    return (
        <Panel className="nodes-overview node-full" aria-label="Node details">
            <FullNodeHeader nodeId={nodeId} />
            {node ? <NodeContent key={nodeId} node={node} /> : <MissingNode />}
        </Panel>
    );
}
