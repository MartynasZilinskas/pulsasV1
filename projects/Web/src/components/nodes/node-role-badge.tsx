import { ExplainedBadge } from "../ui/explained-badge";
import { NodeModifierIcon, NodeRoleIcon, nodeRoles, type NodeIdentity } from "./node-role";
import "../ui/badge.css";

export function fitNodeRole(row: HTMLDivElement | null) {
    if (!row) return;
    const name = row.querySelector<HTMLElement>("[data-node-name]");
    const label = row.querySelector<HTMLElement>(".ks-role-label");
    if (!name || !label) return;
    const fit = () => {
        // Always test the full label so widening the panel restores it at the same width.
        label.classList.remove("ks-visually-hidden");
        label.classList.toggle("ks-visually-hidden", name.scrollWidth > name.clientWidth);
    };
    fit();
    const observer = new ResizeObserver(fit);
    observer.observe(row);
    observer.observe(name);
    return () => observer.disconnect();
}

export function NodeRoleBadge({
    role,
    observer,
    warning,
    nodeName,
}: NodeIdentity & { nodeName?: string }) {
    const { label, tone } = nodeRoles[role];
    const content = (
        <>
            <NodeRoleIcon role={role} />
            <span className="ks-role-label">{label}</span>
            {(observer || warning) && (
                <span className="ks-badge-modifiers">
                    <span className="ks-visually-hidden">
                        {observer && " · Observer"}
                        {warning && " · Warning"}
                    </span>
                    {observer && (
                        <span data-tone="violet">
                            <NodeModifierIcon modifier="observer" />
                        </span>
                    )}
                    {warning && (
                        <span data-tone="amber">
                            <NodeModifierIcon modifier="warning" />
                        </span>
                    )}
                </span>
            )}
        </>
    );
    if (nodeName) {
        return (
            <ExplainedBadge
                className="ks-role-badge"
                data-tone={tone}
                explanation={`${nodeName} · ${label}${observer ? " · Observer" : ""}`}
                data-drawer-no-drag=""
            >
                {content}
            </ExplainedBadge>
        );
    }
    return (
        <span className="ks-badge ks-role-badge" data-tone={tone}>
            {content}
        </span>
    );
}
