import { Button } from "@ui-sdk/react/button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@ui-sdk/react/tooltip";
import type { ReactElement } from "react";
import { PacketTypeBadge } from "../packets/packet-type-badge";
import { ExplainedBadge } from "../ui/explained-badge";
import { tooltipHoverDelay } from "../ui/tooltip-delay";
import { nodeRoles, type NodeRole } from "./node-role";
import { fitNodeRole, NodeRoleBadge } from "./node-role-badge";
import "./node-evidence-cards.css";

type NeighborProps = {
    name: string;
    prefix?: string;
    role?: NodeRole;
    observations: number;
    outgoing: number;
    incoming: number;
} & ({ link: ReactElement; onSelect?: never } | { link?: never; onSelect: () => void });

export function NeighborCard({
    name,
    prefix,
    role,
    observations,
    outgoing,
    incoming,
    link,
    onSelect,
}: NeighborProps) {
    const direction = outgoing && incoming ? "Bidirectional" : outgoing ? "Outgoing" : "Incoming";
    return (
        <div
            ref={role ? fitNodeRole : undefined}
            className="ks-evidence-card node-neighbor-row"
            data-direction={direction.toLowerCase()}
        >
            <ExplainedBadge
                className="node-direction"
                aria-label={`${direction} observations for ${name}`}
                explanation={`Outgoing: ${outgoing} (neighbor heard selected node). Incoming: ${incoming} (selected node heard neighbor).`}
                data-drawer-no-drag=""
            >
                <svg
                    width="20"
                    height="20"
                    viewBox="0 0 20 20"
                    fill="none"
                    stroke="currentColor"
                    strokeWidth="2.25"
                    strokeLinecap="round"
                    strokeLinejoin="round"
                    aria-hidden="true"
                >
                    {outgoing > 0 && (
                        <path
                            data-direction="outgoing"
                            data-tone="green"
                            transform={incoming ? "translate(0 -4)" : undefined}
                            d="M2 10h16m-4-4 4 4-4 4"
                        />
                    )}
                    {incoming > 0 && (
                        <path
                            data-direction="incoming"
                            transform={outgoing ? "translate(0 4)" : undefined}
                            d="M18 10H2m4-4-4 4 4 4"
                        />
                    )}
                </svg>
            </ExplainedBadge>
            <Tooltip type="description" delay={tooltipHoverDelay}>
                <TooltipTrigger
                    render={<Button className="node-neighbor" render={link} onClick={onSelect} />}
                >
                    <span className="ks-neighbor-identity">
                        <strong data-node-name="">{name}</strong>
                        {prefix && <code>{prefix}</code>}
                        {role && <NodeRoleBadge role={role} />}
                    </span>
                    <span className="ks-observations">
                        {observations}
                        <span className="ks-visually-hidden">
                            {" "}
                            direct {observations === 1 ? "observation" : "observations"}
                        </span>
                    </span>
                </TooltipTrigger>
                <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                    {role ? `${name} · ${nodeRoles[role].label}` : name}
                </TooltipContent>
            </Tooltip>
        </div>
    );
}

const metrics = [
    [
        "snr",
        "SNR",
        "dB",
        "green",
        "Signal-to-noise ratio in decibels. Higher values mean a stronger signal relative to noise.",
    ],
    [
        "rssi",
        "RSSI",
        "dBm",
        "blue",
        "Received signal strength in dBm. Less negative values mean a stronger signal.",
    ],
    [
        "hops",
        "Hops",
        "",
        "violet",
        "Number of relay hops recorded in the packet path. Zero means no relay hops were recorded.",
    ],
] as const;

type AdvertProps = {
    reception: {
        id: string;
        regionCode: string | null;
        arrivedAt: string;
        heardAt: string | null;
        snr: number | null;
        rssi: number | null;
        hops: number | null;
    };
    link: ReactElement;
    age: string;
    timestamp: Intl.DateTimeFormat;
    expanded?: boolean;
};

export function AdvertReceptionCard({ reception, link, age, timestamp, expanded }: AdvertProps) {
    const { id, regionCode, arrivedAt, heardAt } = reception;
    const arrival = timestamp.format(Date.parse(arrivedAt));
    const heard = heardAt && timestamp.format(Date.parse(heardAt));
    return (
        <div className="ks-evidence-card node-reception" data-reception-id={id}>
            <Tooltip type="description" delay={tooltipHoverDelay}>
                <TooltipTrigger render={link} className="node-reception-summary">
                    <PacketTypeBadge code="0x04" passive />{" "}
                    <span className="ks-badge ks-region-badge" data-tone="neutral">
                        {regionCode ?? "Unknown region"}
                    </span>{" "}
                    <time dateTime={arrivedAt}>{age}</time>
                </TooltipTrigger>
                <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                    {`Received ${arrival}${heard ? ` · Heard ${heard}` : ""}`}
                </TooltipContent>
            </Tooltip>
            <div className="node-metrics">
                {metrics.map(([key, label, unit, tone, explanation]) => {
                    const value = reception[key];
                    return (
                        <ExplainedBadge
                            key={key}
                            className="node-metric"
                            data-tone={value === null ? "neutral" : tone}
                            explanation={explanation}
                            data-drawer-no-drag=""
                        >
                            <span>{label}</span>{" "}
                            <strong>
                                {value ?? (
                                    <>
                                        <span aria-hidden="true">—</span>
                                        <span className="ks-visually-hidden">unknown</span>
                                    </>
                                )}
                                {value !== null && unit && (
                                    <>
                                        {" "}
                                        <small>{unit}</small>
                                    </>
                                )}
                            </strong>
                        </ExplainedBadge>
                    );
                })}
            </div>
            {expanded && (
                <div className="node-reception-times">
                    <span>
                        Received <time dateTime={arrivedAt}>{arrival}</time>
                    </span>
                    {heard && (
                        <span>
                            Heard <time dateTime={heardAt ?? undefined}>{heard}</time>
                        </span>
                    )}
                </div>
            )}
        </div>
    );
}

export function EvidenceCardSkeleton({ kind }: { kind: "neighbor" | "reception" }) {
    return (
        <div className="ks-evidence-card ks-card-skeleton" data-kind={kind} aria-hidden="true">
            <span />
            {kind === "reception" && <span />}
        </div>
    );
}
