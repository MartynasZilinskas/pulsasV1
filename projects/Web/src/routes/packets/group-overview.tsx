"use client";

import { Link } from "@tanstack/react-router";
import {
    Accordion,
    AccordionHeader,
    AccordionItem,
    AccordionPanel,
    AccordionTrigger,
} from "@ui-sdk/react/accordion";
import { Avatar, AvatarFallback } from "@ui-sdk/react/avatar";
import { Button } from "@ui-sdk/react/button";
import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import { Fragment, useEffect, useRef, type ComponentProps, type ReactNode, type Ref } from "react";
import { NodeReference } from "../../components/nodes/node-reference";
import { repeatLabel } from "../../components/packets/packet-group-row";
import { Arrival, ArrivalHint, PacketIdentity } from "../../components/packets/packet-identity";
import { PacketSummaryContent } from "../../components/packets/packet-summary";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { ReceptionObserver, receptionSignal } from "../../components/packets/reception-observer";
import { Callout } from "../../components/ui/callout";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { PanelSection } from "../../components/ui/panel";
import type { PacketGroup } from "../../receptions/packet-groups";
import { useGroupEvidence, useGroupReceptions, type usePacketSummary } from "./use-group-evidence";
import "../../components/packets/reception-facts.css";
import "./group-overview.css";

type Evidence = ReturnType<typeof useGroupEvidence>;
type EvidencePath = Evidence["paths"]["items"][number];
type OpenReception = (id: string, pathKey: string) => void;

type RefreshState = { refreshing: boolean; retryRefresh?: () => void };

export function GroupRefresh({
    refreshing,
    retry,
    label = "packet groups",
}: {
    refreshing?: boolean;
    retry?: () => void;
    label?: string;
}) {
    if (!refreshing && !retry) return null;
    return (
        <span className="group-refresh group-meta">
            <span role="status">
                {refreshing ? `Refreshing ${label}…` : `Couldn’t refresh ${label}.`}
            </span>
            {retry && (
                <Button
                    className="ks-reception-step"
                    aria-label={`Retry refreshing ${label}`}
                    disabled={refreshing}
                    focusableWhenDisabled
                    onClick={retry}
                >
                    Retry
                </Button>
            )}
        </span>
    );
}

export function ParentGroup({
    group,
    matching = false,
    onView,
    inInspector = false,
    refreshing,
    retryRefresh,
}: {
    group: PacketGroup;
    matching?: boolean;
    onView: () => void;
    inInspector?: boolean;
} & RefreshState) {
    const { receptionCount, pathCount } = matching ? group : group.full;
    const viewGroup = (
        <Button
            className="ks-reception-step packets-view-overview group-parent-link"
            onClick={onView}
        >
            View packet group <LucideGlyph name="arrow-up-right" />
        </Button>
    );
    return (
        <section className="reception-packet-section" aria-label="Packet group">
            {inInspector && (
                <div className="reception-packet-section-heading">
                    <h4>Packet group</h4>
                    {viewGroup}
                </div>
            )}
            <code className="packet-group-alias">{group.displayAlias}</code>
            <p className="reception-packet-note">
                {matching && "Matching: "}
                {receptionCount} {receptionCount === 1 ? "reception" : "receptions"} · {pathCount}{" "}
                {pathCount === 1 ? "path" : "paths"}
                {retryRefresh ? (
                    <GroupRefresh
                        refreshing={refreshing}
                        retry={retryRefresh}
                        label="parent group"
                    />
                ) : (
                    <span role="status" className="ks-visually-hidden">
                        {refreshing && "Refreshing parent group…"}
                    </span>
                )}
            </p>
            {!inInspector && viewGroup}
        </section>
    );
}

export function PageStatus({
    page,
    label,
    expectedCount,
}: {
    page: Pick<
        Evidence["paths"],
        "loading" | "refreshing" | "error" | "more" | "retry" | "loadMore"
    > & {
        items: readonly unknown[];
    };
    label: string;
    expectedCount?: number;
}) {
    if (page.refreshing && !page.more) {
        if (expectedCount !== undefined && page.items.length)
            return (
                <span role="status" className="ks-visually-hidden">
                    Refreshing {label}…
                </span>
            );
        return <GroupRefresh refreshing label={label} />;
    }
    if (page.error && !page.refreshing)
        return (
            <div className="group-page-state">
                <span role="status">Couldn’t load {label}.</span>
                <Button
                    className="ks-reception-step"
                    aria-label={`Retry loading ${label}`}
                    onClick={page.retry}
                >
                    Retry
                </Button>
            </div>
        );
    if (page.more) {
        const remaining = expectedCount === undefined ? 0 : expectedCount - page.items.length;
        const suffix = remaining > 0 ? ` (${remaining} left)` : "";
        const compact = label === "paths" && expectedCount !== undefined;
        const status = page.refreshing
            ? `Refreshing ${label}…`
            : page.loading
              ? `Loading ${label}…`
              : null;
        return (
            <Button
                className="ks-reception-step group-load"
                aria-label={compact && !status ? `Load more paths${suffix}` : undefined}
                onClick={page.loadMore}
                disabled={page.loading || page.refreshing}
                focusableWhenDisabled
            >
                {status ?? (compact ? `Load more${suffix}` : `Load more ${label}${suffix}`)}
            </Button>
        );
    }
    if (page.loading && !page.items.length && expectedCount) {
        // GroupOverview requests at most 20 rows per connection on its first page.
        const count = Math.min(expectedCount, 20);
        return (
            <div className="group-placeholders" data-kind={label} role="status">
                <span className="ks-visually-hidden">Loading {label}…</span>
                {Array.from({ length: count }, (_, index) => (
                    <div className="group-placeholder" key={index} aria-hidden="true" />
                ))}
            </div>
        );
    }
    if (page.loading || !page.items.length)
        return (
            <p role="status" className="group-page-state">
                {page.loading ? `Loading ${label}…` : `No ${label} available.`}
            </p>
        );
    return null;
}

function Repeat({ count }: { count: number }) {
    return count > 0 ? (
        <span className="packet-group-warning" data-tone="amber">
            <span aria-hidden="true">⚠ </span>
            {repeatLabel(count)}
        </span>
    ) : null;
}

function PrefixWarning({ path, callout = false }: { path: EvidencePath; callout?: boolean }) {
    if (path.kind !== "flood" && path.kind !== "direct") return null;
    if (new Set(path.prefixes).size === path.prefixes.length) return null;
    return callout ? (
        <Callout title="Repeated prefix">
            The path may loop back to the same node, or different nodes may share this prefix.
        </Callout>
    ) : (
        <span className="group-meta">Repeated prefix · possible loop or prefix collision</span>
    );
}

export function PathLabel({ path, compact = false }: { path: EvidencePath; compact?: boolean }) {
    if (path.kind === "unknown") return <>Unknown path</>;
    if (path.kind === "trace")
        return (
            <>
                TRACE progress
                {path.progressLength !== null &&
                    ` · ${path.progressLength} ${path.progressLength === 1 ? "sample" : "samples"}`}
                {!compact && path.width !== null && (
                    <span className="group-meta">{path.width}-byte width</span>
                )}
            </>
        );
    const flood = path.kind === "flood";
    const empty = flood ? "No recorded hops" : "No remaining hops";
    if (compact) {
        if (!path.prefixes.length) return <>{flood ? "Direct" : empty}</>;
        return (
            <>
                <span className="group-hop-count">
                    {path.prefixes.length}H{!flood && " remaining"}
                </span>{" "}
                <span className="group-path-hops" data-tone="neutral">
                    {path.prefixes.map((prefix, index) => (
                        <Fragment key={`${index}:${prefix}`}>
                            {index > 0 && " "}
                            <code>{prefix}</code>
                        </Fragment>
                    ))}
                </span>
            </>
        );
    }
    return (
        <>
            <code>{path.prefixes.length ? path.prefixes.join(" → ") : empty}</code>
            <span className="group-meta">
                {flood ? "Flood history" : "Direct remaining route"}
                {path.width !== null && ` · ${path.width}-byte prefixes`}
            </span>
            <PrefixWarning path={path} />
        </>
    );
}

function ReceptionMetrics({
    reception,
    now,
}: {
    reception: ReturnType<typeof useGroupReceptions>["items"][number];
    now: string;
}) {
    const signal = receptionSignal(reception);
    return (
        <span className="group-reception-metrics group-meta">
            <span>
                <span className={reception.rssi === null ? undefined : "group-metric-label"}>
                    RSSI
                </span>{" "}
                {signal.rssi}
            </span>
            <span>
                <span className={reception.snr === null ? undefined : "group-metric-label"}>
                    SNR
                </span>{" "}
                {signal.snr}
            </span>
            <Arrival value={reception.arrivedAt} now={now} />
        </span>
    );
}

export function PathReceptions({
    id,
    full,
    pathKey,
    selected,
    onReception,
    now,
    receptionCount,
}: {
    now?: string;
    receptionCount?: number;
    id: string;
    full: boolean;
    pathKey: string;
    selected?: string;
    onReception: OpenReception;
}) {
    const page = useGroupReceptions(id, full, pathKey);
    const inInspector = now !== undefined;
    const current = useRef<HTMLButtonElement>(null);
    const loaded = page.items.some((item) => item.id === selected);
    useEffect(() => {
        const button = current.current;
        if (!loaded || !button) return;
        const active = button.ownerDocument.activeElement;
        if (active?.matches("[data-region-code]")) return;
        if (
            active?.matches("[data-group-title]") &&
            button.closest(".ks-reception-details")?.contains(active)
        )
            button.focus({ preventScroll: true });
        button.scrollIntoView({ block: "nearest" });
    }, [loaded, selected]);
    return (
        <>
            {page.items.map((rx) => (
                <Button
                    key={rx.id}
                    ref={rx.id === selected ? current : undefined}
                    className="group-evidence-link group-reception"
                    aria-current={rx.id === selected || undefined}
                    aria-description={
                        inInspector && rx.observerKey
                            ? `Observer public key: ${rx.observerKey}`
                            : undefined
                    }
                    data-wire-match={rx.matchesWire || undefined}
                    onClick={() => onReception(rx.id, pathKey)}
                >
                    {inInspector ? (
                        <>
                            <span className="ks-visually-hidden">Open reception by </span>
                            <ReceptionObserver {...rx} />
                            <ReceptionMetrics reception={rx} now={now} />
                        </>
                    ) : (
                        <>
                            <span className="group-line">
                                <strong>{rx.observer}</strong>
                                <span>
                                    {rx.region} <span aria-hidden="true">›</span>
                                </span>
                            </span>
                            <span className="group-line">
                                <Arrival value={rx.arrivedAt} />
                                <code>{rx.code}</code>
                            </span>
                            <span className="group-meta">
                                RSSI {rx.rssi === null ? "unknown" : `${rx.rssi} dBm`} · SNR{" "}
                                {rx.snr === null ? "unknown" : `${rx.snr} dB`}
                            </span>
                        </>
                    )}
                    {rx.matchesWire && <strong>Matching wire packet</strong>}
                    {full && !rx.matchesSelection && (
                        <span className="group-meta">Outside current filters or search</span>
                    )}
                    {rx.possibleRepeat && (
                        <span data-tone="amber" className="packet-group-warning">
                            ⚠ Possible repeat
                            {rx.observerPathReceptionCount !== null &&
                                ` · ${rx.observerPathReceptionCount} receptions on this path by ${inInspector ? "this observer" : rx.observer}`}
                        </span>
                    )}
                </Button>
            ))}
            <PageStatus page={page} label="receptions" expectedCount={receptionCount} />
        </>
    );
}

const graphemes = new Intl.Segmenter(undefined, { granularity: "grapheme" });

export function GroupSummary({
    row,
    message,
    channelHash,
    advertNodeId,
    advertPublicKey,
    advertSignatureWarning,
    messageRef,
}: Partial<ReturnType<typeof usePacketSummary>> & {
    row: PacketTableRow;
    messageRef?: Ref<HTMLSpanElement>;
}) {
    if (message || (row.packetType === "0x05" && channelHash)) {
        const sender = message?.claimedSenderName?.trim();
        const preview = message && (
            <span className="group-message">
                <Avatar aria-hidden="true" data-tone="blue">
                    <AvatarFallback>
                        {sender
                            ? graphemes.segment(sender).containing(0)?.segment.toUpperCase()
                            : "?"}
                    </AvatarFallback>
                </Avatar>
                <span>
                    <strong>
                        <bdi>{sender || "Unknown sender"}</bdi>
                    </strong>
                    <span className="group-message-text" dir="auto" ref={messageRef}>
                        {message.text}
                    </span>
                </span>
            </span>
        );
        if (message?.channel)
            return (
                <Link
                    className="group-summary"
                    to="/channels"
                    search={{ channel: message.channel.id, message: message.id }}
                >
                    <span className="group-line">
                        <strong>
                            <span className="ks-visually-hidden">Open message in </span>
                            <bdi>{message.channel.name}</bdi>
                        </strong>
                        <LucideGlyph name="arrow-up-right" />
                    </span>
                    {preview}
                </Link>
            );
        return (
            <div className="group-summary">
                <span className="ks-badge" data-tone="amber">
                    <span className="ks-visually-hidden">Unresolved </span>
                    <span>{channelHash ? `Channel hash ${channelHash}` : "Unknown channel"}</span>
                </span>
                {preview}
            </div>
        );
    }
    if (typeof row.summary !== "string" && "role" in row.summary) {
        const { role, name } = row.summary;
        const identity = (
            <NodeReference
                name={name || "Unnamed node"}
                publicKey={advertPublicKey}
                role={role}
                avatar
                linked={!!advertNodeId}
            />
        );
        return advertNodeId ? (
            <Link
                className="group-summary group-advert"
                to="/nodes/$nodeId"
                params={{ nodeId: advertNodeId }}
            >
                <span className="ks-visually-hidden">View node </span>
                {identity}
            </Link>
        ) : (
            <div className="group-summary group-advert">
                {identity}
                {advertSignatureWarning && (
                    <span className="packet-group-warning" data-tone="amber">
                        <span aria-hidden="true">⚠ </span>Signature: {advertSignatureWarning}
                    </span>
                )}
            </div>
        );
    }
    return (
        <div className="group-summary">
            <PacketSummaryContent summary={row.summary || "No summary available."} />
        </div>
    );
}

function PathRow({ path, colors }: { path: EvidencePath; colors: Evidence["paths"]["colors"] }) {
    const color = colors?.get(path.key);
    return (
        <AccordionHeader render={<h5 />} className="group-path-row">
            <AccordionTrigger className="group-evidence-link group-path">
                {colors && (
                    <span
                        className="group-path-dot"
                        aria-hidden="true"
                        style={
                            color && {
                                backgroundColor: `light-dark(${color.light}, ${color.dark})`,
                            }
                        }
                    />
                )}
                <span className="group-path-label">
                    <PathLabel path={path} compact />
                </span>{" "}
                <span className="group-path-count">
                    {path.possibleRepeatCount > 0 && (
                        <span className="packet-group-warning" data-tone="amber">
                            <span aria-hidden="true">⚠ </span>
                            <span className="ks-visually-hidden">
                                {repeatLabel(path.possibleRepeatCount)}{" "}
                            </span>
                        </span>
                    )}
                    {path.receptionCount} Rx
                </span>
            </AccordionTrigger>
        </AccordionHeader>
    );
}

function RegionTable({
    regions,
    summary,
    now,
    onReception,
}: Pick<Evidence, "regions" | "summary"> & { now: string; onReception: OpenReception }) {
    if (!regions.items.length) return null;
    return (
        <table className="group-region-table" aria-label="First receptions by region">
            <thead>
                <tr>
                    <th scope="col">
                        <span role="heading" aria-level={4}>
                            Regions
                        </span>
                    </th>
                    <th scope="col" aria-label="Receptions">
                        <span>Receptions</span>
                        <span aria-hidden="true">Rx</span>
                    </th>
                    <th scope="col">First arrival</th>
                </tr>
            </thead>
            <tbody>
                {regions.items.map((region, index) => (
                    <tr key={region.code}>
                        <th scope="row">
                            <Button
                                data-region-code={region.code}
                                aria-label={`Open first reception in ${region.code}, ${region.receptionCount} ${region.receptionCount === 1 ? "reception" : "receptions"}`}
                                onClick={(event) => {
                                    // Agent and touch presses can leave focus on a different row.
                                    event.currentTarget.focus({ preventScroll: true });
                                    onReception(region.firstReceptionId, "");
                                }}
                            >
                                {region.code}
                                <span aria-hidden="true">›</span>
                            </Button>
                        </th>
                        <td>{region.receptionCount}</td>
                        <td>
                            <ArrivalHint
                                value={region.firstArrivedAt}
                                first={summary.firstArrivedAt}
                                now={now}
                                label={`${region.code} first arrival`}
                                alwaysOffset={index > 0}
                            />
                        </td>
                    </tr>
                ))}
            </tbody>
        </table>
    );
}

function WorkspaceGroupSection({
    title,
    trailing,
    children,
    ...props
}: ComponentProps<typeof PanelSection>) {
    return (
        <section {...props}>
            {trailing ? (
                <div className="group-line group-section-heading">
                    {title}
                    {trailing}
                </div>
            ) : (
                title
            )}
            {children}
        </section>
    );
}

export function GroupOverview({
    row,
    now,
    onReception,
    onMap,
    refreshing,
    retryRefresh,
    completeGroup = false,
    messageContext,
    groupAction,
}: {
    row: PacketTableRow;
    now: string;
    onReception: OpenReception;
    onMap?: () => void;
    completeGroup?: boolean;
    messageContext?: ReactNode;
    groupAction?: ReactNode;
} & RefreshState) {
    const {
        full,
        canChangeScope,
        setFull,
        summary,
        message,
        channelHash,
        advertNodeId,
        advertPublicKey,
        advertSignatureWarning,
        paths,
        regions,
        selectedPath,
        selectedReception,
        selectPath,
    } = useGroupEvidence(row, completeGroup);
    const matching = row.group!;
    const showScope =
        canChangeScope && (full || matching.receptionCount !== matching.fullReceptionCount);
    const Section = completeGroup ? PanelSection : WorkspaceGroupSection;
    return (
        <section
            className="packet-group-overview"
            aria-label="Packet group"
            data-overview-group={row.id}
            data-complete-group={completeGroup ? "" : undefined}
        >
            <PacketIdentity row={row} group={summary} now={now} inspector={completeGroup} />
            <Section
                aria-label="Summary"
                title={
                    <h4 className={completeGroup ? undefined : "group-section-heading"}>Summary</h4>
                }
            >
                {messageContext ?? (
                    <GroupSummary
                        row={row}
                        message={message}
                        channelHash={channelHash}
                        advertNodeId={advertNodeId}
                        advertPublicKey={advertPublicKey}
                        advertSignatureWarning={advertSignatureWarning}
                    />
                )}
            </Section>
            {showScope && (
                <SegmentedControl
                    aria-label="Group evidence"
                    className="packets-segments"
                    value={full ? "full" : "matching"}
                    onValueChange={(scope) => {
                        if (scope) setFull(scope === "full");
                    }}
                >
                    <SegmentedControlItem value="matching">
                        Matching {matching.receptionCount}
                    </SegmentedControlItem>
                    <SegmentedControlItem value="full">
                        All {matching.fullReceptionCount}
                    </SegmentedControlItem>
                </SegmentedControl>
            )}
            <GroupRefresh refreshing={refreshing} retry={retryRefresh} label="group" />
            {showScope && !full && !matching.receptionCount && matching.fullReceptionCount > 0 && (
                <div className="group-page-state">
                    <span role="status">No receptions match the current filters or search.</span>
                    <Button className="ks-reception-step" onClick={() => setFull(true)}>
                        Show all receptions
                    </Button>
                </div>
            )}
            <Section
                aria-label="Regions"
                className="group-regions"
                title={completeGroup && regions.items.length ? undefined : <h4>Regions</h4>}
                trailing={!completeGroup && <span className="group-meta">First arrival</span>}
            >
                {completeGroup ? (
                    <RegionTable
                        regions={regions}
                        summary={summary}
                        now={now}
                        onReception={onReception}
                    />
                ) : (
                    regions.items.map((region) => (
                        <div className="group-region" key={region.code}>
                            <Button
                                className="group-evidence-link group-line"
                                onClick={() => onReception(region.firstReceptionId, "")}
                            >
                                <span>
                                    <span className="ks-visually-hidden">
                                        Open first reception in{" "}
                                    </span>
                                    <strong>{region.code}</strong> <span aria-hidden="true">›</span>
                                </span>
                                <span>{region.receptionCount} Rx</span>
                            </Button>
                            <ArrivalHint
                                value={region.firstArrivedAt}
                                first={summary.firstArrivedAt}
                                now={now}
                                label={`${region.code} first arrival`}
                            />
                        </div>
                    ))
                )}
                <PageStatus page={regions} label="regions" expectedCount={summary.regionCount} />
            </Section>
            <Section
                aria-label="Observations"
                className="group-observations"
                title={<h4>Observations</h4>}
                trailing={
                    groupAction ??
                    (onMap && (
                        <Button
                            className="ks-reception-step packets-view-overview panel-section-action"
                            onClick={onMap}
                        >
                            View on map <LucideGlyph name="arrow-up-right" />
                        </Button>
                    ))
                }
            >
                {summary.unknownPathReceptionCount > 0 && (
                    <p className="group-meta">
                        {summary.unknownPathReceptionCount} Rx with unknown paths
                    </p>
                )}
                {!completeGroup && <Repeat count={summary.possibleRepeatCount} />}
                <Accordion
                    aria-label="Path receptions"
                    value={selectedPath ? [selectedPath] : []}
                    onValueChange={(keys) => selectPath(keys[0])}
                >
                    {paths.items.map((path) => (
                        <AccordionItem key={path.key} value={path.key}>
                            <PathRow path={path} colors={paths.colors} />
                            <AccordionPanel className="group-path-details">
                                {selectedPath === path.key && (
                                    <>
                                        <PrefixWarning path={path} callout />
                                        {!completeGroup && (
                                            <Repeat count={path.possibleRepeatCount} />
                                        )}
                                        <PathReceptions
                                            id={row.id}
                                            pathKey={path.key}
                                            full={full}
                                            now={now}
                                            receptionCount={path.receptionCount}
                                            selected={selectedReception}
                                            onReception={onReception}
                                        />
                                    </>
                                )}
                            </AccordionPanel>
                        </AccordionItem>
                    ))}
                </Accordion>
                <PageStatus
                    page={paths}
                    label="paths"
                    expectedCount={
                        summary.pathCount + Number(summary.unknownPathReceptionCount > 0)
                    }
                />
            </Section>
        </section>
    );
}
