import { Button } from "@ui-sdk/react/button";
import { useLayoutEffect, useMemo, useRef, useState, type ReactNode, type Ref } from "react";
import type { EvidenceAnchor } from "../../components/map/map-path-evidence";
import { NodeAvatar } from "../../components/nodes/node-avatar";
import { nodeRoles } from "../../components/nodes/node-role";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { PanelHeader } from "../../components/ui/panel";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import { mapCoordinates } from "./map-data";
import { MapGroupInspector, type MapPackets } from "./map-group-inspector";
import { MapNodeFinder } from "./map-node-finder";
import { MapNodeList } from "./map-node-list";
import { MapVisibleNodes } from "./map-visible-nodes";
import { PacketOverview } from "../packets/packet-overview";
import { closeIcon } from "../packets/packet-filter-controls";

export type ActiveMapContext =
    | { kind: "visible" }
    | { kind: "cluster"; ids: readonly string[]; pick: number }
    | { kind: "node"; id: string; record?: MeshNodeRecord; pending: boolean; retry?: () => void }
    | { kind: "group"; id: string }
    | { kind: "reception"; id: string };

export type LocatedMapAnchor = EvidenceAnchor & {
    coordinates: NonNullable<EvidenceAnchor["coordinates"]>;
};

type Props = {
    hidden: boolean;
    anchors: readonly LocatedMapAnchor[];
    viewportIds: readonly string[] | null;
    active: ActiveMapContext;
    packets: MapPackets;
    onFit: () => void;
    headerRef?: Ref<HTMLElement>;
    onSelectNode: (id: string) => void;
    onSelectReception: (row: PacketTableRow) => void;
    onOpenFinder: () => void;
    onClear: () => void;
    onExitCluster: (restoreFocus: boolean) => void;
};

const formatCount = new Intl.NumberFormat("en");

function ClusterNodes({
    anchors,
    ids,
    onSelectNode,
}: {
    anchors: readonly LocatedMapAnchor[];
    ids: readonly string[];
    onSelectNode: (id: string) => void;
}) {
    const [query, setQuery] = useState("");
    const input = useRef<HTMLInputElement>(null);
    const candidates = useMemo(() => {
        const byId = new Map(anchors.map((anchor) => [anchor.id, anchor]));
        return ids.flatMap((id) => {
            const anchor = byId.get(id);
            return anchor ? [anchor] : [];
        });
    }, [anchors, ids]);
    const term = query.trim().toLowerCase();
    const matches = useMemo(
        () =>
            candidates.filter(
                ({ name, id }) =>
                    name.toLowerCase().includes(term) || id.toLowerCase().includes(term),
            ),
        [candidates, term],
    );

    useLayoutEffect(() => {
        input.current?.focus();
    }, []);

    const count = formatCount.format(matches.length);
    return (
        <MapNodeList
            title="Cluster nodes"
            hideTitle
            matches={matches}
            query={query}
            onQueryChange={setQuery}
            input={input}
            searchLabel="Search cluster nodes"
            listLabel="Nodes in cluster"
            count={count}
            status={`${count} ${matches.length === 1 ? "node" : "nodes"}${term ? " matching" : ""} in this cluster.`}
            feedback={matches.length === 0 ? "No matching nodes in this cluster." : null}
            description="Search only the clicked cluster by name or node ID. Press Escape to return to visible nodes."
            selectedId={null}
            onSelect={onSelectNode}
        />
    );
}

export function MapPacketFilters({
    headerRef,
    reset,
    onClose,
    children,
}: {
    headerRef: Ref<HTMLElement>;
    reset: ReactNode;
    onClose: () => void;
    children: ReactNode;
}) {
    const heading = useRef<HTMLHeadingElement>(null);
    useLayoutEffect(() => {
        heading.current?.focus({ preventScroll: true });
    }, []);

    return (
        <section
            id="map-packet-filters"
            className="map-active-panel map-packet-filters"
            aria-labelledby="map-packet-filters-heading"
            onKeyDown={(event) => {
                if (
                    event.key !== "Escape" ||
                    event.defaultPrevented ||
                    event.nativeEvent.isComposing
                )
                    return;
                event.preventDefault();
                event.stopPropagation();
                onClose();
            }}
        >
            <PanelHeader
                ref={headerRef}
                className="map-active-header"
                title={
                    <h2 id="map-packet-filters-heading" ref={heading} tabIndex={-1}>
                        Packet filters
                    </h2>
                }
                middle={reset}
                trailing={
                    <Button
                        className="map-preview-button map-active-action"
                        aria-label="Close filters"
                        title="Close filters"
                        onClick={onClose}
                    >
                        {closeIcon}
                    </Button>
                }
            />
            <div className="packets-panel-scroll">{children}</div>
        </section>
    );
}

export function MapActivePanel({
    hidden,
    anchors,
    viewportIds,
    active,
    packets,
    onFit,
    headerRef,
    onSelectNode,
    onSelectReception,
    onOpenFinder,
    onClear,
    onExitCluster,
}: Props) {
    const [finding, setFinding] = useState(false);
    const [query, setQuery] = useState("");
    const [focusRequest, setFocusRequest] = useState(0);
    const [pointerInteraction, setPointerInteraction] = useState(false);
    const input = useRef<HTMLInputElement>(null);
    const findButton = useRef<HTMLButtonElement>(null);
    const clearButton = useRef<HTMLButtonElement>(null);
    const panel = useRef<HTMLElement>(null);
    const body = useRef<HTMLDivElement>(null);
    const overviewHeading = useRef<HTMLHeadingElement>(null);
    const focusWasInside = useRef(false);
    const receptionNavigation = useRef(false);
    const restoringSelectionFocus = useRef(false);
    const searching = active.kind === "visible" && finding;
    const node = active.kind === "node" ? active.record : undefined;
    const coordinates = node && mapCoordinates(node.location);
    const nodeRole =
        node?.role && Object.hasOwn(nodeRoles, node.role)
            ? (node.role as keyof typeof nodeRoles)
            : "NONE";
    const receptionId = active.kind === "reception" ? active.id : null;
    const title =
        active.kind === "group"
            ? "Packet group"
            : receptionId
              ? "Packet overview"
              : active.kind === "node"
                ? node?.name || node?.id || "Node overview"
                : active.kind === "cluster"
                  ? "Cluster nodes"
                  : searching
                    ? "Find node"
                    : "Visible nodes";

    useLayoutEffect(() => {
        if (receptionId && body.current) body.current.scrollTop = 0;
    }, [receptionId]);

    useLayoutEffect(() => {
        if (active.kind !== "visible") {
            setFinding(false);
            setQuery("");
        } else if (focusWasInside.current && document.activeElement === document.body) {
            findButton.current?.focus({ preventScroll: true });
        }
        if (
            receptionNavigation.current ||
            ((active.kind === "node" || active.kind === "group" || receptionId !== null) &&
                focusWasInside.current &&
                (!panel.current?.contains(document.activeElement) ||
                    (restoringSelectionFocus.current &&
                        document.activeElement === clearButton.current)))
        )
            overviewHeading.current?.focus({ preventScroll: true });
        receptionNavigation.current = false;
        restoringSelectionFocus.current = false;
    }, [active, receptionId]);

    useLayoutEffect(() => {
        if (focusRequest === 0) return;
        if (searching) input.current?.focus();
        else findButton.current?.focus();
    }, [focusRequest, searching]);

    function selectNode(id: string) {
        setFinding(false);
        setQuery("");
        onSelectNode(id);
    }

    function clear() {
        setFinding(false);
        setQuery("");
        setFocusRequest((value) => value + 1);
        restoringSelectionFocus.current = active.kind === "cluster";
        if (active.kind === "cluster") onExitCluster(false);
        else onClear();
    }

    function renderHeader(count: string | null = null) {
        return (
            <PanelHeader
                className="map-active-header"
                ref={headerRef}
                leading={node && <NodeAvatar role={nodeRole} size="marker" />}
                title={
                    <h2
                        ref={overviewHeading}
                        tabIndex={-1}
                        data-pointer-focus={pointerInteraction ? "" : undefined}
                    >
                        {title}
                    </h2>
                }
                middle={
                    active.kind === "group" && packets.group ? (
                        <code className="packet-group-alias">{packets.group.code}</code>
                    ) : (
                        count !== null && (
                            <span className="map-active-count" aria-hidden="true">
                                {count}
                            </span>
                        )
                    )
                }
                trailing={
                    active.kind === "visible" && !searching ? (
                        <Button
                            ref={findButton}
                            className="map-preview-button map-active-action"
                            aria-label="Find node"
                            title="Find node"
                            onClick={() => {
                                onOpenFinder();
                                setFinding(true);
                                setFocusRequest((value) => value + 1);
                            }}
                        >
                            <svg
                                aria-hidden="true"
                                width="20"
                                height="20"
                                viewBox="0 0 24 24"
                                fill="none"
                                stroke="currentColor"
                                strokeWidth="1.75"
                                strokeLinecap="round"
                                strokeLinejoin="round"
                            >
                                <circle cx="10.5" cy="10.5" r="6.5" />
                                <path d="m16 16 4 4" />
                            </svg>
                        </Button>
                    ) : (
                        <Button
                            ref={clearButton}
                            className="map-preview-button map-active-action"
                            aria-label="Clear selection"
                            title="Clear selection"
                            onClick={clear}
                        >
                            <svg
                                aria-hidden="true"
                                width="20"
                                height="20"
                                viewBox="0 0 24 24"
                                fill="none"
                                stroke="currentColor"
                                strokeWidth="1.75"
                                strokeLinecap="round"
                                strokeLinejoin="round"
                            >
                                <path d="m6 6 12 12M6 18 18 6" />
                            </svg>
                        </Button>
                    )
                }
            />
        );
    }

    const showingVisible = active.kind === "visible" && !searching;
    return (
        <section
            className="map-active-panel"
            hidden={hidden}
            data-agent-hidden={hidden ? "" : undefined}
            data-visible-list={showingVisible ? "" : undefined}
            ref={panel}
            aria-label="What's active"
            onPointerDownCapture={() => {
                setPointerInteraction(true);
            }}
            onKeyDownCapture={() => {
                setPointerInteraction(false);
            }}
            onFocusCapture={() => {
                focusWasInside.current = true;
            }}
            onBlurCapture={(event) => {
                if (
                    event.relatedTarget instanceof Node &&
                    !event.currentTarget.contains(event.relatedTarget)
                )
                    focusWasInside.current = false;
            }}
            onKeyDown={(event) => {
                if (
                    active.kind !== "cluster" ||
                    event.key !== "Escape" ||
                    event.defaultPrevented ||
                    event.nativeEvent.isComposing
                )
                    return;
                event.preventDefault();
                event.stopPropagation();
                onExitCluster(true);
            }}
        >
            {!showingVisible && renderHeader()}
            <div className="map-active-body" ref={body}>
                {active.kind === "visible" &&
                    (searching ? (
                        <MapNodeFinder
                            presentation="compact"
                            hideTitle
                            anchors={anchors}
                            overlap={[]}
                            selectedId={null}
                            input={input}
                            query={query}
                            onQueryChange={setQuery}
                            onSelect={selectNode}
                            onClearSelection={onClear}
                            onExitOverlap={clear}
                        />
                    ) : (
                        <MapVisibleNodes
                            searchable={false}
                            renderHeader={renderHeader}
                            anchors={anchors}
                            ids={viewportIds}
                            selectedId={null}
                            onSelect={selectNode}
                        />
                    ))}
                {active.kind === "cluster" && (
                    <ClusterNodes
                        key={active.pick}
                        anchors={anchors}
                        ids={active.ids}
                        onSelectNode={selectNode}
                    />
                )}
                {node && (
                    <section className="map-active-overview" aria-label="Node overview">
                        <dl className="map-active-node-facts">
                            <div>
                                <dt>Node ID</dt>
                                <dd>
                                    <code>{node.id}</code>
                                </dd>
                            </div>
                            <div>
                                <dt>Role</dt>
                                <dd>{nodeRoles[nodeRole].label}</dd>
                            </div>
                            <div>
                                <dt>Coordinates</dt>
                                <dd>
                                    {coordinates
                                        ? `${coordinates[1].toFixed(5)}, ${coordinates[0].toFixed(5)}`
                                        : "Unavailable"}
                                </dd>
                            </div>
                        </dl>
                    </section>
                )}
                {active.kind === "node" &&
                    !node &&
                    (active.pending ? (
                        <LoadingState label="Loading node details" />
                    ) : active.retry ? (
                        <SectionError
                            title="Couldn’t load node details"
                            description="Try again to load this node."
                            onRetry={active.retry}
                        />
                    ) : (
                        <SectionError
                            title="Node unavailable"
                            description="This node is not available in the map registry."
                        />
                    ))}
                {active.kind === "group" && (
                    <MapGroupInspector
                        key={active.id}
                        packets={packets}
                        onFit={onFit}
                        onSelectReception={onSelectReception}
                    />
                )}
                {active.kind === "reception" && (
                    <PacketOverview
                        key={active.id}
                        id={active.id}
                        onSelectReception={(row) => {
                            receptionNavigation.current = true;
                            onSelectReception(row);
                        }}
                        onFallbackFocusLost={() =>
                            overviewHeading.current?.focus({ preventScroll: true })
                        }
                    />
                )}
            </div>
        </section>
    );
}
