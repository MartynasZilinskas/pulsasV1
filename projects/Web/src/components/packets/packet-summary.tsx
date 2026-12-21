import { nodeRoles, type NodeRole } from "../nodes/node-role";
import { NodeRoleBadge } from "../nodes/node-role-badge";
import "./packet-summary.css";

export type PacketSummary =
    | string
    | { role: NodeRole; name?: string }
    | { channel: string | null; sender: string | null; text: string };

export function packetSummaryText(summary: PacketSummary): string {
    if (typeof summary === "string") return summary;
    if ("channel" in summary) {
        const { channel, sender, text } = summary;
        return `${channel ? `${channel} ` : ""}${sender ? `${sender}: ` : ""}${text}`;
    }
    const role = nodeRoles[summary.role].label;
    return summary.name ? `${summary.name} · ${role}` : role;
}

export function PacketSummaryContent({ summary }: { summary: PacketSummary }) {
    if (typeof summary === "string") return summary;
    if ("channel" in summary)
        return (
            <>
                {summary.channel && (
                    <>
                        <bdi className="ks-badge packet-channel-badge" data-tone="blue">
                            {summary.channel}
                        </bdi>{" "}
                    </>
                )}
                <span className="packet-chat-message">
                    {summary.sender && (
                        <>
                            <strong className="packet-chat-sender">
                                <bdi>{summary.sender}</bdi>:
                            </strong>{" "}
                        </>
                    )}
                    {summary.text}
                </span>
            </>
        );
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
