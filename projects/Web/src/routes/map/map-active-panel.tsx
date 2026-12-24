import { Button } from "@ui-sdk/react/button";
import {
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    type ComponentProps,
    type ReactNode,
    type Ref,
} from "react";
import type { EvidenceAnchor } from "../../components/map/map-path-evidence";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { Panel, PanelHeader, PanelIconButton } from "../../components/ui/panel";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import { MapGroupInspector } from "./map-group-inspector";
import { MapNodeFinder } from "./map-node-finder";
import { MapNodeList } from "./map-node-list";
import { MapVisibleNodes } from "./map-visible-nodes";
import { NodeOverview } from "../nodes/node-overview";
import { closeIcon } from "../packets/packet-filter-controls";
import { MappedPaths } from "../packets/use-group-evidence";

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
    packetInspector?: Pick<
        ComponentProps<typeof MapGroupInspector>,
        "packets" | "onFocusPoints" | "onSelectReception"
    >;
    onFocusNode: () => void;
    onInspectNeighbor: (id: string) => void;
    headerRef?: Ref<HTMLElement>;
    onSelectNode: (id: string) => void;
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
    packetInspector,
    onFocusNode,
    onInspectNeighbor,
    headerRef,
    onSelectNode,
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
    const panel = useRef<HTMLElement>(null);
    const focusWasInside = useRef(false);
    const returningToList = useRef(false);
    const searching = active.kind === "visible" && finding;
    const node = active.kind === "node" ? active.record : undefined;
    const inspecting = active.kind !== "visible" && active.kind !== "cluster";
    const title =
        active.kind === "cluster" ? "Cluster nodes" : searching ? "Find node" : "Visible nodes";

    useLayoutEffect(() => {
        if (active.kind !== "visible") {
            setFinding(false);
            setQuery("");
        } else if (returningToList.current) {
            returningToList.current = false;
            (
                panel.current?.querySelector<HTMLElement>('[role="listbox"]') ?? findButton.current
            )?.focus({ preventScroll: true });
        } else if (focusWasInside.current && document.activeElement === document.body) {
            findButton.current?.focus({ preventScroll: true });
        }
        if (
            inspecting &&
            focusWasInside.current &&
            !panel.current?.contains(document.activeElement)
        )
            panel.current
                ?.querySelector<HTMLElement>(".panel-header-title > *")
                ?.focus({ preventScroll: true });
    }, [active, inspecting]);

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
        if (active.kind === "cluster") onExitCluster(false);
        else onClear();
    }

    function backToList() {
        returningToList.current = true;
        onClear();
    }

    function renderHeader(count: string | null = null) {
        return (
            <PanelHeader
                className="map-active-header"
                ref={headerRef}
                title={<h2 tabIndex={-1}>{title}</h2>}
                middle={
                    count !== null && (
                        <span className="map-active-count" aria-hidden="true">
                            {count}
                        </span>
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
            data-inspecting={inspecting ? "" : undefined}
            data-pointer-focus={pointerInteraction ? "" : undefined}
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
            {active.kind === "node" ? (
                <Panel
                    className="panel-inspector ks-reception-details nodes-overview"
                    aria-label="Node overview"
                    tabIndex={-1}
                >
                    <NodeOverview
                        nodeId={active.id}
                        node={node}
                        onSelect={onInspectNeighbor}
                        close={backToList}
                        receptionActions={{
                            headerRef,
                            backOnly: true,
                            back: (
                                <PanelIconButton
                                    className="packets-reception-back"
                                    label="Back to node list"
                                    onClick={backToList}
                                >
                                    ←
                                </PanelIconButton>
                            ),
                            onFocusLocation: onFocusNode,
                        }}
                        unavailable={
                            active.pending ? (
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
                            )
                        }
                    />
                </Panel>
            ) : packetInspector ? (
                <Panel className="panel-inspector ks-reception-details" tabIndex={-1}>
                    <h2 className="ks-visually-hidden">What's active</h2>
                    <MappedPaths value={packetInspector.packets.evidence.mappedPaths}>
                        <MapGroupInspector
                            {...packetInspector}
                            headerRef={headerRef}
                            onClose={backToList}
                        />
                    </MappedPaths>
                </Panel>
            ) : (
                <>
                    {!showingVisible && renderHeader()}
                    <div className="map-active-body">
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
                    </div>
                </>
            )}
        </section>
    );
}
