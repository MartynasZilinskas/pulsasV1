"use client";

import {
    createPopoverController,
    Popover,
    PopoverClose,
    PopoverContent,
    PopoverDescription,
    PopoverTitle,
    PopoverTrigger,
} from "@ui-sdk/react/popover";
import {
    createTooltipController,
    Tooltip,
    TooltipContent,
    TooltipTrigger,
} from "@ui-sdk/react/tooltip";
import { useState } from "react";
import type { NodeRole } from "../nodes/node-role";
import { PublicKey } from "../public-key";
import { tooltipHoverDelay } from "../ui/tooltip-delay";
import "../ui/badge.css";
import "./packet-path-chain.css";

export type PacketPathCandidate = {
    name: string;
    publicKey: string;
    role?: NodeRole;
    observer?: boolean;
    coordinates?: readonly [number, number];
    confidence: "Strong" | "Weak";
    reason: string;
    reasons?: readonly string[];
    assessment?: { nodeId: string; selected: boolean; supportCount: number };
};

export type PacketPathHop = {
    id: string;
    prefix: string;
    preferredPublicKey?: string;
    candidates: readonly PacketPathCandidate[];
    outcome?: "Resolved" | "Ambiguous" | "Unresolved" | "Unknown" | "Excluded by policy";
    candidateNote?: string;
};
export type PacketPathIndicator =
    | "squares"
    | "dots"
    | "corner"
    | "underline"
    | "ambiguity"
    | "count"
    | "count-horizontal";
export type PacketPathSelection = {
    hop: PacketPathHop;
    hopNumber: number;
    candidate: PacketPathCandidate;
};

type HopContext = { hop: PacketPathHop; number: number; context?: string };
type Inspector = ReturnType<typeof createPopoverController<HopContext>>;
type HopTooltip = ReturnType<typeof createTooltipController<string>>;
type OnSelect = (selection: PacketPathSelection) => void;

export function hopModel({ candidates, outcome, candidateNote }: PacketPathHop) {
    const total = candidates.length;
    const strong = candidates.filter(({ confidence }) => confidence === "Strong").length;
    const weak = total - strong;
    const weakMarks = Math.min(3, strong ? weak : Math.max(0, weak - 1));
    const strongMarks = Math.min(3 - weakMarks, Math.max(0, strong - 1));
    const excluded = outcome === "Excluded by policy";
    const counts = excluded
        ? "Matching disabled"
        : (candidateNote ?? `${strong} strong · ${weak} weak`);
    return {
        total,
        empty: !total && !candidateNote,
        counts,
        evidence: excluded
            ? counts
            : (candidateNote ?? `${total} ${total === 1 ? "candidate" : "candidates"}`),
        detail: excluded
            ? "Excluded by policy · This prefix is too short for hop matching."
            : `${outcome ? `${outcome} · ` : ""}${!total && !candidateNote ? "No candidates for this prefix." : counts}`,
        marks: [
            ...Array.from({ length: weakMarks }, () => "Weak"),
            ...Array.from({ length: strongMarks }, () => "Strong"),
        ],
        tone: strong ? "green" : weak ? "amber" : "neutral",
        state:
            outcome ??
            (total > 1 ? "Ambiguous" : total === 0 ? "Missing" : strong ? "Resolved" : "Tentative"),
    };
}

function HopTrigger({
    entry,
    indicator,
    tooltip,
    inspector,
}: {
    entry: HopContext;
    indicator: PacketPathIndicator;
    tooltip: HopTooltip;
    inspector?: Inspector;
}) {
    const { hop, number, context } = entry;
    const { total, marks, tone, state, counts, evidence, empty } = hopModel(hop);
    const alternativeCount =
        total > 1 && (indicator === "count" || indicator === "count-horizontal")
            ? `+${total - 1}`
            : null;

    return (
        <TooltipTrigger
            controller={tooltip}
            payload={`${hop.prefix} · ${state} · ${counts}`}
            render={
                <PopoverTrigger controller={inspector} payload={inspector ? entry : undefined} />
            }
            className="ks-path-hop"
            data-hop-id={hop.id}
            data-indicator={indicator}
            data-state={state.toLowerCase()}
            data-empty={empty ? "" : undefined}
            data-tone={tone}
            aria-label={`Inspect hop ${number}: ${hop.prefix}${alternativeCount ? ` ${alternativeCount}` : ""}, ${state}, ${evidence}${context ? ` · ${context}` : ""}`}
            aria-description={counts}
        >
            {total > 1 && !alternativeCount && (
                <span className="ks-hop-marks" aria-hidden="true">
                    {indicator === "ambiguity"
                        ? "≋"
                        : marks.map((confidence, index) => (
                              <span
                                  key={`${confidence}-${index}`}
                                  data-confidence={confidence.toLowerCase()}
                                  data-tone={confidence === "Strong" ? "green" : "amber"}
                              />
                          ))}
                </span>
            )}
            <code className="ks-hop-prefix">{hop.prefix}</code>
            {alternativeCount && <span className="ks-hop-count">{alternativeCount}</span>}
        </TooltipTrigger>
    );
}

function HopDetails({ entry, onSelect }: { entry: HopContext; onSelect: OnSelect }) {
    const { hop, number } = entry;
    const { total, detail } = hopModel(hop);
    return (
        <>
            <div className="ks-path-header">
                <PopoverTitle render={<h3 />} className="ks-path-title">
                    Hop {number} · {hop.prefix}
                </PopoverTitle>
                <PopoverDescription className="ks-path-detail">{detail}</PopoverDescription>
            </div>
            {total > 0 && (
                <ul className="ks-path-candidates">
                    {hop.candidates.map((item) => (
                        <li key={item.publicKey}>
                            <PopoverClose
                                className="ks-candidate"
                                aria-description={`Full public key: ${item.publicKey}`}
                                onClick={() =>
                                    onSelect({ hop, hopNumber: number, candidate: item })
                                }
                            >
                                {/* Flex and grid gaps don't separate words in the button's textContent. */}
                                <span className="ks-candidate-heading">
                                    <span>
                                        <span className="ks-visually-hidden">
                                            {item.assessment ? "View node " : "Select "}
                                        </span>
                                        {item.name}
                                    </span>{" "}
                                    <span
                                        className="ks-badge"
                                        data-tone={item.confidence === "Strong" ? "green" : "amber"}
                                    >
                                        {item.confidence}
                                    </span>
                                </span>{" "}
                                {item.assessment ? (
                                    <>
                                        <span>
                                            {item.assessment.selected
                                                ? "Assessment pick"
                                                : "Alternative"}
                                        </span>
                                        <code>{item.publicKey}</code>
                                    </>
                                ) : (
                                    <PublicKey value={item.publicKey} />
                                )}{" "}
                                <span className="ks-path-detail">{item.reason}</span>
                                {item.assessment && (
                                    <span className="ks-path-detail">
                                        Support: {item.assessment.supportCount}
                                    </span>
                                )}
                            </PopoverClose>
                        </li>
                    ))}
                </ul>
            )}
            {/* Keep Close after the candidates in tab order, even though it sits in the header. */}
            <PopoverClose className="ks-path-dismiss">
                <svg
                    className="ks-glyph"
                    viewBox="0 0 24 24"
                    fill="none"
                    stroke="currentColor"
                    strokeWidth="2"
                    strokeLinecap="round"
                    aria-hidden="true"
                    focusable="false"
                >
                    <path d="m6 6 12 12M18 6 6 18" />
                </svg>
                <span className="ks-visually-hidden">Close</span>
            </PopoverClose>
        </>
    );
}

export function PacketPathChain({
    hops,
    indicator = "count-horizontal",
    label,
    onSelect,
}: {
    hops: readonly PacketPathHop[];
    indicator?: PacketPathIndicator;
    label: string;
    onSelect: OnSelect;
}) {
    const [inspector] = useState(() => createPopoverController<HopContext>());
    const [tooltip] = useState(() => createTooltipController<string>());
    // Small paths retain individually addressable agent popovers. Longer paths
    // share one inspector to bound registrations independently of hop count.
    const shared = hops.length > 4;

    return (
        <>
            <ol className="ks-hop-chain" aria-label={label}>
                {hops.map((hop, index) => {
                    const entry = { hop, number: index + 1, context: shared ? label : undefined };
                    return (
                        <li key={hop.id}>
                            {shared ? (
                                <HopTrigger
                                    entry={entry}
                                    indicator={indicator}
                                    tooltip={tooltip}
                                    inspector={inspector}
                                />
                            ) : (
                                <Popover>
                                    <HopTrigger
                                        entry={entry}
                                        indicator={indicator}
                                        tooltip={tooltip}
                                    />
                                    <PopoverContent
                                        className="ks-path-popover"
                                        align="start"
                                        sideOffset={6}
                                        collisionPadding={8}
                                    >
                                        <HopDetails entry={entry} onSelect={onSelect} />
                                    </PopoverContent>
                                </Popover>
                            )}
                        </li>
                    );
                })}
            </ol>
            {shared && (
                <Popover controller={inspector}>
                    <PopoverContent<HopContext>
                        className="ks-path-popover"
                        align="start"
                        sideOffset={6}
                        collisionPadding={8}
                        keepMounted
                    >
                        {({ payload }) => {
                            const current =
                                payload && hops.find((hop) => hop.id === payload.hop.id);
                            return payload && current ? (
                                <HopDetails
                                    entry={{ ...payload, hop: current }}
                                    onSelect={onSelect}
                                />
                            ) : (
                                <PopoverTitle render={<h3 />}>{label} hop details</PopoverTitle>
                            );
                        }}
                    </PopoverContent>
                </Popover>
            )}
            <Tooltip controller={tooltip} type="description" delay={tooltipHoverDelay}>
                <TooltipContent<string>
                    className="ks-badge-tooltip"
                    aria-label="Packet hop summary"
                    data-agent-hidden
                    collisionPadding={8}
                >
                    {({ payload }) => payload}
                </TooltipContent>
            </Tooltip>
        </>
    );
}
