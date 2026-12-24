import { Button } from "@ui-sdk/react/button";
import { CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { createResizableController, Resizable, ResizablePanel } from "@ui-sdk/react/resizable";
import {
    createContext,
    memo,
    use,
    useCallback,
    useEffect,
    useEffectEvent,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    useSyncExternalStore,
    type ComponentProps,
    type ReactNode,
} from "react";
import { useStore } from "zustand";
import { MapPreview, type MapPreviewScene } from "../../components/map/map-preview";
import type { LiveFlowSource } from "../../components/map/map-preview-flow";
import {
    rowHeight as packetRowHeight,
    type PacketTableRow,
} from "../../components/packets/packet-table";
import { PacketViewSwitch } from "../../components/packets/packet-view-switch";
import { PathSession, type Coordinates } from "../../components/packets/path-investigation";
import { WorkspaceResizeHandle } from "../../components/ui/workspace-resize-handle";
import { useGeography } from "../../geography";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { clearGroup, useInvestigationSearch } from "../../receptions/investigation-search";
import { hasPrefixWarning, nodeName, nodePrefix, nodeRole } from "../nodes/node-list";
import { GroupRefresh } from "../packets/group-overview";
import { usePacketFilterControls } from "../packets/packet-filter-controls";
import { useReopenGroup } from "../packets/use-group-evidence";
import { useReceptionDetail } from "../packets/packet-overview";
import {
    MapActivePanel,
    MapPacketFilters,
    type ActiveMapContext,
    type LocatedMapAnchor,
} from "./map-active-panel";
import {
    mapCoordinates,
    useInitialMapCenter,
    useMapNodeDetails,
    useSelectedReceptionRoute,
} from "./map-data";
import { PacketTrafficReceptions } from "../packets/packet-traffic-receptions";
import { MapGeographyControls } from "./map-group-inspector";
import { MapSidebarLayout } from "./map-sidebar-layout";
import { useMapGroups } from "./use-map-groups";
import { subscribeLiveMap } from "./live-map-flow";
import "../packets/packet-traffic-workspace.css";
import "./map-page.css";

const compactPackets = "(width < 64rem)";
const fallbackCenter = [23.9036, 54.8985] as const;
const visibleContext = { kind: "visible" } as const;
type LocalMapContext = Extract<ActiveMapContext, { kind: "visible" | "cluster" }>;

const WorkspacePanel = memo(MapActivePanel);
const WorkspacePreview = memo(MapPreview);
const WorkspacePacketSwitch = memo(PacketViewSwitch);
const packetResizeHandle = (
    <WorkspaceResizeHandle className="map-workspace-resize" aria-label="Resize incoming packets" />
);

type WorkspaceSidebarProps = Omit<ComponentProps<typeof MapActivePanel>, "hidden"> &
    Omit<ComponentProps<typeof MapSidebarLayout>, "children"> & { filters: ReactNode };

const WorkspaceSidebar = memo(function WorkspaceSidebar({
    desktop,
    open,
    onOpenChange,
    filters,
    ...panel
}: WorkspaceSidebarProps) {
    return (
        <MapSidebarLayout desktop={desktop} open={open} onOpenChange={onOpenChange}>
            <CollapsibleTrigger
                className="map-preview-button map-workspace-node-toggle"
                aria-label={filters ? "Collapse panel" : open ? "Hide nodes" : "Show nodes"}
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
                    <path d={open ? "m15 4-8 8 8 8" : "m9 4 8 8-8 8"} />
                </svg>
            </CollapsibleTrigger>
            <CollapsiblePanel
                className="map-workspace-node-panel"
                id="map-active-panel"
                keepMounted
            >
                <WorkspacePanel {...panel} hidden={!!filters} />
                {filters}
            </CollapsiblePanel>
        </MapSidebarLayout>
    );
});

// Let packet geography refresh inside the controls without re-rendering the map.
const PacketGeography = createContext<ReactNode>(null);
const geographySlot = <PacketGeography.Consumer>{(controls) => controls}</PacketGeography.Consumer>;

function WorkspaceMap({ geographyControls, ...props }: ComponentProps<typeof MapPreview>) {
    return (
        <PacketGeography value={geographyControls}>
            <WorkspacePreview {...props} geographyControls={geographyControls && geographySlot} />
        </PacketGeography>
    );
}

function subscribeToPacketWidth(notify: () => void) {
    const query = matchMedia(compactPackets);
    query.addEventListener("change", notify);
    return () => query.removeEventListener("change", notify);
}

export default function MapPage() {
    const { search, updateSearch } = useInvestigationSearch();
    const nodes = useStore(nodeRegistryStore, (state) => state.nodesById);
    const minimum = useStore(nodeRegistryStore, (state) => state.minimumAdvertPrefixBytes);
    const minimumHopPrefixBytes = useStore(
        nodeRegistryStore,
        (state) => state.minimumHopPrefixBytes,
    );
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
        for (const node of nodes.values()) {
            const coordinates = mapCoordinates(node.location);
            if (!coordinates) continue;
            located.set(node.id, {
                id: node.id,
                name: nodeName(node),
                role: nodeRole(node),
                publicKey: node.publicKey,
                regionCode: node.regionCode,
                observer: node.actsAsObserver,
                warning: node.hasAcceptedAdvert && hasPrefixWarning(nodePrefix(node), minimum),
                coordinates,
            });
        }
        return located;
    }, [nodes, minimum]);
    const currentAnchors = useEffectEvent(() => anchorsById);
    const { from, packetSearch, observerIds, packetTypes, regionCodes } = search;
    const liveFlow = useMemo<LiveFlowSource | undefined>(
        () =>
            from || packetSearch || minimumHopPrefixBytes === null
                ? undefined
                : (accept, availableSlots) =>
                      subscribeLiveMap(
                          { observerIds, packetTypes, regionCodes },
                          currentAnchors,
                          minimumHopPrefixBytes,
                          accept,
                          availableSlots,
                      ),
        [from, packetSearch, minimumHopPrefixBytes, observerIds, packetTypes, regionCodes],
    );
    const packets = useMapGroups(anchorsById);
    const geography = useGeography();
    const areaId = packets.selectedScope?.startsWith("#")
        ? geography?.associations.scopes[packets.selectedScope]
        : undefined;
    const intendedArea = areaId
        ? geography?.areas.features.find(({ id }) => id === areaId)
        : undefined;
    const { traffic, groups, selectedId, switching, modeCheck, evidence } = packets;
    const { open: filtersOpen, setOpen: setFiltersOpen } = packets.filters;
    const filterTrigger = useRef<HTMLButtonElement>(null);
    const filters = usePacketFilterControls(packets.filters, traffic.referenceTime, {
        layout: "map",
        hideIcon: true,
        open: filtersOpen,
        setOpen: changeFiltersOpen,
        triggerRef: filterTrigger,
        railId: "map-packet-filters",
    });
    const hasReceptions = traffic.loadedReceptions > 0;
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
    const [desktop, setDesktop] = useState(() => matchMedia("(min-width: 48rem)").matches);
    const [nodesOpen, setNodesOpen] = useState(desktop);
    const panelOpen = nodesOpen || filtersOpen;
    const [settingsOpen, setSettingsOpen] = useState(false);
    const [layersOpen, setLayersOpen] = useState(false);
    const [localContext, setLocalContext] = useState<LocalMapContext>(visibleContext);
    const [packetsOpen, setPacketsOpen] = useState(true);
    const [panels] = useState(createResizableController);
    const useDefaultPacketsSize = useRef(true);
    const packetsToggle = useRef<HTMLButtonElement>(null);
    const groupsOption = useRef<HTMLButtonElement>(null);
    const receptionsOption = useRef<HTMLButtonElement>(null);
    const packetsBody = useRef<HTMLDivElement>(null);
    const packetsHeader = useRef<HTMLElement>(null);
    const mapView = useRef<HTMLDivElement>(null);
    const getLeftInset = useCallback(() => {
        const view = mapView.current;
        const panel = view?.querySelector(".map-workspace-nodes[data-open]");
        if (!view || !panel) return 0;
        const edge = view.querySelector(".map-sidebar-resize") ?? panel;
        const inset = edge.getBoundingClientRect().right - view.getBoundingClientRect().left;
        // On phones the inspector covers the map; frame for when it is folded away.
        return view.clientWidth - inset < 128 ? 0 : inset;
    }, []);
    const [collapsedHeight, setCollapsedHeight] = useState(48);
    const [minimumPacketsHeight, setMinimumPacketsHeight] = useState<number | null>(null);
    const [minimumMapHeight, setMinimumMapHeight] = useState<number | null>(null);
    const [clustered, setClustered] = useState(false);
    const [focusRequest, setFocusRequest] = useState(0);
    const session = use(PathSession);
    const [requestedFit, setRequestedFit] = useState<{
        id: string;
        includeMarkers?: boolean;
        points?: readonly Coordinates[];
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
    const { reception, node, group } = search;
    const reopenGroup = useReopenGroup(group);
    const initialGroupFit = useMemo(
        () => (group ? { id: group, getLeftInset, includeMarkers: true } : undefined),
        [group, getLeftInset],
    );
    const selection = group ?? reception ?? node;
    const activeFit = requestedFit?.id === selection ? requestedFit : undefined;
    const readyToFit =
        evidence.loaded > 0 && !evidence.loading && (registryComplete || registryInterrupted);
    const routeReception = group ? undefined : reception;
    useLayoutEffect(() => {
        if (routeReception && session?.reception === routeReception && session.target) {
            setRequestedFit({ id: routeReception, points: session.target, getLeftInset });
            session.setTarget();
        }
    }, [routeReception, session, getLeftInset]);
    useEffect(() => {
        setRequestedFit((request) => (request?.id === selection ? request : undefined));
    }, [selection]);
    const receptionDetail = useReceptionDetail(routeReception).data;
    const assessment =
        receptionDetail?.id === routeReception ? receptionDetail?.pathAssessment : null;
    const packet = receptionDetail?.packet;
    const floodHistory =
        assessment?.pathKind === "FLOOD_HISTORY" &&
        assessment.status !== "POLICY_EXCLUDED" &&
        !assessment.status.startsWith("UNSUPPORTED") &&
        packet?.__typename === "MeshPacket" &&
        (packet.routeType === "FLOOD" || packet.routeType === "TRANSPORT_FLOOD") &&
        packet.payload?.__typename !== "TracePayload";
    const receptionRoute = useSelectedReceptionRoute(
        anchorsById,
        routeReception,
        floodHistory ? assessment.hops : undefined,
    );
    const route = group ? evidence.scene : receptionRoute;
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
        if (group) return { kind: "group", id: group };
        if (routeReception) return { kind: "reception", id: routeReception };
        if (node)
            return {
                kind: "node",
                id: node,
                record: nodeRecord,
                pending: nodePending,
                retry: retryNode,
            };
        return activeLocalContext;
    }, [activeLocalContext, node, nodeRecord, group, routeReception, nodePending, retryNode]);
    const groupVisible = nodesOpen && !filtersOpen && currentActive.kind === "group";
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

    const cancelClusterPick = useCallback(() => {
        clusterPickRevision.current += 1;
    }, []);

    const dismissMobileControls = useCallback(() => {
        if (matchMedia("(max-width: 47.99rem)").matches) {
            setSettingsOpen(false);
            setLayersOpen(false);
        }
    }, []);

    const changeNodesOpen = useCallback(
        (open: boolean) => {
            if (open) dismissMobileControls();
            setFiltersOpen(false);
            setNodesOpen(open);
        },
        [dismissMobileControls, setFiltersOpen],
    );

    const changeSidebarOpen = useCallback(
        (open: boolean) => {
            cancelClusterPick();
            changeNodesOpen(open);
        },
        [cancelClusterPick, changeNodesOpen],
    );

    useLayoutEffect(() => {
        if (!routeReception && !node && !group) return;
        cancelClusterPick();
        overlapOrigin.current = null;
        setLocalContext(visibleContext);
        changeNodesOpen(true);
    }, [node, routeReception, group, cancelClusterPick, changeNodesOpen]);

    const presentedGroup = useRef<{ id: string; visible: boolean } | null>(null);
    useLayoutEffect(() => {
        // A new selection already reads the overview, even if its panel opens one render later.
        const previous = presentedGroup.current;
        if (previous && previous.id === group) {
            if (!previous.visible && groupVisible) reopenGroup();
            previous.visible = groupVisible;
        } else {
            presentedGroup.current = group && groupVisible ? { id: group, visible: true } : null;
        }
    }, [group, groupVisible, reopenGroup]);

    function changeFiltersOpen(open: boolean) {
        cancelClusterPick();
        if (open) dismissMobileControls();
        else filterTrigger.current?.focus({ preventScroll: true });
        setFiltersOpen(open);
    }

    const changeSettingsOpen = useCallback(
        (open: boolean) => {
            cancelClusterPick();
            if (open && matchMedia("(max-width: 47.99rem)").matches) changeNodesOpen(false);
            setSettingsOpen(open);
        },
        [cancelClusterPick, changeNodesOpen],
    );

    const changeLayersOpen = useCallback(
        (open: boolean) => {
            cancelClusterPick();
            if (open && matchMedia("(max-width: 47.99rem)").matches) changeNodesOpen(false);
            setLayersOpen(open);
        },
        [cancelClusterPick, changeNodesOpen],
    );

    useLayoutEffect(() => {
        const narrow = matchMedia("(max-width: 47.99rem)");
        const adaptPanels = () => {
            setDesktop(!narrow.matches);
            if (narrow.matches && (settingsOpen || layersOpen)) changeNodesOpen(false);
        };
        narrow.addEventListener("change", adaptPanels);
        adaptPanels();
        return () => narrow.removeEventListener("change", adaptPanels);
    }, [settingsOpen, layersOpen, changeNodesOpen]);

    const measureNodesHeader = useCallback((header: HTMLElement | null) => {
        const panel = header?.closest<HTMLElement>(".map-sidebar-layout");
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
            if (body.hidden) return;
            const chrome =
                header.getBoundingClientRect().height +
                tableHeader.getBoundingClientRect().height +
                (scroller.offsetHeight - scroller.clientHeight);
            const row = scroller.querySelector<HTMLElement>("[data-reception-id]");
            const height = row?.getBoundingClientRect().height || packetRowHeight;
            if (useDefaultPacketsSize.current) {
                panels.resize("incoming-packets", `${Math.ceil(chrome + 3 * height)}px`, {
                    reason: "resize",
                });
            }
            const minimum = Math.ceil(chrome + height);
            if (minimum !== minimumPacketsHeight) setMinimumPacketsHeight(minimum);
        };
        const observer = new ResizeObserver(measure);
        observer.observe(header);
        observer.observe(tableHeader);
        observer.observe(scroller);
        const row = scroller.querySelector("[data-reception-id]");
        if (row) observer.observe(row);
        measure();
        return () => observer.disconnect();
    }, [panels, packetsOpen, hasReceptions, traffic.mode, minimumPacketsHeight]);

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
            const minimum = Math.ceil(
                Math.max(
                    availableHeight * 0.25,
                    chromeHeight + railOffset + button.getBoundingClientRect().height + 1,
                ),
            );
            if (minimum !== minimumMapHeight) setMinimumMapHeight(minimum);
        };
        const observer = new ResizeObserver(measure);
        for (const element of [view, controls, rail, button, group]) observer.observe(element);
        measure();
        return () => observer.disconnect();
    }, [panelOpen, minimumMapHeight]);

    const select = useCallback(
        (id: string) => {
            cancelClusterPick();
            if (!nodes.has(id)) return;
            setLocalContext(visibleContext);
            if (node === id && !reception) setFocusRequest((value) => value + 1);
            else
                updateSearch((current) => ({
                    ...current,
                    ...clearGroup,
                    packetMode: groups ? "groups" : "receptions",
                    node: id,
                    reception: undefined,
                }));
            changeNodesOpen(true);
            overlapOrigin.current = null;
        },
        [cancelClusterPick, nodes, node, reception, updateSearch, groups, changeNodesOpen],
    );

    const dismissLocalContext = useCallback(() => {
        cancelClusterPick();
        setLocalContext(visibleContext);
        overlapOrigin.current = null;
    }, [cancelClusterPick]);

    const clearSelection = useCallback(() => {
        dismissLocalContext();
        if (reception || node || group)
            updateSearch((current) => ({
                ...current,
                ...clearGroup,
                packetMode: groups ? "groups" : "receptions",
                node: undefined,
                reception: undefined,
            }));
    }, [dismissLocalContext, reception, node, group, updateSearch, groups]);

    function activatePacket(row: PacketTableRow, replace = false) {
        if (switching) return;
        dismissLocalContext();
        if (!row.group || (groupVisible && row.id === group))
            setRequestedFit({ id: row.id, includeMarkers: Boolean(row.group), getLeftInset });
        packets.activate(row, replace);
        changeNodesOpen(true);
    }

    const pick = useCallback(
        (ids: readonly string[]) => {
            const available = ids.filter((id) => anchorsById.has(id));
            if (!available.length) return;
            if (available.length === 1) select(available[0]);
            else {
                changeNodesOpen(true);
                const origin = document.activeElement;
                overlapOrigin.current = origin instanceof HTMLCanvasElement ? origin : null;
                setLocalContext({ kind: "cluster", ids: available, pick: ++clusterPick.current });
            }
        },
        [anchorsById, select, changeNodesOpen],
    );

    const exitOverlap = useCallback(
        (restoreFocus: boolean) => {
            const origin = overlapOrigin.current;
            dismissLocalContext();
            if (restoreFocus && origin?.isConnected) origin.focus();
        },
        [dismissLocalContext],
    );

    const focusNode = useCallback(() => {
        const point = mapCoordinates(nodeRecord?.location ?? null);
        if (node && point) setRequestedFit({ id: node, points: [point], getLeftInset });
    }, [nodeRecord, node, getLeftInset]);

    const prepareAreaFit = useCallback(() => {
        setSettingsOpen(false);
        setLayersOpen(false);
        if (matchMedia("(max-width: 47.99rem)").matches) {
            changeNodesOpen(false);
            return 0;
        }
        return getLeftInset();
    }, [changeNodesOpen, getLeftInset]);

    const toggleCluster = useCallback(
        (enabled: boolean) => {
            cancelClusterPick();
            setClustered(enabled);
        },
        [cancelClusterPick],
    );

    const changePacketLayout = useCallback<
        NonNullable<ComponentProps<typeof Resizable>["onLayoutChange"]>
    >(
        (_, { reason }) => {
            if (reason !== "resize") useDefaultPacketsSize.current = false;
            const open = !panels.isCollapsed("incoming-packets");
            if (!open && packetsBody.current?.contains(document.activeElement))
                packetsToggle.current?.focus();
            if (open !== packetsOpen) setPacketsOpen(open);
        },
        [panels, packetsOpen],
    );

    const packetInspector =
        currentActive.kind === "group" || currentActive.kind === "reception"
            ? {
                  packets,
                  onSelectReception: activatePacket,
                  onFocusPoints: (points: readonly Coordinates[]) => {
                      if (selection && points.length)
                          setRequestedFit({ id: selection, points, getLeftInset });
                  },
              }
            : undefined;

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
                onLayoutChange={changePacketLayout}
            >
                <ResizablePanel
                    className="map-workspace-view"
                    ref={mapView}
                    minSize={minimumMapHeight === null ? 25 : `${minimumMapHeight}px`}
                >
                    <WorkspaceMap
                        presentation="workspace"
                        sceneId="node-registry"
                        label="Node map"
                        center={fallbackCenter}
                        initialCamera={initialCamera}
                        settingsOpen={settingsOpen}
                        onSettingsOpenChange={changeSettingsOpen}
                        layersOpen={layersOpen}
                        onLayersOpenChange={changeLayersOpen}
                        geographyControls={
                            group && (
                                <MapGeographyControls
                                    key={group}
                                    packets={packets}
                                    onOpenInspector={() => changeNodesOpen(true)}
                                    onOpenLayers={() => changeLayersOpen(true)}
                                    onFit={() => {
                                        if (initialGroupFit)
                                            setRequestedFit({ ...initialGroupFit });
                                    }}
                                />
                            )
                        }
                        scene={scene}
                        intendedArea={intendedArea}
                        intendedScope={packets.selectedScope}
                        prepareAreaFit={prepareAreaFit}
                        liveFlow={liveFlow}
                        selectedId={locatedNode ?? null}
                        focusRequest={focusRequest}
                        routeFitRequest={activeFit ?? (readyToFit ? initialGroupFit : undefined)}
                        regional
                        onPick={pick}
                        clusterPickRevision={clusterPickRevision}
                        onClearSelection={clearSelection}
                        onClusterToggle={toggleCluster}
                        onViewportNodesChange={setViewportNodes}
                    />
                    <WorkspaceSidebar
                        desktop={desktop}
                        open={panelOpen}
                        onOpenChange={changeSidebarOpen}
                        anchors={anchors}
                        viewportIds={viewportNodes}
                        active={currentActive}
                        headerRef={measureNodesHeader}
                        onSelectNode={select}
                        onInspectNeighbor={select}
                        onFocusNode={focusNode}
                        packetInspector={packetInspector}
                        onOpenFinder={cancelClusterPick}
                        onClear={clearSelection}
                        onExitCluster={exitOverlap}
                        filters={
                            filtersOpen && (
                                <MapPacketFilters
                                    headerRef={measureNodesHeader}
                                    reset={filters.reset}
                                    onClose={() => changeFiltersOpen(false)}
                                >
                                    {filters.railFields}
                                </MapPacketFilters>
                            )
                        }
                    />
                </ResizablePanel>
                {packetResizeHandle}
                <ResizablePanel
                    className="map-workspace-packets"
                    id="incoming-packets"
                    defaultSize="13rem"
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
                            <h2>Packets</h2>
                            <span className="ks-visually-hidden">
                                Receptions are not filtered by map position.
                            </span>
                        </div>
                        <div className="map-workspace-packet-controls">
                            {filters.toolbar}
                            <WorkspacePacketSwitch
                                mode={groups ? "groups" : "receptions"}
                                onModeChange={packets.setMode}
                                checkStatusId={modeCheck ? "map-mode-message" : undefined}
                                groupsRef={groupsOption}
                                receptionsRef={receptionsOption}
                            />
                        </div>
                        {modeCheck?.failed && (
                            <div className="packets-mode-check-actions map-mode-check">
                                <span
                                    id="map-mode-message"
                                    role="status"
                                    aria-label="Packet view update"
                                >
                                    Couldn’t verify which reception to show.
                                </span>
                                <Button
                                    className="ks-reception-step"
                                    aria-label="Retry reception check"
                                    aria-describedby="map-mode-message"
                                    onClick={() => {
                                        receptionsOption.current?.focus({
                                            preventScroll: true,
                                        });
                                        modeCheck.retry();
                                    }}
                                >
                                    Retry
                                </Button>
                                <Button
                                    className="ks-reception-step"
                                    aria-label="Cancel reception check"
                                    aria-describedby="map-mode-message"
                                    onClick={() => {
                                        groupsOption.current?.focus({
                                            preventScroll: true,
                                        });
                                        modeCheck.cancel();
                                    }}
                                >
                                    Cancel
                                </Button>
                            </div>
                        )}
                        {!modeCheck?.failed && (
                            <span
                                className="map-packet-view-status"
                                id="map-mode-message"
                                role="status"
                                aria-label="Packet view update"
                            >
                                {modeCheck
                                    ? "Checking which reception to show…"
                                    : switching && "Switching packet view…"}
                            </span>
                        )}
                        {!modeCheck &&
                            !switching &&
                            (filtersOpen || !nodesOpen || !packets.group || search.inspect) && (
                                <GroupRefresh retry={packets.retryRefresh} />
                            )}
                    </header>
                    <div
                        className="map-workspace-packet-body"
                        id="incoming-packets-body"
                        ref={packetsBody}
                        hidden={!packetsOpen}
                        aria-busy={switching}
                        inert={switching}
                        data-agent-hidden={switching ? "" : undefined}
                    >
                        <PacketTrafficReceptions
                            traffic={traffic}
                            compact={compact && traffic.mode !== "groups"}
                            onActivate={activatePacket}
                            selectedId={selectedId}
                            onNavigate={selectedId ? (row) => activatePacket(row, true) : undefined}
                            selectionControls="map-active-panel"
                            preserveScroll
                        />
                    </div>
                </ResizablePanel>
            </Resizable>
        </section>
    );
}
