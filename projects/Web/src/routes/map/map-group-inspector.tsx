import { Link } from "@tanstack/react-router";
import {
    Accordion,
    AccordionHeader,
    AccordionItem,
    AccordionPanel,
    AccordionTrigger,
} from "@ui-sdk/react/accordion";
import { Button } from "@ui-sdk/react/button";
import {
    createSegmentedControlController,
    SegmentedControl,
    SegmentedControlItem,
} from "@ui-sdk/react/segmented-control";
import { useLayoutEffect, useMemo, useRef, useState, type ReactElement, type Ref } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import type { Coordinates } from "../../components/packets/path-investigation";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { showFullGroup, useInvestigationSearch } from "../../receptions/investigation-search";
import { PacketInspector, resultBrowse } from "../packets/packet-inspector";
import { useSelectedReception } from "../packets/use-group-evidence";
import { ReceptionDetailStatus, useReceptionDetail } from "../packets/packet-overview";
import { receptionRow } from "../../receptions/packet-data";
import { trafficTimeZone, type TrafficList } from "../packets/packet-traffic-receptions";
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
    | "traffic"
    | "switching"
    | "now"
>;
type Geography = MapPackets["evidence"];
type InspectorProps = {
    packets: MapPackets;
    onFocusPoints: (points: readonly Coordinates[]) => void;
    onClose: () => void;
    headerRef?: Ref<HTMLElement>;
    onSelectReception: (row: PacketTableRow, replace?: boolean) => void;
};
type GeographyProps = {
    evidence: Geography;
    showAllPaths: ReactElement | null;
};
type EvidenceProps = GeographyProps & {
    selected?: string;
    onReception: (id: string, key: string, origin: HTMLElement) => void;
    expanded: string[];
    onExpand: (value: string[]) => void;
};
const timestamp = createTimestampFormatter(trafficTimeZone);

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

function DirectedSegments({
    evidence,
    showAllPaths,
    selected,
    onReception,
    expanded,
    onExpand,
}: EvidenceProps) {
    return (
        <section aria-label="Directed segments">
            <h4>Inferred geography</h4>
            <p className="group-meta">Counts show supporting receptions, not transmissions.</p>
            {showAllPaths && (
                <div className="group-line">
                    <span>Isolated path only</span>
                    {showAllPaths}
                </div>
            )}
            {!evidence.segments.length && !evidence.loading && (
                <p className="group-page-state" role="status">
                    No mappable segments in the loaded evidence.
                </p>
            )}
            <Accordion aria-label="Supporting receptions" value={expanded} onValueChange={onExpand}>
                {evidence.segments.map(({ id, from, to, support }) => (
                    <AccordionItem key={id} value={id}>
                        <AccordionHeader render={<h5 />}>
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
                                    data-segment-reception={`${id}:${rx.id}`}
                                    aria-current={rx.id === selected || undefined}
                                    onClick={(event) =>
                                        onReception(rx.id, rx.pathKey, event.currentTarget)
                                    }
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

function PathGeography({ evidence, path, showAllPaths }: GeographyProps & { path: string }) {
    const notes = evidence.paths.get(path)?.notes;
    return (
        <div className="map-path-geography">
            <div className="group-line">
                <strong>Inferred geography</strong>
                {showAllPaths}
            </div>
            {notes?.map((note) => (
                <p key={note}>{note}</p>
            ))}
            {!notes && <p>No map evidence loaded for this path.</p>}
        </div>
    );
}

export function MapGroupInspector({ packets, ...actions }: InspectorProps) {
    const { search } = useInvestigationSearch();
    const {
        group,
        groupPending,
        groupError,
        retryGroup,
        traffic,
        switching,
        now,
        refreshing,
        retryRefresh,
    } = packets;
    const id = search.group ?? search.reception;
    const results: TrafficList["rows"] = traffic.rows;
    const rows = useMemo(
        () => results.filter((row): row is PacketTableRow => !("status" in row)),
        [results],
    );
    const index = rows.findIndex((row) => row.id === id);
    const listed = rows[index];
    const detail = useReceptionDetail(!search.group && !listed ? search.reception : undefined);
    const reception =
        listed ?? (detail.data?.id === id && detail.data ? receptionRow(detail.data) : undefined);
    const browse = switching
        ? undefined
        : resultBrowse(rows, index, (row) => actions.onSelectReception(row, true));
    return (
        <PacketInspector
            {...actions}
            backOnly
            row={
                search.group
                    ? group?.id === search.group && group.group
                        ? group
                        : undefined
                    : reception
            }
            now={now}
            browse={browse}
            refreshing={refreshing}
            retryRefresh={retryRefresh}
            unresolvedDetails={
                search.group ? (
                    groupPending ? (
                        <LoadingState label="Loading packet group" />
                    ) : (
                        <SectionError
                            title="Group unavailable"
                            description={
                                groupError
                                    ? "Couldn’t load the packet group."
                                    : "No group matches this selection."
                            }
                            onRetry={retryGroup}
                        />
                    )
                ) : (
                    <ReceptionDetailStatus
                        status={detail.isPending || detail.isFetching ? "loading" : detail.status}
                        retry={detail.refetch}
                        onClear={actions.onClose}
                    />
                )
            }
            groupAction={
                <Button
                    className="ks-reception-step packets-view-overview panel-section-action"
                    render={<Link to="/packets" search={search} state resetScroll={false} />}
                >
                    View in Packets <LucideGlyph name="arrow-up-right" />
                </Button>
            }
        />
    );
}

export function MapGeographyControls({
    packets,
    onFit,
    onOpenInspector,
    onOpenLayers,
}: {
    packets: MapPackets;
    onFit: () => void;
    onOpenInspector: () => void;
    onOpenLayers: () => void;
}) {
    const { search, updateSearch } = useInvestigationSearch();
    const { evidence, group } = packets;
    const selected = useSelectedReception(group?.id, showFullGroup(search)).data;
    const path = selected?.pathKey ?? search.path;
    const [segments, setSegments] = useState(false);
    const [viewControl] = useState(() => createSegmentedControlController());
    const [expanded, setExpanded] = useState<string[]>([]);
    const origin = useRef<HTMLElement>(null);
    const canFit = evidence.scene.paths.length > 0 || evidence.scene.markers.length > 0;

    useLayoutEffect(() => {
        const button = origin.current;
        if (search.inspect || !button) return;
        origin.current = null;
        onOpenLayers();
        // Wait for the disclosure to reopen and focus its heading on mobile.
        requestAnimationFrame(() => {
            if (!button.isConnected) return viewControl.focus();
            button.focus({ preventScroll: true });
            button.scrollIntoView({ block: "nearest" });
        });
    }, [search.inspect]);

    if (!group || group.id !== search.group) return null;
    const showAllPaths = evidence.isolated ? (
        <Button
            className="ks-reception-step"
            onClick={() => {
                origin.current = null;
                viewControl.focus();
                evidence.showAllPaths();
            }}
        >
            Show all paths
        </Button>
    ) : null;
    return (
        <section className="map-group-tools" aria-label="Packet geography">
            <h3>Packet geography</h3>
            <Coverage evidence={evidence} />
            <div className="group-line">
                <SegmentedControl
                    controller={viewControl}
                    aria-label="Map evidence"
                    className="packets-segments"
                    value={segments ? "segments" : "paths"}
                    onValueChange={(view) => setSegments(view === "segments")}
                >
                    <SegmentedControlItem value="paths">Paths</SegmentedControlItem>
                    <SegmentedControlItem value="segments">Segments</SegmentedControlItem>
                </SegmentedControl>
                <Button className="ks-reception-step" onClick={onFit} disabled={!canFit}>
                    Fit
                </Button>
            </div>
            {segments ? (
                <DirectedSegments
                    evidence={evidence}
                    showAllPaths={showAllPaths}
                    selected={selected?.id}
                    onReception={(reception, path, button) => {
                        origin.current = button;
                        onOpenInspector();
                        updateSearch((current) => ({
                            ...current,
                            reception,
                            path,
                            inspect: "reception",
                        }));
                    }}
                    expanded={expanded}
                    onExpand={setExpanded}
                />
            ) : (
                <>
                    <p className="group-meta">
                        Map connections are inferred. A prefix can match more than one node.
                    </p>
                    {path ? (
                        <PathGeography
                            evidence={evidence}
                            path={path}
                            showAllPaths={showAllPaths}
                        />
                    ) : (
                        <p className="group-meta">
                            Select a path in Observations to see its map evidence.
                        </p>
                    )}
                </>
            )}
        </section>
    );
}
