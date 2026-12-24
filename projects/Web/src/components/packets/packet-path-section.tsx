"use client";

import { Button } from "@ui-sdk/react/button";
import {
    createPopoverController,
    Popover,
    PopoverClose,
    PopoverContent,
    PopoverDescription,
    PopoverTitle,
    PopoverTrigger,
} from "@ui-sdk/react/popover";
import { Radio, RadioGroup, RadioIndicator } from "@ui-sdk/react/radio";
import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import { Toggle } from "@ui-sdk/react/toggle";
import {
    createTooltipController,
    Tooltip,
    TooltipContent,
    TooltipTrigger,
} from "@ui-sdk/react/tooltip";
import { useState, type ReactNode } from "react";
import { NodeReference } from "../nodes/node-reference";
import { PanelIconButton, PanelSection } from "../ui/panel";
import { tooltipHoverDelay } from "../ui/tooltip-delay";
import { hopModel, type PacketPathCandidate, type PacketPathSelection } from "./packet-path-chain";
import {
    pathCandidateName,
    type Coordinates,
    type PathEndpoint,
    type PathInvestigation,
} from "./path-investigation";
import "./packet-path-section.css";

type Step = PathInvestigation["steps"][number];
type Props = {
    investigation: PathInvestigation;
    children?: ReactNode;
    heading?: "h2" | "h3" | "h4";
    source?: PathEndpoint;
    observer?: PathEndpoint;
    onShowEndpoint?: (point: Coordinates) => void;
    onInspectNode: (selection: PacketPathSelection) => void;
    map:
        | {
              onViewPath: () => void;
              onViewHop: (selection: PacketPathSelection) => void;
          }
        | {
              onFocusPath: () => void;
              onFocusHop: (selection: PacketPathSelection) => void;
          };
};

function Icon({ children }: { children: ReactNode }) {
    return (
        <svg
            className="ks-glyph"
            viewBox="0 0 24 24"
            fill="none"
            stroke="currentColor"
            strokeWidth="2"
            strokeLinecap="round"
            strokeLinejoin="round"
            aria-hidden="true"
        >
            {children}
        </svg>
    );
}

function ModeSwitch({ mode, setMode }: Pick<PathInvestigation, "mode" | "setMode">) {
    return (
        <SegmentedControl
            className="ks-path-modes"
            aria-label="Path layout"
            value={mode}
            onValueChange={(value) => {
                if (value === "horizontal" || value === "vertical") setMode(value);
            }}
        >
            {(["horizontal", "vertical"] as const).map((value) => {
                const label = value === "horizontal" ? "Horizontal path" : "Vertical path";
                return (
                    <Tooltip key={value} type="label" delay={tooltipHoverDelay}>
                        <TooltipTrigger
                            render={<SegmentedControlItem value={value} aria-label={label} />}
                        >
                            <span className="ks-visually-hidden">{label}</span>
                            <Icon>
                                {value === "horizontal" ? (
                                    <path d="M5 12h.01M12 12h.01M19 12h.01" strokeWidth="4" />
                                ) : (
                                    <path d="M9 5h12M9 12h12M9 19h12M3 5h1M3 12h1M3 19h1" />
                                )}
                            </Icon>
                        </TooltipTrigger>
                        <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                            {label}
                        </TooltipContent>
                    </Tooltip>
                );
            })}
        </SegmentedControl>
    );
}

function legDistance(km: number | undefined) {
    return km === undefined ? "—" : `+${km.toFixed(1)} km`;
}

function MapPin() {
    return (
        <Icon>
            <path d="M20 10c0 5-8 12-8 12S4 15 4 10a8 8 0 1 1 16 0Z" />
            <circle cx="12" cy="10" r="2.5" />
        </Icon>
    );
}

function Endpoint({
    endpoint: { name, coordinates },
    label,
    km,
    onShowEndpoint,
}: {
    endpoint: PathEndpoint;
    label: "Source" | "Observer";
    km?: number;
    onShowEndpoint?: Props["onShowEndpoint"];
}) {
    return (
        <li className="ks-path-endpoint">
            <span>{label}</span>
            <strong>
                {name}
                {!coordinates && " · No location"}
            </strong>
            {label === "Observer" && <span className="ks-path-leg">{legDistance(km)}</span>}
            {coordinates && onShowEndpoint && (
                <PanelIconButton
                    className="ks-path-point"
                    label={`Focus ${label.toLowerCase()} on map: ${name}`}
                    onClick={() => onShowEndpoint(coordinates)}
                >
                    <MapPin />
                </PanelIconButton>
            )}
        </li>
    );
}

function CandidatePicker({
    step,
    number,
    onChoose,
    onInspect,
}: {
    step: Step;
    number: number;
    onChoose: (candidate?: PacketPathCandidate) => void;
    onInspect: (candidate: PacketPathCandidate) => void;
}) {
    const { hop, active, manual } = step;
    const { total, detail } = hopModel(hop);
    const [showEvidence, setShowEvidence] = useState(false);
    return (
        <>
            <div className="ks-path-picker-heading">
                <PopoverTitle render={<h3 />} className="ks-path-title">
                    Hop {number} · {hop.prefix}
                </PopoverTitle>
                {total > 0 && (
                    <Toggle pressed={showEvidence} onPressedChange={setShowEvidence}>
                        <Icon>
                            <path d="M3 5h18M3 11h7M3 17h5M19 18l3 3" />
                            <circle cx="16" cy="15" r="4" />
                        </Icon>
                        Evidence
                    </Toggle>
                )}
                {manual && (
                    <Tooltip type="description" delay={tooltipHoverDelay}>
                        <TooltipTrigger render={<PopoverClose onClick={() => onChoose()} />}>
                            Reset
                        </TooltipTrigger>
                        <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                            Restore the preferred candidate
                        </TooltipContent>
                    </Tooltip>
                )}
                <Tooltip type="label" delay={tooltipHoverDelay}>
                    <TooltipTrigger
                        render={
                            <PopoverClose
                                aria-label="Close"
                                className="ks-path-dismiss"
                                data-initial-focus={total ? undefined : ""}
                            />
                        }
                    >
                        <Icon>
                            <path d="M6 6l12 12M18 6 6 18" />
                        </Icon>
                    </TooltipTrigger>
                    <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                        Close
                    </TooltipContent>
                </Tooltip>
                <PopoverDescription className="ks-path-detail">{detail}</PopoverDescription>
            </div>
            {total > 0 && (
                <RadioGroup
                    className="ks-path-options"
                    aria-label={`Active candidate for hop ${number}`}
                    value={active?.publicKey ?? null}
                    onValueChange={(value) =>
                        onChoose(hop.candidates.find((item) => item.publicKey === value))
                    }
                >
                    {hop.candidates.map((candidate) => {
                        const { publicKey, confidence, assessment, reason } = candidate;
                        const name = pathCandidateName(candidate);
                        const preferred = publicKey === hop.preferredPublicKey;
                        const reasons = candidate.reasons ?? (reason ? [reason] : []);
                        return (
                            <div key={publicKey} className="ks-path-option">
                                <label>
                                    <Radio
                                        value={publicKey}
                                        data-initial-focus={
                                            active?.publicKey === publicKey ||
                                            (!active && candidate === hop.candidates[0])
                                                ? ""
                                                : undefined
                                        }
                                    >
                                        <RadioIndicator />
                                    </Radio>
                                    <NodeReference
                                        name={name}
                                        role={candidate.role ?? "NONE"}
                                        observer={candidate.observer}
                                        linked={false}
                                    />
                                    <span className="ks-path-confidence">
                                        <strong
                                            data-tone={confidence === "Strong" ? "green" : "amber"}
                                        >
                                            {confidence}
                                        </strong>
                                        {preferred && <span>Preferred</span>}
                                    </span>
                                </label>
                                <PanelIconButton
                                    label={`Open Node overview for ${name}`}
                                    onClick={() => onInspect(candidate)}
                                >
                                    <Icon>
                                        <path d="m9 6 6 6-6 6" />
                                    </Icon>
                                </PanelIconButton>
                                {showEvidence && (reasons.length > 0 || assessment) && (
                                    <ul
                                        className="ks-path-evidence"
                                        aria-label={`Evidence for ${name}`}
                                    >
                                        {assessment?.selected && <li>Assessment pick</li>}
                                        {reasons.map((item) => (
                                            <li key={item}>{item}</li>
                                        ))}
                                        {assessment && <li>Support: {assessment.supportCount}</li>}
                                    </ul>
                                )}
                            </div>
                        );
                    })}
                </RadioGroup>
            )}
        </>
    );
}

export function PacketPathSection({
    investigation,
    children,
    heading: Heading = "h4",
    source,
    observer,
    onShowEndpoint,
    onInspectNode,
    map,
}: Props) {
    const { mode, setMode, steps, observerLegKm, totalKm, minimum, choose } = investigation;
    const [picker] = useState(() => createPopoverController<number>());
    const [tooltip] = useState(() => createTooltipController<string>());
    const vertical = mode === "vertical";
    const canFocus =
        source?.coordinates ||
        observer?.coordinates ||
        steps.some(({ active }) => active?.coordinates);

    if (children && !steps.length && !source && !observer)
        return (
            <PanelSection
                className="ks-path-section"
                aria-label="Path"
                title={<Heading>Path</Heading>}
            >
                {children}
            </PanelSection>
        );

    function focusHop(index: number, candidate?: PacketPathCandidate) {
        if ("onFocusHop" in map && candidate?.coordinates) {
            map.onFocusHop({ hop: steps[index].hop, hopNumber: index + 1, candidate });
        }
    }

    return (
        <PanelSection
            className="ks-path-section"
            aria-label="Path"
            title={<Heading>Path</Heading>}
            trailing={
                <div className="ks-path-toolbar">
                    <ModeSwitch mode={mode} setMode={setMode} />
                    {"onViewPath" in map ? (
                        <PanelIconButton
                            label="View path on map"
                            tooltip={!canFocus ? "No path locations available" : undefined}
                            disabled={!canFocus}
                            onClick={map.onViewPath}
                        >
                            <Icon>
                                <path d="m3 6 6-3 6 3 6-3v15l-6 3-6-3-6 3zM9 3v15M15 6v15" />
                            </Icon>
                        </PanelIconButton>
                    ) : (
                        <PanelIconButton
                            label="Focus path"
                            tooltip={!canFocus ? "No path locations available" : undefined}
                            disabled={!canFocus}
                            onClick={map.onFocusPath}
                        >
                            <Icon>
                                <circle cx="12" cy="12" r="8" />
                                <circle cx="12" cy="12" r="2" />
                                <path d="M12 1v4M12 19v4M1 12h4M19 12h4" />
                            </Icon>
                        </PanelIconButton>
                    )}
                </div>
            }
        >
            {children}
            <p className="ks-path-total" role="status">
                {totalKm === undefined ? (
                    "Distance unavailable"
                ) : (
                    <>
                        {minimum ? "Minimum" : "Estimated"} distance:{" "}
                        <strong>{minimum ? Math.floor(totalKm) : totalKm.toFixed(1)} km</strong>
                    </>
                )}
            </p>
            <ol className={vertical ? "ks-path-rows" : "ks-hop-chain"} aria-label="Packet path">
                {vertical && source && (
                    <Endpoint label="Source" endpoint={source} onShowEndpoint={onShowEndpoint} />
                )}
                {steps.map(({ hop, active, manual, legKm }, index) => {
                    const { total, empty, tone, state, evidence } = hopModel(hop);
                    const alternatives = total > 1 ? `+${total - 1}` : "";
                    const excluded = state === "Excluded by policy";
                    const name =
                        active?.name ??
                        hop.candidateNote ??
                        (empty ? "No candidates" : "Choose candidate");
                    const choice = active
                        ? ` · ${manual ? "Manual choice" : "Automatic"}${active.coordinates ? "" : " · No location"}`
                        : "";
                    const chip = {
                        className: "ks-path-hop",
                        "data-indicator": "count-horizontal",
                        "data-empty": empty ? "" : undefined,
                        "data-tone": tone,
                    };
                    const prefix = (
                        <>
                            <code className="ks-hop-prefix">{hop.prefix}</code>
                            {alternatives && <span className="ks-hop-count">{alternatives}</span>}
                            {manual && (
                                <Icon>
                                    <path d="M3 21l5-1L21 7l-4-4L4 16zM14 6l4 4" />
                                </Icon>
                            )}
                        </>
                    );
                    return (
                        <li key={hop.id}>
                            <TooltipTrigger
                                controller={tooltip}
                                payload={
                                    excluded
                                        ? `${hop.prefix} · ${state}`
                                        : `${hop.prefix} · ${state} · ${name}${choice}`
                                }
                                render={
                                    <PopoverTrigger
                                        controller={picker}
                                        payload={index}
                                        render={<Button />}
                                    />
                                }
                                {...(vertical ? { className: "ks-path-row" } : chip)}
                                data-hop-id={hop.id}
                                aria-label={
                                    excluded
                                        ? `Inspect hop ${index + 1}: ${hop.prefix}, ${state}, ${evidence}`
                                        : vertical
                                          ? undefined
                                          : `Inspect hop ${index + 1}: ${hop.prefix}${alternatives ? ` ${alternatives}` : ""}, ${state}, ${evidence}, ${name}${choice}`
                                }
                            >
                                {vertical ? (
                                    <>
                                        <span className="ks-visually-hidden">Inspect hop </span>
                                        <span className="ks-path-number">{index + 1}.</span>
                                        <span {...chip}>{prefix}</span>
                                        <span className="ks-path-name">
                                            {excluded ? state : name}
                                        </span>
                                        <span className="ks-path-leg">{legDistance(legKm)}</span>
                                        <span className="ks-visually-hidden">
                                            {legKm === undefined && " Distance unavailable"}
                                            {choice}, {state}, {evidence}
                                        </span>
                                        <Icon>
                                            <path d="m6 9 6 6 6-6" />
                                        </Icon>
                                    </>
                                ) : (
                                    prefix
                                )}
                            </TooltipTrigger>
                            {vertical && (
                                <PanelIconButton
                                    className="ks-path-point"
                                    label={`Focus hop ${index + 1} on map${active ? `: ${active.name}` : ""}`}
                                    tooltip={
                                        !active
                                            ? "No active candidate"
                                            : !active.coordinates
                                              ? "No location for this candidate"
                                              : undefined
                                    }
                                    disabled={!active?.coordinates}
                                    onClick={() => {
                                        if (!active?.coordinates) return;
                                        const selection = {
                                            hop,
                                            hopNumber: index + 1,
                                            candidate: active,
                                        };
                                        if ("onViewHop" in map) map.onViewHop(selection);
                                        else map.onFocusHop(selection);
                                    }}
                                >
                                    <MapPin />
                                </PanelIconButton>
                            )}
                        </li>
                    );
                })}
                {vertical && observer && (
                    <Endpoint
                        label="Observer"
                        endpoint={observer}
                        km={observerLegKm}
                        onShowEndpoint={onShowEndpoint}
                    />
                )}
            </ol>
            <Popover
                controller={picker}
                onOpenChangeComplete={(open) => {
                    const index = picker.getPayload();
                    if (open && index !== undefined) focusHop(index, steps[index]?.active);
                }}
                onPayloadChange={(index) => {
                    if (picker.isOpen() && typeof index === "number")
                        focusHop(index, steps[index]?.active);
                }}
            >
                <PopoverContent<number>
                    className="ks-path-popover ks-path-picker"
                    align="start"
                    sideOffset={6}
                    collisionPadding={8}
                    keepMounted
                    initialFocus="[data-initial-focus]"
                >
                    {({ payload: index }) => {
                        if (index === undefined || !steps[index])
                            return <PopoverTitle>Path candidates</PopoverTitle>;
                        const step = steps[index];
                        const { hop } = step;
                        return (
                            <CandidatePicker
                                key={hop.id}
                                step={step}
                                number={index + 1}
                                onChoose={(candidate) => {
                                    choose(hop, candidate);
                                    focusHop(
                                        index,
                                        candidate ??
                                            hop.candidates.find(
                                                (item) => item.publicKey === hop.preferredPublicKey,
                                            ),
                                    );
                                }}
                                onInspect={(candidate) => {
                                    picker.close();
                                    onInspectNode({ hop, hopNumber: index + 1, candidate });
                                }}
                            />
                        );
                    }}
                </PopoverContent>
            </Popover>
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
        </PanelSection>
    );
}
