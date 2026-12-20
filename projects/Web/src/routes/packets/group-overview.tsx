import {
    Accordion,
    AccordionHeader,
    AccordionItem,
    AccordionPanel,
    AccordionTrigger,
} from "@ui-sdk/react/accordion";
import { Button } from "@ui-sdk/react/button";
import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import { useEffect, useRef } from "react";
import { evidenceCount, repeatLabel } from "../../components/packets/packet-group-row";
import { PacketSummaryContent } from "../../components/packets/packet-summary";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { PacketTypeBadge } from "../../components/packets/packet-type-badge";
import { RouteBadge } from "../../components/packets/route-badge";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { routes } from "../../receptions/packet-data";
import type { PacketGroup } from "../../receptions/packet-groups";
import { trafficTimeZone, trafficTimeZoneLabel } from "./packet-traffic-receptions";
import { useGroupEvidence, useGroupReceptions } from "./use-group-evidence";
import "./group-overview.css";

type Evidence = ReturnType<typeof useGroupEvidence>;
type EvidencePath = Evidence["paths"]["items"][number];
type OpenReception = (id: string, pathKey: string) => void;

const timestamp = createTimestampFormatter(trafficTimeZone);
const clock = new Intl.DateTimeFormat("en-GB", { timeZone: trafficTimeZone, timeStyle: "medium" });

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
    onView,
    refreshing,
    retryRefresh,
}: { group: PacketGroup; onView: () => void } & RefreshState) {
    return (
        <section className="reception-packet-section" aria-label="Packet group">
            <code className="packet-group-alias">{group.displayAlias}</code>
            <p className="reception-packet-note">
                {group.fullReceptionCount}{" "}
                {group.fullReceptionCount === 1 ? "reception" : "receptions"} ·{" "}
                {group.fullPathCount} {group.fullPathCount === 1 ? "path" : "paths"}
                <GroupRefresh refreshing={refreshing} retry={retryRefresh} label="parent group" />
            </p>
            <Button
                className="ks-reception-step packets-view-overview group-parent-link"
                onClick={onView}
            >
                View packet group <LucideGlyph name="arrow-up-right" />
            </Button>
        </section>
    );
}

function Arrival({ value, compact = false }: { value: string; compact?: boolean }) {
    const instant = Date.parse(value);
    const label = timestamp.format(instant);
    return (
        <time dateTime={value} title={label} aria-label={label}>
            {compact ? clock.format(instant) : label}
        </time>
    );
}

export function PageStatus({
    page,
    label,
}: {
    page: Pick<
        Evidence["paths"],
        "loading" | "refreshing" | "error" | "more" | "retry" | "loadMore"
    > & {
        items: readonly unknown[];
    };
    label: string;
}) {
    if (page.refreshing && !page.more) return <GroupRefresh refreshing label={label} />;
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
    if (page.more)
        return (
            <Button
                className="ks-reception-step group-load"
                onClick={page.loadMore}
                disabled={page.loading || page.refreshing}
                focusableWhenDisabled
            >
                {page.refreshing
                    ? `Refreshing ${label}…`
                    : page.loading
                      ? `Loading ${label}…`
                      : `Load more ${label}`}
            </Button>
        );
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

export function PathLabel({ path }: { path: EvidencePath }) {
    if (path.kind === "unknown") return <>Unknown path</>;
    if (path.kind === "trace")
        return (
            <>
                TRACE progress
                {path.progressLength !== null &&
                    ` · ${path.progressLength} ${path.progressLength === 1 ? "sample" : "samples"}`}
                {path.width !== null && <span className="group-meta">{path.width}-byte width</span>}
            </>
        );
    const flood = path.kind === "flood";
    const empty = flood ? "No recorded hops" : "No remaining hops";
    return (
        <>
            <code>{path.prefixes.length ? path.prefixes.join(" → ") : empty}</code>
            <span className="group-meta">
                {flood ? "Flood history" : "Direct remaining route"}
                {path.width !== null && ` · ${path.width}-byte prefixes`}
            </span>
            {new Set(path.prefixes).size < path.prefixes.length && (
                <span className="group-meta">
                    Repeated prefix · possible loop or prefix collision
                </span>
            )}
        </>
    );
}

export function PathReceptions({
    id,
    full,
    pathKey,
    selected,
    onReception,
}: {
    id: string;
    full: boolean;
    pathKey: string;
    selected?: string;
    onReception: OpenReception;
}) {
    const page = useGroupReceptions(id, full, pathKey);
    const current = useRef<HTMLButtonElement>(null);
    const loaded = page.items.some((item) => item.id === selected);
    useEffect(() => {
        const button = current.current;
        if (!loaded || !button) return;
        const active = button.ownerDocument.activeElement;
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
                    data-wire-match={rx.matchesWire || undefined}
                    onClick={() => onReception(rx.id, pathKey)}
                >
                    <span className="group-line">
                        <strong>{rx.observer}</strong>
                        <span>
                            {rx.region} <span aria-hidden="true">›</span>
                        </span>
                    </span>
                    <span className="group-line">
                        <Arrival value={rx.arrivedAt} compact />
                        <code>{rx.code}</code>
                    </span>
                    <span className="group-meta">
                        RSSI {rx.rssi === null ? "unknown" : `${rx.rssi} dBm`} · SNR{" "}
                        {rx.snr === null ? "unknown" : `${rx.snr} dB`}
                    </span>
                    {rx.matchesWire && <strong>Matching wire packet</strong>}
                    {full && !rx.matchesSelection && (
                        <span className="group-meta">Outside current filters or search</span>
                    )}
                    {rx.possibleRepeat && (
                        <span data-tone="amber" className="packet-group-warning">
                            ⚠ Possible repeat
                            {rx.observerPathReceptionCount !== null &&
                                ` · ${rx.observerPathReceptionCount} receptions on this path by ${rx.observer}`}
                        </span>
                    )}
                </Button>
            ))}
            <PageStatus page={page} label="receptions" />
        </>
    );
}

export function GroupOverview({
    row,
    onReception,
    onMap,
    refreshing,
    retryRefresh,
}: {
    row: PacketTableRow;
    onReception: OpenReception;
    onMap: () => void;
} & RefreshState) {
    const {
        full,
        setFull,
        summary,
        paths,
        regions,
        observers,
        selectedPath,
        selectedReception,
        selectPath,
    } = useGroupEvidence(row);
    const matching = row.group!;
    const showScope = full || matching.receptionCount !== matching.fullReceptionCount;
    return (
        <section
            className="packet-group-overview"
            aria-label="Packet group"
            data-overview-group={row.id}
        >
            <div className="group-line">
                <PacketTypeBadge code={row.packetType} passive />
                {summary.routeTypes.length > 1 && <span>Mixed</span>}
                {summary.routeTypes.map((route) => (
                    <RouteBadge
                        key={route}
                        route={routes[route]}
                        scope={summary.routeTypes.length === 1 ? row.scope : undefined}
                        unresolvedScopeCode={
                            summary.routeTypes.length === 1 ? row.unresolvedScopeCode : undefined
                        }
                        passive
                    />
                ))}
                <span className="group-meta">Payload v{matching.payloadVersion}</span>
            </div>
            {row.summary && (
                <p className="group-summary">
                    <PacketSummaryContent summary={row.summary} />
                </p>
            )}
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
            <p className="group-totals">
                {evidenceCount(summary.receptionCount, matching.fullReceptionCount)}{" "}
                {matching.fullReceptionCount === 1 ? "reception" : "receptions"} ·{" "}
                {evidenceCount(summary.pathCount, matching.fullPathCount)}{" "}
                {matching.fullPathCount === 1 ? "path" : "paths"}
                <GroupRefresh refreshing={refreshing} retry={retryRefresh} label="group" />
            </p>
            {summary.unknownPathReceptionCount > 0 && (
                <p className="group-meta">
                    {summary.unknownPathReceptionCount} Rx with unknown paths
                </p>
            )}
            <Repeat count={summary.possibleRepeatCount} />
            <dl className="group-arrivals" aria-label={`Server arrival (${trafficTimeZoneLabel})`}>
                <dt>First</dt>
                <dd>
                    <Arrival value={summary.firstArrivedAt} />
                </dd>
                <dt>Last</dt>
                <dd>
                    <Arrival value={summary.lastArrivedAt} />
                </dd>
            </dl>
            <section aria-label="Paths">
                <div className="group-line group-section-heading">
                    <h4>Paths</h4>
                    <Button className="ks-reception-step packets-view-overview" onClick={onMap}>
                        View on map <LucideGlyph name="arrow-up-right" />
                    </Button>
                </div>
                <Accordion
                    value={selectedPath ? [selectedPath] : []}
                    onValueChange={(keys) => selectPath(keys[0])}
                >
                    {paths.items.map((path) => (
                        <AccordionItem key={path.key} value={path.key}>
                            <AccordionHeader render={<h5 />}>
                                <AccordionTrigger className="group-evidence-link group-path">
                                    <span className="group-path-label">
                                        <PathLabel path={path} />
                                        <Repeat count={path.possibleRepeatCount} />
                                    </span>
                                    <span>{path.receptionCount} Rx</span>
                                </AccordionTrigger>
                            </AccordionHeader>
                            <AccordionPanel>
                                {selectedPath === path.key && (
                                    <PathReceptions
                                        id={row.id}
                                        pathKey={path.key}
                                        full={full}
                                        selected={selectedReception}
                                        onReception={onReception}
                                    />
                                )}
                            </AccordionPanel>
                        </AccordionItem>
                    ))}
                </Accordion>
                <PageStatus page={paths} label="paths" />
            </section>
            <section aria-label="Regions">
                <div className="group-line group-section-heading">
                    <h4>Regions</h4>
                    <span className="group-meta">First arrival</span>
                </div>
                {regions.items.map((region) => (
                    <Button
                        className="group-evidence-link group-line"
                        key={region.code}
                        onClick={() => onReception(region.firstReceptionId, "")}
                    >
                        <strong>{region.code}</strong>
                        <span>{region.receptionCount} Rx</span>
                        <span>
                            <span className="ks-visually-hidden">First reception: </span>
                            <Arrival value={region.firstArrivedAt} compact />{" "}
                            <span aria-hidden="true">›</span>
                        </span>
                    </Button>
                ))}
                <PageStatus page={regions} label="regions" />
            </section>
            <section aria-label="Observers">
                <h4 className="group-section-heading">Observers</h4>
                {observers.items.map((observer) => (
                    <div key={observer.id} className="group-observer">
                        <div className="group-line">
                            <span>{observer.name}</span>
                            <span>{observer.receptionCount} Rx</span>
                        </div>
                        <Repeat count={observer.possibleRepeatCount} />
                    </div>
                ))}
                <PageStatus page={observers} label="observers" />
            </section>
        </section>
    );
}
