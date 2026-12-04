import { Button } from "@ui-sdk/react/button";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import {
    createResizableController,
    Resizable,
    ResizableHandle,
    ResizablePanel,
} from "@ui-sdk/react/resizable";
import {
    useCallback,
    useEffect,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    useSyncExternalStore,
} from "react";
import { useStore } from "zustand";
import { MapPreview, type MapPreviewScene } from "../../components/map/map-preview";
import { nodeRoles, type NodeRole } from "../../components/nodes/node-role";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { useInvestigationSearch } from "../../receptions/investigation-search";
import { useReceptionTraffic } from "../../receptions/use-reception-traffic";
import { useReceptionDetail } from "../packets/packet-overview";
import { MapActivePanel, type ActiveMapContext, type LocatedMapAnchor } from "./map-active-panel";
import {
    mapCoordinates,
    useInitialMapCenter,
    useMapNodeDetails,
    useSelectedReceptionRoute,
} from "./map-data";
import { PacketTrafficReceptions } from "../packets/packet-traffic-receptions";
import "./map-page.css";

const compactPackets = "(width < 64rem)";
const fallbackCenter = [23.9036, 54.8985] as const;
const visibleContext = { kind: "visible" } as const;
type LocalMapContext = Extract<ActiveMapContext, { kind: "visible" | "cluster" }>;

function subscribeToPacketWidth(notify: () => void) {
    const query = matchMedia(compactPackets);
    query.addEventListener("change", notify);
    return () => query.removeEventListener("change", notify);
}

export default function MapPage() {
    const traffic = useReceptionTraffic();
    const hasReceptions = traffic.loadedReceptions > 0;
    const { search, updateSearch } = useInvestigationSearch();
    const nodes = useStore(nodeRegistryStore, (state) => state.nodesById);
    const registryComplete = useStore(
        nodeRegistryStore,
        ({ loadGeneration, loadStatus }) => loadGeneration === 1 && loadStatus === "complete",
    );
    const registryInterrupted = useStore(
        nodeRegistryStore,
        ({ loadGeneration, loadStatus }) =>
            loadGeneration > 1 ||
            (loadGeneration === 1 && (loadStatus === "error" || loadStatus === "interrupted")),
    );
    const { center, pending, resolved } = useInitialMapCenter();
    // Only a successful absent center allows auto-fit; a failed request freezes the fallback.
    const [startupCenter, setStartupCenter] = useState<typeof center>();
    if (startupCenter === undefined && !pending)
        setStartupCenter(resolved ? center : fallbackCenter);
    const initialCamera = useMemo(
        () => ({ center: startupCenter, registryComplete, registryInterrupted }),
        [startupCenter, registryComplete, registryInterrupted],
    );
    const anchorsById = useMemo(() => {
        const located = new Map<string, LocatedMapAnchor>();
        for (const { id, name, role, publicKey, location } of nodes.values()) {
            const coordinates = mapCoordinates(location);
            if (!coordinates) continue;
            located.set(id, {
                id,
                name: name || id,
                role: role && Object.hasOwn(nodeRoles, role) ? (role as NodeRole) : "NONE",
                publicKey,
                coordinates,
            });
        }
        return located;
    }, [nodes]);
    const anchors = useMemo(() => [...anchorsById.values()], [anchorsById]);
    const markers = useMemo<MapPreviewScene["markers"]>(
        () =>
            anchors.map(({ id, coordinates, name, role }) => ({
                id,
                coordinates,
                label: name,
                name,
                role,
            })),
        [anchors],
    );
    const compact = useSyncExternalStore(
        subscribeToPacketWidth,
        () => matchMedia(compactPackets).matches,
        () => true,
    );
    const [nodesOpen, setNodesOpen] = useState(() => matchMedia("(min-width: 48rem)").matches);
    const [settingsOpen, setSettingsOpen] = useState(false);
    const [layersOpen, setLayersOpen] = useState(false);
    const [localContext, setLocalContext] = useState<LocalMapContext>(visibleContext);
    const [packetsOpen, setPacketsOpen] = useState(true);
    const [panels] = useState(createResizableController);
    const packetsToggle = useRef<HTMLButtonElement>(null);
    const packetsBody = useRef<HTMLDivElement>(null);
    const packetsHeader = useRef<HTMLElement>(null);
    const mapView = useRef<HTMLDivElement>(null);
    const [collapsedHeight, setCollapsedHeight] = useState(48);
    const [minimumPacketsHeight, setMinimumPacketsHeight] = useState<number | null>(null);
    const [minimumMapHeight, setMinimumMapHeight] = useState<number | null>(null);
    const [clustered, setClustered] = useState(false);
    const [focusRequest, setFocusRequest] = useState(0);
    const [dockRouteFit, setDockRouteFit] = useState<{
        receptionId: string;
        getLeftInset: () => number;
    }>();
    const [lastLocatedNode, setLastLocatedNode] = useState<string>();
    const [viewportNodes, setViewportNodes] = useState<readonly string[] | null>(null);
    const overlapOrigin = useRef<HTMLCanvasElement | null>(null);
    const clusterPick = useRef(0);
    const clusterPickRevision = useRef(0);
    let activeLocalContext = localContext;
    if (localContext.kind === "cluster") {
        const available = localContext.ids.filter((id) => anchorsById.has(id));
        if (available.length !== localContext.ids.length)
            activeLocalContext = available.length
                ? { ...localContext, ids: available }
                : visibleContext;
    }
    const { reception, node } = search;
    useEffect(() => {
        setDockRouteFit((request) => (request?.receptionId === reception ? request : undefined));
    }, [reception]);
    const receptionDetail = useReceptionDetail(reception).data;
    const assessment = receptionDetail?.id === reception ? receptionDetail?.pathAssessment : null;
    const route = useSelectedReceptionRoute(anchorsById, reception, assessment?.hops);
    const scene = useMemo(() => {
        const routeMarkers = new Map(route.markers.map((marker) => [marker.id, marker]));
        return {
            markers: routeMarkers.size
                ? markers.map((marker) => routeMarkers.get(marker.id) ?? marker)
                : markers,
            paths: route.paths,
            clustered,
        };
    }, [markers, route, clustered]);
    const registryNode = node ? nodes.get(node) : undefined;
    const nodeDetails = useMapNodeDetails(node, registryNode);
    const nodeRecord = registryNode ?? nodeDetails.data ?? undefined;
    const nodePending = !nodeRecord && (nodeDetails.isPending || nodeDetails.isFetching);
    const retryNode = !nodeRecord && nodeDetails.isError ? nodeDetails.refetch : undefined;
    const currentActive = useMemo<ActiveMapContext>(() => {
        if (activeLocalContext.kind !== "visible") return activeLocalContext;
        if (reception) return { kind: "reception", id: reception };
        if (node)
            return {
                kind: "node",
                id: node,
                record: nodeRecord,
                pending: nodePending,
                retry: retryNode,
            };
        return activeLocalContext;
    }, [activeLocalContext, node, nodeRecord, reception, nodePending, retryNode]);
    const locatedNode = node && anchorsById.has(node) ? node : undefined;
    if (lastLocatedNode !== locatedNode) {
        setLastLocatedNode(locatedNode);
        if (locatedNode) setFocusRequest((value) => value + 1);
    }

    useLayoutEffect(() => {
        if (activeLocalContext === localContext) return;
        setLocalContext(activeLocalContext);
        if (activeLocalContext.kind === "visible") overlapOrigin.current = null;
    }, [activeLocalContext, localContext]);

    useLayoutEffect(() => {
        if (!reception && !node) return;
        clusterPickRevision.current += 1;
        overlapOrigin.current = null;
        setLocalContext(visibleContext);
        setNodesOpen(true);
        if (matchMedia("(max-width: 47.99rem)").matches) {
            setSettingsOpen(false);
            setLayersOpen(false);
        }
    }, [node, reception]);

    function cancelClusterPick() {
        clusterPickRevision.current += 1;
    }

    function changeNodesOpen(open: boolean) {
        if (open && matchMedia("(max-width: 47.99rem)").matches) {
            setSettingsOpen(false);
            setLayersOpen(false);
        }
        setNodesOpen(open);
    }

    function changeSettingsOpen(open: boolean) {
        cancelClusterPick();
        if (open && matchMedia("(max-width: 47.99rem)").matches) setNodesOpen(false);
        setSettingsOpen(open);
    }

    function changeLayersOpen(open: boolean) {
        cancelClusterPick();
        if (open && matchMedia("(max-width: 47.99rem)").matches) setNodesOpen(false);
        setLayersOpen(open);
    }

    useLayoutEffect(() => {
        const narrow = matchMedia("(max-width: 47.99rem)");
        const adaptPanels = () => {
            if (narrow.matches && (settingsOpen || layersOpen)) setNodesOpen(false);
        };
        narrow.addEventListener("change", adaptPanels);
        adaptPanels();
        return () => narrow.removeEventListener("change", adaptPanels);
    }, [settingsOpen, layersOpen]);

    const measureNodesHeader = useCallback((header: HTMLElement | null) => {
        const panel = header?.closest<HTMLElement>(".map-workspace-nodes");
        if (!header || !panel) return;
        const measure = () => {
            const height = header.getBoundingClientRect().height;
            if (height > 0) panel.style.setProperty("--map-panel-header-height", `${height}px`);
        };
        const observer = new ResizeObserver(measure);
        observer.observe(header);
        measure();
        return () => observer.disconnect();
    }, []);

    useLayoutEffect(() => {
        const header = packetsHeader.current;
        if (!header) return;
        const measure = () => setCollapsedHeight(Math.ceil(header.getBoundingClientRect().height));
        const observer = new ResizeObserver(measure);
        observer.observe(header);
        measure();
        return () => observer.disconnect();
    }, []);

    useLayoutEffect(() => {
        const header = packetsHeader.current;
        const body = packetsBody.current;
        const scroller = body?.querySelector<HTMLElement>("[data-packet-table-scroll]");
        const tableHeader = scroller?.querySelector("thead");
        if (!packetsOpen || !header || !body || !scroller || !tableHeader) return;
        const measure = () => {
            const row = scroller.querySelector<HTMLElement>("[data-reception-id]");
            if (!row || body.hidden || row.getBoundingClientRect().height === 0) return;
            const scrollbarHeight = scroller.offsetHeight - scroller.clientHeight;
            setMinimumPacketsHeight(
                Math.ceil(
                    header.getBoundingClientRect().height +
                        tableHeader.getBoundingClientRect().height +
                        row.getBoundingClientRect().height +
                        scrollbarHeight,
                ),
            );
        };
        const observer = new ResizeObserver(measure);
        observer.observe(header);
        observer.observe(tableHeader);
        observer.observe(scroller);
        const row = scroller.querySelector("[data-reception-id]");
        if (row) observer.observe(row);
        measure();
        return () => observer.disconnect();
    }, [packetsOpen, hasReceptions]);

    useLayoutEffect(() => {
        const view = mapView.current;
        const controls = view?.querySelector<HTMLElement>(".map-preview-workspace-controls");
        const rail = controls?.querySelector<HTMLElement>(".map-preview-workspace-rail");
        const button = rail?.querySelector("button");
        const group = view?.parentElement;
        const handle = group?.querySelector(".map-workspace-resize");
        if (!view || !controls || !rail || !button || !group || !handle) return;
        const measure = () => {
            const availableHeight =
                group.getBoundingClientRect().height - handle.getBoundingClientRect().height;
            const chromeHeight =
                view.getBoundingClientRect().height - controls.getBoundingClientRect().height;
            const railOffset = parseFloat(getComputedStyle(rail).marginBlockStart);
            // Leave one pixel for the browser's integer scroll offset at fractional rail edges.
            setMinimumMapHeight(
                Math.ceil(
                    Math.max(
                        availableHeight * 0.25,
                        chromeHeight + railOffset + button.getBoundingClientRect().height + 1,
                    ),
                ),
            );
        };
        const observer = new ResizeObserver(measure);
        for (const element of [view, controls, rail, button, group]) observer.observe(element);
        measure();
        return () => observer.disconnect();
    }, [nodesOpen]);

    function select(id: string) {
        cancelClusterPick();
        if (!anchorsById.has(id)) return;
        setLocalContext(visibleContext);
        if (node === id && !reception) setFocusRequest((value) => value + 1);
        else updateSearch((current) => ({ ...current, node: id, reception: undefined }));
        changeNodesOpen(true);
        overlapOrigin.current = null;
    }

    function dismissLocalContext() {
        cancelClusterPick();
        setLocalContext(visibleContext);
        overlapOrigin.current = null;
    }

    function clearSelection() {
        dismissLocalContext();
        if (reception || node)
            updateSearch((current) => ({ ...current, node: undefined, reception: undefined }));
    }

    function selectReception(row: PacketTableRow, replace = false) {
        cancelClusterPick();
        setLocalContext(visibleContext);
        if (reception !== row.id)
            updateSearch((current) => ({ ...current, reception: row.id, node: undefined }), {
                replace,
            });
        changeNodesOpen(true);
        overlapOrigin.current = null;
    }

    function activateDockReception(row: PacketTableRow, replace = false) {
        setDockRouteFit({
            receptionId: row.id,
            getLeftInset: () => {
                const view = mapView.current;
                const panel = view?.querySelector(".map-workspace-nodes[data-open]");
                return view && panel
                    ? panel.getBoundingClientRect().right - view.getBoundingClientRect().left
                    : 0;
            },
        });
        selectReception(row, replace);
    }

    function pick(ids: readonly string[]) {
        const available = ids.filter((id) => anchorsById.has(id));
        if (!available.length) return;
        if (available.length === 1) select(available[0]);
        else {
            changeNodesOpen(true);
            const origin = document.activeElement;
            overlapOrigin.current = origin instanceof HTMLCanvasElement ? origin : null;
            setLocalContext({ kind: "cluster", ids: available, pick: ++clusterPick.current });
        }
    }

    function exitOverlap(restoreFocus: boolean) {
        const origin = overlapOrigin.current;
        dismissLocalContext();
        if (restoreFocus && origin?.isConnected) origin.focus();
    }

    return (
        <section
            className="map-workspace"
            aria-label="Map workspace"
            data-packets-open={packetsOpen}
        >
            <h1 className="ks-visually-hidden">Map</h1>
            <Resizable
                className="map-workspace-split"
                orientation="vertical"
                controller={panels}
                step={2}
                largeStep={10}
                onLayoutChange={() => {
                    const open = !panels.isCollapsed("incoming-packets");
                    if (!open && packetsBody.current?.contains(document.activeElement))
                        packetsToggle.current?.focus();
                    setPacketsOpen(open);
                }}
            >
                <ResizablePanel
                    className="map-workspace-view"
                    ref={mapView}
                    defaultSize={60}
                    minSize={minimumMapHeight === null ? 25 : `${minimumMapHeight}px`}
                >
                    <MapPreview
                        presentation="workspace"
                        sceneId="node-registry"
                        label="Node map"
                        center={fallbackCenter}
                        initialCamera={initialCamera}
                        settingsOpen={settingsOpen}
                        onSettingsOpenChange={changeSettingsOpen}
                        layersOpen={layersOpen}
                        onLayersOpenChange={changeLayersOpen}
                        scene={scene}
                        selectedId={locatedNode ?? null}
                        focusRequest={focusRequest}
                        routeFitRequest={
                            dockRouteFit?.receptionId === reception ? dockRouteFit : undefined
                        }
                        regional
                        onPick={pick}
                        clusterPickRevision={clusterPickRevision}
                        onClearSelection={clearSelection}
                        onClusterToggle={(enabled) => {
                            cancelClusterPick();
                            setClustered(enabled);
                        }}
                        onViewportNodesChange={setViewportNodes}
                    />
                    <Collapsible
                        className="map-workspace-nodes"
                        open={nodesOpen}
                        onOpenChange={(open) => {
                            cancelClusterPick();
                            changeNodesOpen(open);
                        }}
                    >
                        <CollapsibleTrigger
                            className="map-preview-button map-workspace-node-toggle"
                            aria-label={nodesOpen ? "Hide nodes" : "Show nodes"}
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
                                <path d={nodesOpen ? "m15 4-8 8 8 8" : "m9 4 8 8-8 8"} />
                            </svg>
                        </CollapsibleTrigger>
                        <CollapsiblePanel
                            className="map-workspace-node-panel"
                            id="map-active-panel"
                            keepMounted
                        >
                            <MapActivePanel
                                anchors={anchors}
                                viewportIds={viewportNodes}
                                active={currentActive}
                                headerRef={measureNodesHeader}
                                onSelectNode={select}
                                onSelectReception={selectReception}
                                onOpenFinder={cancelClusterPick}
                                onClear={clearSelection}
                                onExitCluster={exitOverlap}
                            />
                        </CollapsiblePanel>
                    </Collapsible>
                </ResizablePanel>
                <ResizableHandle
                    className="map-workspace-resize"
                    aria-label="Resize incoming packets"
                >
                    <span aria-hidden="true" />
                </ResizableHandle>
                <ResizablePanel
                    className="map-workspace-packets"
                    id="incoming-packets"
                    defaultSize={40}
                    minSize={
                        minimumPacketsHeight === null ? undefined : `${minimumPacketsHeight}px`
                    }
                    maxSize={75}
                    collapsible
                    collapsedSize={`${collapsedHeight}px`}
                >
                    <header className="map-workspace-packet-header" ref={packetsHeader}>
                        <Button
                            className="map-preview-button map-workspace-packet-toggle"
                            ref={packetsToggle}
                            aria-label={packetsOpen ? "Hide packets" : "Show packets"}
                            aria-expanded={packetsOpen}
                            aria-controls="incoming-packets-body"
                            onClick={() => {
                                if (packetsOpen) panels.collapse("incoming-packets");
                                else panels.expand("incoming-packets");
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
                                <path d={packetsOpen ? "m4 8 8 8 8-8" : "m4 16 8-8 8 8"} />
                            </svg>
                        </Button>
                        <div className="map-workspace-packet-context">
                            <h2>Incoming packets</h2>
                            <p>
                                Receptions · not map-filtered
                                <span className="ks-visually-hidden">
                                    {" "}
                                    · Receptions are not filtered by map position.
                                </span>
                            </p>
                        </div>
                    </header>
                    <div
                        className="map-workspace-packet-body"
                        id="incoming-packets-body"
                        ref={packetsBody}
                        hidden={!packetsOpen}
                    >
                        <PacketTrafficReceptions
                            traffic={traffic}
                            compact={compact}
                            onActivate={activateDockReception}
                            selectedId={reception}
                            onNavigate={
                                reception ? (row) => activateDockReception(row, true) : undefined
                            }
                            selectionControls="map-active-panel"
                            preserveScroll
                        />
                    </div>
                </ResizablePanel>
            </Resizable>
        </section>
    );
}
