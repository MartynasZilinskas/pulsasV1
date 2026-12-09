import { nodeRoles, type NodeRole } from "../nodes/node-role";
import { NodeRoleBadge } from "../nodes/node-role-badge";
import "./packet-summary.css";

export type PacketSummary = string | { role: NodeRole; name?: string };

export function packetSummaryText(summary: PacketSummary): string {
    if (typeof summary === "string") return summary;
    const role = nodeRoles[summary.role].label;
    return summary.name ? `${summary.name} · ${role}` : role;
}

export function PacketSummaryContent({ summary }: { summary: PacketSummary }) {
    if (typeof summary === "string") return summary;
    return (
        <span className="packet-advert-summary">
            <NodeRoleBadge role={summary.role} />
            {summary.name && (
                <>
                    {" "}
                    <span className="packet-advert-name">{summary.name}</span>
                </>
            )}
        </span>
    );
}
