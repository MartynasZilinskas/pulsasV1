import { Link } from "@tanstack/react-router";
import {
    Accordion,
    AccordionHeader,
    AccordionItem,
    AccordionPanel,
    AccordionTrigger,
} from "@ui-sdk/react/accordion";
import { Button } from "@ui-sdk/react/button";
import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import { Toggle } from "@ui-sdk/react/toggle";
import { useLayoutEffect, useRef, useState } from "react";
import { evidenceCount, repeatLabel } from "../../components/packets/packet-group-row";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { useInvestigationSearch } from "../../receptions/investigation-search";
import { GroupRefresh, PageStatus, PathLabel, PathReceptions } from "../packets/group-overview";
import { PacketOverview, ReceptionDetailStatus } from "../packets/packet-overview";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";
import { useGroupEvidence, useSelectedReception } from "../packets/use-group-evidence";
import type { useMapGroups } from "./use-map-groups";
import "./map-group-inspector.css";

export type MapPackets = Pick<
    ReturnType<typeof useMapGroups>,
    | "group"
    | "groupPending"
    | "groupError"
    | "retryGroup"
    | "evidence"
    | "retryRefresh"
    | "refreshing"
>;
type Geography = MapPackets["evidence"];
type InspectorProps = {
    packets: MapPackets;
    onFit: () => void;
    onSelectReception: (row: PacketTableRow) => void;
};
type EvidenceProps = {
    evidence: Geography;
    selected?: string;
    onReception: (id: string, key: string) => void;
};
const timestamp = createTimestampFormatter(trafficTimeZone);

export function MapGroupInspector({ packets, ...actions }: InspectorProps) {
    const { group, groupPending, groupError, retryGroup } = packets;
    if (group?.group) return <GroupEvidence row={group} packets={packets} {...actions} />;
    if (groupPending) return <LoadingState label="Loading packet group" />;
    return (
        <SectionError
            title="Group unavailable"
            description={
                groupError ? "Couldn’t load the packet group." : "No group matches this selection."
            }
            onRetry={retryGroup}
        />
    );
}

function Coverage({ evidence }: { evidence: Geography }) {
    const { loaded, total, more, loading, refreshing, error, loadMore, retry } = evidence;
    const incomplete = more || loaded < total || error;
    return (
        <div className="map-group-coverage group-meta">
            <p role="status">
                {incomplete ? "Partial map evidence" : "Map evidence"} · {loaded}/{total} Rx loaded
                {refreshing && " · Refreshing…"}
            </p>
            {error && !refreshing ? (
                <div className="group-line">
                    <span role="status">Couldn’t load map evidence.</span>
                    <Button
                        className="ks-reception-step"
                        aria-label="Retry loading map evidence"
                        onClick={retry}
                    >
                        Retry
                    </Button>
                </div>
            ) : more ? (
                <Button
                    className="ks-reception-step group-load"
                    onClick={loadMore}
                    disabled={loading || refreshing}
                    focusableWhenDisabled
                >
                    {loading ? "Loading map evidence…" : "Load more map evidence"}
                </Button>
            ) : loading && !loaded ? (
                <span role="status">Loading map evidence…</span>
            ) : null}
        </div>
    );
}

function DirectedSegments({ evidence, selected, onReception }: EvidenceProps) {
    return (
        <section aria-label="Directed segments">
            <h3>Inferred geography</h3>
            <p className="group-meta">Counts show supporting receptions, not transmissions.</p>
            {evidence.isolated && (
                <div className="group-line">
                    <span>Isolated path only</span>
                    <Button
                        className="ks-reception-step"
                        onClick={() => evidence.setIsolated(false)}
                    >
                        Show all paths
                    </Button>
                </div>
            )}
            {!evidence.segments.length && !evidence.loading && (
                <p className="group-page-state" role="status">
                    No mappable segments in the loaded evidence.
                </p>
            )}
            <Accordion aria-label="Supporting receptions">
                {evidence.segments.map(({ id, from, to, support }) => (
                    <AccordionItem key={id} value={id}>
                        <AccordionHeader render={<h4 />}>
                            <AccordionTrigger className="group-evidence-link group-path">
                                <span>
                                    {from} → {to}
                                </span>
                                <span>{support.length} Rx</span>
                            </AccordionTrigger>
                        </AccordionHeader>
                        <AccordionPanel>
                            {support.map((rx) => (
                                <Button
                                    className="group-evidence-link group-reception"
                                    key={rx.id}
                                    aria-current={rx.id === selected || undefined}
                                    onClick={() => onReception(rx.id, rx.pathKey)}
                                >
                                    <code>
                                        {evidence.paths.get(rx.pathKey)?.label ?? "Unknown path"}
                                    </code>
                                    <span className="group-line">
                                        <strong>{rx.observer}</strong>
                                        <span aria-hidden="true">›</span>
                                    </span>
                                    <time dateTime={rx.arrivedAt} className="group-meta">
                                        {timestamp.format(Date.parse(rx.arrivedAt))}
                                    </time>
                                </Button>
                            ))}
                        </AccordionPanel>
                    </AccordionItem>
                ))}
            </Accordion>
        </section>
    );
}

function ObservedPaths({
    row,
    evidence,
    data,
    onReception,
}: EvidenceProps & { row: PacketTableRow; data: ReturnType<typeof useGroupEvidence> }) {
    const { paths, full, selectedPath, selectedReception, selectPath } = data;
    return (
        <section aria-label="Paths">
            <h3>Observed prefixes</h3>
            <p className="group-meta">
                Map connections are inferred. A prefix can match more than one node.
            </p>
            <Accordion
                aria-label="Packet paths"
                value={selectedPath ? [selectedPath] : []}
                onValueChange={([key]) => {
                    evidence.setIsolated(false);
                    selectPath(key);
                }}
            >
                {paths.items.map((path) => {
                    const notes = evidence.paths.get(path.key)?.notes;
                    return (
                        <AccordionItem key={path.key} value={path.key}>
                            <AccordionHeader render={<h4 />}>
                                <AccordionTrigger className="group-evidence-link group-path">
                                    <span className="group-path-label">
                                        <PathLabel path={path} />
                                        {path.possibleRepeatCount > 0 && (
                                            <span
                                                className="packet-group-warning"
                                                data-tone="amber"
                                            >
                                                ⚠ {repeatLabel(path.possibleRepeatCount)}
                                            </span>
                                        )}
                                    </span>
                                    <span>{path.receptionCount} Rx</span>
                                </AccordionTrigger>
                            </AccordionHeader>
                            <AccordionPanel>
                                {selectedPath === path.key && (
                                    <>
                                        <div className="map-path-geography">
                                            <div className="group-line">
                                                <strong>Inferred geography</strong>
                                                <Toggle
                                                    className="ks-reception-step"
                                                    pressed={evidence.isolated}
                                                    onPressedChange={evidence.setIsolated}
                                                >
                                                    Isolate path
                                                </Toggle>
                                            </div>
                                            {!evidence.isolated &&
                                                evidence.scene.paths.some(
                                                    (line) => line.confidence === "weak",
                                                ) && (
                                                    <p className="group-meta">
                                                        Dashed lines belong to other paths.
                                                    </p>
                                                )}
                                            {notes?.map((note) => (
                                                <p key={note}>{note}</p>
                                            ))}
                                            {!notes && <p>No map evidence loaded for this path.</p>}
                                        </div>
                                        <PathReceptions
                                            id={row.id}
                                            pathKey={path.key}
                                            full={full}
                                            selected={selectedReception}
                                            onReception={onReception}
                                        />
                                    </>
                                )}
                            </AccordionPanel>
                        </AccordionItem>
                    );
                })}
            </Accordion>
            <PageStatus page={paths} label="paths" />
        </section>
    );
}

function GroupEvidence({
    row,
    packets,
    onFit,
    onSelectReception,
}: InspectorProps & { row: PacketTableRow }) {
    const { evidence, refreshing, retryRefresh } = packets;
    const { search, updateSearch } = useInvestigationSearch();
    const data = useGroupEvidence(row);
    const { full, setFull, summary, selectedReception } = data;
    const membership = useSelectedReception(row.id, full);
    const matching = row.group!;
    const [segments, setSegments] = useState(false);
    const drilldown = search.inspect === "reception" ? search.reception : undefined;
    const overview = useRef<HTMLElement>(null);
    const back = useRef<HTMLButtonElement>(null);
    const wasInspecting = useRef(false);
    const origin = useRef<{ button: HTMLButtonElement; scrollTop: number } | null>(null);
    const canFit = evidence.scene.paths.length > 0 || evidence.scene.markers.length > 0;

    useLayoutEffect(() => {
        if (drilldown) back.current?.focus({ preventScroll: true });
        else if (wasInspecting.current && overview.current) {
            const button = origin.current?.button;
            if (origin.current) overview.current.scrollTop = origin.current.scrollTop;
            const target = button?.isConnected ? button : overview.current;
            target.focus({ preventScroll: true });
            origin.current = null;
        }
        wasInspecting.current = !!drilldown;
    }, [drilldown]);

    function onReception(reception: string, path: string) {
        updateSearch((current) => ({ ...current, reception, path, inspect: "reception" }));
    }

    const packetsLink = (
        <Button
            className="ks-reception-step packets-view-overview"
            render={<Link to="/packets" search={search} state resetScroll={false} />}
        >
            View in Packets <LucideGlyph name="arrow-up-right" />
        </Button>
    );
    return (
        <>
            <section
                ref={overview}
                tabIndex={-1}
                aria-label="Packet group"
                className="packet-group-overview map-group-overview"
                data-overview-group={row.id}
                hidden={!!drilldown}
                onClickCapture={(event) => {
                    const button =
                        event.target instanceof Element &&
                        event.target.closest<HTMLButtonElement>("button.group-reception");
                    if (button)
                        origin.current = { button, scrollTop: event.currentTarget.scrollTop };
                }}
            >
                <div className="group-line">
                    <Button className="ks-reception-step" onClick={onFit} disabled={!canFit}>
                        Fit
                    </Button>
                    {packetsLink}
                </div>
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
                {(full || matching.receptionCount !== matching.fullReceptionCount) && (
                    <SegmentedControl
                        aria-label="Group evidence"
                        className="packets-segments"
                        value={full ? "full" : "matching"}
                        onValueChange={(scope) => {
                            if (!scope) return;
                            evidence.setIsolated(false);
                            setFull(scope === "full");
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
                <Coverage evidence={evidence} />
                <SegmentedControl
                    aria-label="Map evidence"
                    className="packets-segments"
                    value={segments ? "segments" : "paths"}
                    onValueChange={(view) => setSegments(view === "segments")}
                >
                    <SegmentedControlItem value="paths">Paths</SegmentedControlItem>
                    <SegmentedControlItem value="segments">Segments</SegmentedControlItem>
                </SegmentedControl>
                {segments ? (
                    <DirectedSegments
                        evidence={evidence}
                        selected={selectedReception}
                        onReception={onReception}
                    />
                ) : (
                    <ObservedPaths
                        row={row}
                        evidence={evidence}
                        data={data}
                        onReception={onReception}
                    />
                )}
            </section>
            {drilldown && (
                <div className="map-group-detail">
                    <div className="group-line">
                        <Button
                            ref={back}
                            className="ks-reception-step"
                            onClick={() =>
                                updateSearch((current) => ({ ...current, inspect: undefined }), {
                                    replace: true,
                                })
                            }
                        >
                            Back to group
                        </Button>
                        {packetsLink}
                    </div>
                    {selectedReception === drilldown ? (
                        <PacketOverview
                            key={drilldown}
                            id={drilldown}
                            onSelectReception={onSelectReception}
                            onFallbackFocusLost={() => back.current?.focus()}
                        />
                    ) : (
                        <ReceptionDetailStatus
                            status={
                                membership.isFetching || membership.isPending
                                    ? "loading"
                                    : membership.status
                            }
                            retry={membership.refetch}
                        />
                    )}
                </div>
            )}
        </>
    );
}
