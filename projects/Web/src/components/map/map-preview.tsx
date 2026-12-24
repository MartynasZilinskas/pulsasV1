import { Button } from "@ui-sdk/react/button";
import { Radio, RadioGroup } from "@ui-sdk/react/radio";
import { Switch, SwitchThumb } from "@ui-sdk/react/switch";
import { MapWorkspaceControls, type NeighborControl } from "./map-workspace-controls";
import { MapOverlap } from "./map-overlap-view";
import { overlapFan, screenOverlaps, type ScreenOverlap } from "./map-overlap";
import {
    ErrorEvent as MapLibreErrorEvent,
    LngLatBounds,
    Map as MapLibre,
    Popup,
    type GeoJSONSource,
    type GeoJSONFeatureDiff,
    type MapGeoJSONFeature,
} from "maplibre-gl";
import {
    useEffect,
    useEffectEvent,
    useId,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    type ReactNode,
    type RefObject,
} from "react";
import {
    clearBasemap,
    installBasemap,
    isBasemapError,
    loadBasemap,
    restrictMapRequest,
    type MapPreviewTheme,
} from "./map-preview-basemap-style";
import { mountLiveFlow } from "./map-live-flow";
import {
    playPreviewFlow,
    type FlowPlayback,
    type LiveFlowSource,
    type PreviewFlowInput,
} from "./map-preview-flow";
import {
    ambiguousLayer,
    applyMapPreviewTheme,
    branchProperties,
    chosenSource,
    clusterLayer,
    empty,
    evidenceLabelLayer,
    excludeRaisedLabels,
    flowLayers,
    flowSource,
    gapHopLayer,
    gapLayer,
    hopLayer,
    intendedAreaSource,
    labelLayer,
    labelZoom,
    loadPreviewImages,
    markerLayer,
    neighborSource,
    offlineStyle,
    pathLayer,
    previewId,
    previewRoles,
    raisedAmbiguousLayer,
    raisedHopLayer,
    raisedLabelLayer,
    raisedLayer,
    roleImageId,
    roleLayer,
    roleZoom,
    weakPathHaloLayer,
    weakPathLayer,
    type PreviewRoleColors,
} from "./map-preview-style";
import { NodeRoleIcon, nodeRoles, type NodeRole } from "../nodes/node-role";
import { PanelIconButton } from "../ui/panel";
import "./maplibre-worker";
import "maplibre-gl/dist/maplibre-gl.css";
import "./map-preview.css";

type Coordinates = readonly [longitude: number, latitude: number];
type Marker = {
    id: string;
    coordinates: Coordinates;
    label: string;
    name?: string;
    role?: NodeRole;
    prefix?: string;
    presentation?: "node" | "gap";
    confidence?: "strong" | "weak";
    branch?: number;
    ambiguous?: boolean;
};
type Path = {
    id: string;
    coordinates: readonly Coordinates[];
    confidence?: "strong" | "weak";
    branch?: number;
};

export type MapPreviewScene = {
    markers: readonly Marker[];
    paths: readonly Path[];
    neighbors?: readonly {
        id: string;
        coordinates: readonly [Coordinates, Coordinates];
        bidirectional: boolean;
    }[];
    zoom?: number;
    clustered?: boolean;
};

type MapPreviewProps = {
    sceneId: string;
    label: string;
    center: Coordinates;
    initialCamera?: {
        center: Coordinates | null | undefined;
        registryComplete: boolean;
        registryInterrupted: boolean;
    };
    scene: MapPreviewScene;
    intendedArea?: GeoJSON.Feature<GeoJSON.Polygon | GeoJSON.MultiPolygon, { name: string }>;
    intendedScope?: string;
    prepareAreaFit?: () => number;
    selectedId: string | null;
    focusRequest: number;
    routeFitRequest?: {
        getLeftInset: () => number;
        includeMarkers?: boolean;
        points?: readonly Coordinates[];
    };
    regional?: boolean;
    onPick: (ids: readonly string[]) => void;
    clusterPickRevision?: RefObject<number>;
    onClearSelection?: () => void;
    onClusterToggle?: (clustered: boolean) => void;
    neighborControl?: NeighborControl;
    onViewportNodesChange?: (ids: readonly string[] | null) => void;
    flow?: PreviewFlowInput;
    liveFlow?: LiveFlowSource;
    playback?: FlowPlayback | null;
    onFlowFinish?: () => void;
    renderControls?: (ready: boolean) => ReactNode;
    geographyControls?: ReactNode;
    presentation?: "specimen" | "workspace";
    settingsOpen?: boolean;
    onSettingsOpenChange?: (open: boolean) => void;
    layersOpen?: boolean;
    onLayersOpenChange?: (open: boolean) => void;
};

function renderedIds(features: readonly MapGeoJSONFeature[]): string[] {
    const ids = new Set<string>();
    for (const { properties } of features) {
        const id: unknown = properties[previewId];
        if (typeof id === "string") ids.add(id);
    }
    return [...ids];
}

function markerProperties(marker: Marker, roleColors: PreviewRoleColors) {
    const { id, label, name, role, confidence, ambiguous, presentation, prefix } = marker;
    return {
        [previewId]: id,
        name: name ?? label,
        presentation: presentation ?? "node",
        ...(role && { roleImage: roleImageId(role), ...roleColors.get(role) }),
        ...(confidence && { confidence, hopLabel: label }),
        ...(marker.branch !== undefined && branchProperties(marker.branch)),
        ...(presentation === "gap" && { prefix, hopLabel: label }),
        ambiguous: ambiguous ?? false,
    };
}

function markerFeature(
    marker: Marker,
    roleColors: PreviewRoleColors,
): GeoJSON.Feature<GeoJSON.Point> {
    return {
        type: "Feature",
        geometry: { type: "Point", coordinates: [...marker.coordinates] },
        properties: markerProperties(marker, roleColors),
    };
}

function updateMarkers(
    source: GeoJSONSource,
    previous: ReadonlyMap<string, Marker> | undefined,
    next: ReadonlyMap<string, Marker>,
    roleColors: PreviewRoleColors,
) {
    if (!previous) {
        return source.setData({
            type: "FeatureCollection",
            features: [...next.values()].map((marker) => markerFeature(marker, roleColors)),
        });
    }
    const remove = [...previous.keys()].filter((id) => !next.has(id));
    const add: GeoJSON.Feature<GeoJSON.Point>[] = [];
    const update: GeoJSONFeatureDiff[] = [];
    for (const [id, marker] of next) {
        const old = previous.get(id);
        if (!old) {
            add.push(markerFeature(marker, roleColors));
            continue;
        }
        if (marker === old) continue;
        const moved =
            marker.coordinates[0] !== old.coordinates[0] ||
            marker.coordinates[1] !== old.coordinates[1];
        const propertiesChanged =
            marker.label !== old.label ||
            marker.name !== old.name ||
            marker.role !== old.role ||
            marker.confidence !== old.confidence ||
            marker.branch !== old.branch ||
            marker.ambiguous !== old.ambiguous ||
            marker.presentation !== old.presentation ||
            marker.prefix !== old.prefix;
        if (!moved && !propertiesChanged) continue;
        const properties = propertiesChanged ? markerProperties(marker, roleColors) : undefined;
        update.push({
            id,
            ...(moved && { newGeometry: { type: "Point", coordinates: [...marker.coordinates] } }),
            ...(properties && {
                // Clearing all properties in a diff can leave the rendered tile without its marker tags.
                removeProperties: Object.keys(markerProperties(old, roleColors)).filter(
                    (key) => !Object.hasOwn(properties, key),
                ),
                addOrUpdateProperties: Object.entries(properties).map(([key, value]) => ({
                    key,
                    value,
                })),
            }),
        });
    }
    if (remove.length || add.length || update.length)
        return source.updateData({ remove, add, update });
}

function syncMapSize(map: MapLibre) {
    const container = map.getContainer();
    const canvas = map.getCanvas();
    if (
        canvas.clientHeight !== container.clientHeight ||
        canvas.clientWidth !== container.clientWidth
    )
        map.resize().redraw();
}

function followPacketDock(map: MapLibre, split: HTMLElement) {
    const container = map.getContainer();
    const update = () => {
        if (split.hasAttribute("data-dragging")) {
            // Stop overscanning at the Mercator limits, where a taller canvas would move the camera.
            const { lng } = map.getCenter();
            const centerY = map.getCanvas().clientHeight / 2;
            const latitudeLimit = 85.051129;
            const north = centerY - map.project([lng, latitudeLimit]).y;
            const south = map.project([lng, -latitudeLimit]).y - centerY;
            const height = Math.floor(Math.min(split.clientHeight, 2 * north, 2 * south));
            container.style.setProperty("--map-drag-height", `${height}px`);
        } else {
            container.style.removeProperty("--map-drag-height");
        }
        // MapLibre throttles its own observer, which can otherwise leave a stale crop on release.
        syncMapSize(map);
    };
    const drag = new MutationObserver(update);
    drag.observe(split, { attributes: true, attributeFilter: ["data-dragging"] });
    const size = new ResizeObserver(() => syncMapSize(map));
    size.observe(container);
    if (split.hasAttribute("data-dragging")) update();
    return () => {
        drag.disconnect();
        size.disconnect();
        container.style.removeProperty("--map-drag-height");
    };
}

function fitBounds(map: MapLibre, bounds: LngLatBounds, leftInset = 0, duration = 0) {
    syncMapSize(map);
    const container = map.getContainer();
    const width = container.clientWidth;
    const height = container.parentElement!.clientHeight;
    const crop = (container.clientHeight - height) / 2;
    const margin = Math.min(64, Math.floor(Math.min(width - leftInset, height) * 0.22));
    const padding = {
        left: leftInset + margin,
        right: margin,
        top: margin + crop,
        bottom: margin + crop,
    };
    map.fitBounds(bounds, { padding, maxZoom: 14.5, duration, linear: duration > 0 });
}

function fitScene(
    map: MapLibre,
    scene: MapPreviewScene,
    center: Coordinates,
    selectedId: string | null,
) {
    if (scene.zoom !== undefined) {
        const marker = scene.markers.find(({ id }) => id === selectedId) ?? scene.markers[0];
        map.jumpTo({ center: [...(marker?.coordinates ?? center)], zoom: scene.zoom });
        return;
    }
    const points = [
        ...scene.markers.map(({ coordinates }) => coordinates),
        ...scene.paths.flatMap(({ coordinates }) => coordinates),
    ];
    if (points.length === 0) {
        map.jumpTo({ center: [...center], zoom: 11 });
        return;
    }
    const bounds = new LngLatBounds();
    for (const point of points) bounds.extend([...point]);
    fitBounds(map, bounds);
}

function visibleClusters(map: MapLibre) {
    const clusters = new globalThis.Map<
        number,
        { id: number; count: number; coordinates: Coordinates }
    >();
    for (const { properties, geometry } of map.queryRenderedFeatures({ layers: [clusterLayer] })) {
        if (geometry.type !== "Point") continue;
        const id = Number(properties.cluster_id),
            count = Number(properties.point_count);
        const [longitude, latitude] = geometry.coordinates;
        clusters.set(id, { id, count, coordinates: [longitude, latitude] });
    }
    return [...clusters.values()].sort((a, b) => b.count - a.count || a.id - b.id);
}

function projectViewportNodes(map: MapLibre, markers: readonly Marker[]) {
    const { clientWidth: width, clientHeight: height } = map.getCanvas();
    const offsets = new Map<string, number>();
    // Use advertised positions, not rendered features, so clustering and occlusion don't change membership.
    for (const { id, coordinates, presentation } of markers) {
        if (presentation === "gap") continue;
        const { x, y } = map.project([coordinates[0], coordinates[1]]);
        if (x >= 0 && y >= 0 && x <= width && y <= height)
            offsets.set(id, Math.abs(y - height / 2));
    }
    return offsets;
}

const fixtureReportLayers = [
    markerLayer,
    raisedLayer,
    pathLayer,
    weakPathLayer,
    weakPathHaloLayer,
    gapLayer,
    gapHopLayer,
    roleLayer,
    labelLayer,
    evidenceLabelLayer,
    raisedLabelLayer,
    hopLayer,
    raisedHopLayer,
    ambiguousLayer,
    raisedAmbiguousLayer,
];
const minZoom = 0;
const maxZoom = 18;
const selectionFocusDuration = 420;

function frameDiagnosticsEnabled() {
    return new URLSearchParams(window.location.search).has("mapDiagnostics");
}

// Compile the role icon shader at idle, not on the first frame across roleZoom.
// Zero opacity skips the draw, so translate one real marker beyond the viewport.
function prepareRoleIcons(map: MapLibre) {
    const id = "preview-role-warmup";
    function cleanup() {
        map.off("idle", prepare);
        map.off("idle", cleanup);
        if (map.getLayer(id)) map.removeLayer(id);
    }
    function prepare() {
        if (map.getZoom() >= roleZoom) return;
        const { clientWidth, clientHeight } = map.getCanvas();
        if (!clientWidth || !clientHeight) return;
        const marker = map.queryRenderedFeatures({ layers: [markerLayer] })[0];
        const key: unknown = marker?.properties[previewId];
        if (typeof key !== "string") return;
        const role = map.getStyle().layers.find((layer) => layer.id === roleLayer);
        if (role?.type !== "symbol") return;
        // A startup resize fires movestart before the first draw. Keep the layer until
        // idle and shift it beyond the entire non-wrapping world below roleZoom.
        const offset = 512 * 2 ** roleZoom + Math.max(clientWidth, clientHeight);
        map.addLayer({
            ...role,
            id,
            minzoom: 0,
            maxzoom: roleZoom,
            filter: ["==", ["get", previewId], key],
            paint: {
                "icon-translate-anchor": "viewport",
                "icon-translate": [offset, offset],
            },
        });
        map.once("idle", cleanup);
    }
    map.once("idle", prepare);
    if (map.loaded()) map.triggerRepaint();
    return cleanup;
}

function measureAreaInsets(banner: HTMLDivElement | null) {
    const view = banner?.closest<HTMLElement>(".map-workspace-view");
    if (!view) return;
    const sidebar = view.querySelector(".map-sidebar-pane");
    const attribution = view.querySelector(".maplibregl-ctrl-attrib");
    const measure = () => {
        const width = sidebar?.getBoundingClientRect().width ?? 0;
        const height = attribution?.getBoundingClientRect().height ?? 0;
        view.style.setProperty("--map-sidebar-width", `${width}px`);
        view.style.setProperty("--map-attribution-height", `${height}px`);
    };
    const observer = new ResizeObserver(measure);
    if (sidebar) observer.observe(sidebar);
    if (attribution) observer.observe(attribution);
    measure();
    return () => {
        observer.disconnect();
        view.style.removeProperty("--map-sidebar-width");
        view.style.removeProperty("--map-attribution-height");
    };
}

export function MapPreview({
    sceneId,
    label,
    center,
    initialCamera,
    scene,
    intendedArea: selectedArea,
    intendedScope,
    prepareAreaFit,
    selectedId,
    focusRequest,
    routeFitRequest,
    regional = false,
    onPick,
    clusterPickRevision,
    onClearSelection,
    onClusterToggle,
    neighborControl,
    onViewportNodesChange,
    flow,
    liveFlow,
    playback,
    onFlowFinish,
    renderControls,
    geographyControls,
    presentation = "specimen",
    settingsOpen,
    onSettingsOpenChange,
    layersOpen,
    onLayersOpenChange,
}: MapPreviewProps) {
    const container = useRef<HTMLDivElement>(null);
    const artwork = useRef<HTMLDivElement>(null);
    const framing = useRef<{ map: MapLibre; sceneId: string } | null>(null);
    const initialCameraDone = useRef(false);
    const initialBounds = useRef<LngLatBounds | null | undefined>(undefined);
    const savedView = useRef<{ center: Coordinates; zoom: number } | null>(null);
    const markerSnapshot = useRef<{
        source: GeoJSONSource;
        byId: ReadonlyMap<string, Marker>;
    } | null>(null);
    const markerRevision = useRef(0);
    const clusterRequest = useRef(0);
    const basemapErrors = useRef<{
        map: MapLibre;
        installing: boolean;
        fail: (error: unknown) => void;
    } | null>(null);
    const clusterSignature = useRef("[]");
    const lastFocus = useRef(0);
    const lastRouteFit = useRef<typeof routeFitRequest>(undefined);
    const zoomTarget = useRef<number | null>(null);
    const descriptionId = useId();
    const areaLabelId = useId();
    const [attempt, setAttempt] = useState(0);
    const [localSettingsOpen, setLocalSettingsOpen] = useState(false);
    const [localLayersOpen, setLocalLayersOpen] = useState(false);
    const [showScopeAreas, setShowScopeAreas] = useState(true);
    const intendedArea = showScopeAreas ? selectedArea : undefined;
    const [loadedPreview, setLoadedPreview] = useState<{
        map: MapLibre;
        roleColors: PreviewRoleColors;
    } | null>(null);
    const loadedMap = loadedPreview?.map ?? null;
    const roleColors = loadedPreview?.roleColors;
    const [status, setStatus] = useState<"loading" | "ready" | "error">("loading");
    const [theme, setTheme] = useState<MapPreviewTheme>(() =>
        presentation === "workspace" && document.documentElement.dataset.theme === "dark"
            ? "dark"
            : "light",
    );
    const [basemap, setBasemap] = useState<{
        map: MapLibre;
        theme: MapPreviewTheme;
        attempt: number;
        status: "ready" | "error";
    } | null>(null);
    const [basemapAttempt, setBasemapAttempt] = useState(0);
    const [zoom, setZoom] = useState(11);
    const [showCameraDebug] = useState(
        () => presentation === "workspace" && frameDiagnosticsEnabled(),
    );
    const [cameraDebug, setCameraDebug] = useState<string>();
    const [clusters, setClusters] = useState<ReturnType<typeof visibleClusters>>([]);
    const [clusterError, setClusterError] = useState(false);
    const [centerPickMissed, setCenterPickMissed] = useState(false);
    const [spiderfy, setSpiderfy] = useState(true);
    const spiderfyEnabled = presentation === "specimen" && spiderfy;
    const [overlaps, setOverlaps] = useState<ScreenOverlap[]>([]);
    const [expandedOverlap, setExpandedOverlap] = useState<string | null>(null);
    const overlapGroups = useRef<ScreenOverlap[]>([]);
    const overlapFallbacks = useRef<ScreenOverlap[]>([]);
    const openOverlap = useRef<((id: string) => void) | null>(null);
    function cancelPendingMapPick() {
        initialCameraDone.current = true;
        clusterRequest.current += 1;
    }
    const pickCluster = useEffectEvent((ids: readonly string[]) => {
        setExpandedOverlap(null);
        onPick(ids);
    });
    const pick = useEffectEvent((ids: readonly string[]) => {
        const overlap =
            spiderfyEnabled &&
            overlapGroups.current.find((group) =>
                group.nodes.some((node) => ids.includes(node.id)),
            );
        if (overlap && openOverlap.current) openOverlap.current(overlap.id);
        else {
            const fallback =
                spiderfyEnabled &&
                overlapFallbacks.current.find((group) =>
                    group.nodes.some((node) => ids.includes(node.id)),
                );
            onPick(fallback ? fallback.nodes.map(({ id }) => id) : ids);
        }
    });
    const clearPick = useEffectEvent(() => {
        setExpandedOverlap(null);
        onClearSelection?.();
    });
    const finishFlow = useEffectEvent(() => onFlowFinish?.());
    const frameSpecimen = useEffectEvent((map: MapLibre) =>
        fitScene(map, scene, center, selectedId),
    );
    const reportViewportNodes = useEffectEvent((ids: readonly string[] | null) =>
        onViewportNodesChange?.(ids),
    );
    const trackViewportNodes = onViewportNodesChange !== undefined;
    const [longitude, latitude] = center;
    const usesInitialCamera = initialCamera !== undefined;
    const awaitingInitialCenter = usesInitialCamera && initialCamera.center === undefined;
    const mapCenter = initialCamera?.center ?? center;
    const clustered = scene.clustered ?? false;
    // Live workspace markers already invalidate overlaps through marker source events.
    const specimenScene = presentation === "workspace" ? null : scene;
    const markerIndex = useMemo(
        () => new Map(scene.markers.map((marker) => [marker.id, marker])),
        [scene.markers],
    );
    const selected = selectedId === null ? undefined : markerIndex.get(selectedId);
    const startingView = useEffectEvent(() => {
        if (initialCamera && savedView.current) return savedView.current;
        return { center: mapCenter, zoom: 11 };
    });

    useEffect(() => {
        if (presentation !== "workspace") return;
        const root = document.documentElement;
        const observer = new MutationObserver(() =>
            setTheme(root.dataset.theme === "dark" ? "dark" : "light"),
        );
        observer.observe(root, { attributes: true, attributeFilter: ["data-theme"] });
        return () => observer.disconnect();
    }, [presentation]);

    useEffect(() => {
        if (!loadedMap || !showCameraDebug) return;
        const update = () => {
            const { lat, lng } = loadedMap.getCenter();
            setCameraDebug(
                `Zoom: ${loadedMap.getZoom().toFixed(2)} · Center: ${lat.toFixed(5)}, ${lng.toFixed(5)}`,
            );
        };
        loadedMap.on("move", update);
        update();
        return () => {
            loadedMap.off("move", update);
        };
    }, [loadedMap, showCameraDebug]);

    async function expandCluster(
        map: MapLibre,
        id: number,
        coordinates: Coordinates,
        control?: HTMLElement,
    ) {
        const source = map.getSource<GeoJSONSource>("markers");
        if (!source || !map.isSourceLoaded("markers")) return;
        const frame = framing.current;
        const revision = markerRevision.current;
        const request = ++clusterRequest.current;
        const pickRevision = clusterPickRevision?.current;
        const current = () =>
            framing.current === frame &&
            markerRevision.current === revision &&
            clusterRequest.current === request &&
            clusterPickRevision?.current === pickRevision &&
            map.getSource("markers") === source;
        try {
            if (presentation === "workspace") {
                const leaves = await source.getClusterLeaves(id, Infinity, 0);
                if (!current()) return;
                const ids = leaves.flatMap((feature) =>
                    typeof feature.properties?.[previewId] === "string"
                        ? [feature.properties[previewId] as string]
                        : [],
                );
                if (ids.length) pickCluster([...new Set(ids)]);
                return;
            }
            const zoom = await source.getClusterExpansionZoom(id);
            if (!current()) return;
            map.easeTo({
                center: [...coordinates],
                zoom: Math.max(zoom, map.getZoom(), zoomTarget.current ?? minZoom),
                duration: 420,
            });
            if (document.activeElement === control) map.getCanvas().focus({ preventScroll: true });
        } catch {
            if (current()) setClusterError(true);
        }
    }

    useEffect(() => {
        if (awaitingInitialCenter) return;
        const element = container.current;
        const roleArtwork = artwork.current;
        if (!element || !roleArtwork) return;
        const split = element.closest<HTMLElement>(".map-workspace-split");
        let map: MapLibre;
        try {
            const view = startingView();
            map = new MapLibre({
                container: element,
                trackResize: !split,
                style: offlineStyle(),
                center: usesInitialCamera ? [...view.center] : [longitude, latitude],
                zoom: view.zoom,
                minZoom,
                maxZoom,
                scrollZoom: presentation === "workspace",
                dragRotate: false,
                touchPitch: false,
                cooperativeGestures: presentation !== "workspace",
                attributionControl: { compact: true },
                renderWorldCopies: false,
                fadeDuration: 0,
                transformRequest: restrictMapRequest,
            });
        } catch (error) {
            console.error("Map preview could not initialize.", error);
            setStatus("error");
            return;
        }

        const stopFollowingDock = split && followPacketDock(map, split);
        let disposed = false;
        let failed = false;
        const showMapError = () => {
            if (disposed || failed) return;
            failed = true;
            markerRevision.current += 1;
            setLoadedPreview(null);
            setStatus("error");
            finishFlow();
        };
        const fail = (error: unknown) => {
            if (disposed || failed) return;
            console.error("Map preview could not render.", error);
            showMapError();
        };
        map.keyboard.disableRotation();
        map.touchZoomRotate.disableRotation();
        map.on("error", (event) => {
            const activeBasemap = basemapErrors.current?.map === map ? basemapErrors.current : null;
            const sourceId =
                "sourceId" in event && typeof event.sourceId === "string"
                    ? event.sourceId
                    : undefined;
            // Synchronous style validation errors from installBasemap have no source ID or request URL.
            if (activeBasemap?.installing || isBasemapError({ sourceId, error: event.error })) {
                activeBasemap?.fail(event.error);
                return;
            }
            fail(event.error);
        });
        map.on("webglcontextlost", showMapError);
        map.on("load", () => {
            void loadPreviewImages(roleArtwork)
                .then(({ install, roleColors }) => {
                    if (disposed || failed) return;
                    install(map);
                    setLoadedPreview({ map, roleColors });
                })
                .catch(fail);
        });
        map.on("zoomend", () => {
            zoomTarget.current = null;
            setZoom(map.getZoom());
        });
        const pickLayers = [markerLayer, raisedLayer];
        for (const layer of [clusterLayer, ...pickLayers]) {
            map.on("mouseenter", layer, () => {
                map.getCanvas().classList.add("map-preview-pickable");
            });
            map.on("mouseleave", layer, () => {
                map.getCanvas().classList.remove("map-preview-pickable");
            });
        }
        function pickAt(x: number, y: number) {
            cancelPendingMapPick();
            if (failed || !map.getLayer(markerLayer)) return false;
            const box: [[number, number], [number, number]] = [
                [x - 9, y - 9],
                [x + 9, y + 9],
            ];
            const cluster = map.queryRenderedFeatures(box, { layers: [clusterLayer] })[0];
            if (cluster?.geometry.type === "Point") {
                const [longitude, latitude] = cluster.geometry.coordinates;
                void expandCluster(map, Number(cluster.properties.cluster_id), [
                    longitude,
                    latitude,
                ]);
                return true;
            }
            const ids = renderedIds(map.queryRenderedFeatures(box, { layers: pickLayers }));
            if (ids.length) pick(ids);
            return ids.length > 0;
        }
        map.on("click", ({ point: { x, y } }) => {
            setCenterPickMissed(false);
            if (!pickAt(x, y)) clearPick();
        });
        const canvas = map.getCanvas();
        const pickCenter = (event: KeyboardEvent) => {
            if (event.defaultPrevented || event.repeat || event.isComposing) return;
            if (event.key === "Escape") clusterRequest.current += 1;
            if (event.key !== "Enter") return;
            event.preventDefault();
            setCenterPickMissed(!pickAt(canvas.clientWidth / 2, canvas.clientHeight / 2));
        };
        const clearPickMiss = () => setCenterPickMissed(false);
        canvas.addEventListener("keydown", pickCenter);
        canvas.addEventListener("blur", clearPickMiss);
        map.on("boxzoomstart", () => {
            initialCameraDone.current = true;
            clusterRequest.current += 1;
        });
        map.on("movestart", ({ originalEvent }) => {
            if (originalEvent) {
                initialCameraDone.current = true;
                clusterRequest.current += 1;
            }
            clearPickMiss();
        });
        return () => {
            disposed = true;
            markerRevision.current += 1;
            if (usesInitialCamera)
                savedView.current = { center: map.getCenter().toArray(), zoom: map.getZoom() };
            zoomTarget.current = null;
            canvas.removeEventListener("keydown", pickCenter);
            canvas.removeEventListener("blur", clearPickMiss);
            stopFollowingDock?.();
            map.remove();
        };
    }, [attempt, longitude, latitude, presentation, usesInitialCamera, awaitingInitialCenter]);

    useEffect(() => {
        if (!loadedMap) return;
        const attribution = loadedMap
            .getContainer()
            .querySelector<HTMLDetailsElement>(".maplibregl-ctrl-attrib");
        const summary = attribution?.querySelector<HTMLElement>("summary");
        if (!attribution || !summary) return;
        let hovered = false;
        let hoverOpened = false;
        const setOpen = (open: boolean) => {
            attribution.classList.toggle("maplibregl-compact-show", open);
            attribution.open = open;
        };
        const synchronize = () => {
            // MapLibre collapses its compact class on drag; keep native disclosure semantics in sync.
            const open = attribution.classList.contains("maplibregl-compact-show");
            if (
                !open &&
                attribution.contains(document.activeElement) &&
                document.activeElement !== summary
            )
                summary.focus({ preventScroll: true });
            if (attribution.open !== open) attribution.open = open;
        };
        const enter = (event: PointerEvent) => {
            if (event.pointerType !== "mouse" || !matchMedia("(hover: hover)").matches) return;
            hovered = true;
            if (!attribution.open) {
                hoverOpened = true;
                setOpen(true);
            }
        };
        const closeHover = () => {
            if (
                !hoverOpened ||
                hovered ||
                (attribution.contains(document.activeElement) && document.activeElement !== summary)
            )
                return;
            hoverOpened = false;
            setOpen(false);
        };
        const leave = () => {
            hovered = false;
            closeHover();
        };
        const focusOut = () => {
            queueMicrotask(closeHover);
        };
        const toggle = () => {
            hoverOpened = false;
        };
        const escape = (event: KeyboardEvent) => {
            if (event.key !== "Escape" || event.defaultPrevented || !attribution.open) return;
            event.preventDefault();
            event.stopPropagation();
            hoverOpened = false;
            setOpen(false);
            summary.focus({ preventScroll: true });
        };
        const observer = new MutationObserver(synchronize);
        observer.observe(attribution, { attributes: true, attributeFilter: ["class", "open"] });
        synchronize();
        attribution.addEventListener("pointerenter", enter);
        attribution.addEventListener("pointerleave", leave);
        attribution.addEventListener("focusout", focusOut);
        attribution.addEventListener("keydown", escape);
        summary.addEventListener("click", toggle);
        return () => {
            observer.disconnect();
            attribution.removeEventListener("pointerenter", enter);
            attribution.removeEventListener("pointerleave", leave);
            attribution.removeEventListener("focusout", focusOut);
            attribution.removeEventListener("keydown", escape);
            summary.removeEventListener("click", toggle);
        };
    }, [loadedMap]);

    useEffect(() => {
        if (loadedMap) applyMapPreviewTheme(loadedMap, theme);
    }, [loadedMap, theme]);

    useEffect(() => {
        if (!loadedMap) return;

        const controller = new AbortController();
        const cancel = () => controller.abort();
        let failed = false;
        let sources: string[] | undefined;
        const reportReady = () => {
            if (
                controller.signal.aborted ||
                failed ||
                !sources?.every((id) => loadedMap.isSourceLoaded(id))
            )
                return;
            loadedMap.off("render", reportReady);
            setBasemap({ map: loadedMap, theme, attempt: basemapAttempt, status: "ready" });
        };
        const fail = (error: unknown) => {
            if (controller.signal.aborted || failed) return;
            failed = true;
            console.error("The OpenFreeMap basemap could not load.", error);
            // Source events can fire while MapLibre is updating its style or tiles.
            queueMicrotask(() => {
                if (controller.signal.aborted) return;
                clearBasemap(loadedMap);
                loadedMap.off("render", reportReady);
                setBasemap({ map: loadedMap, theme, attempt: basemapAttempt, status: "error" });
            });
        };
        const errors = { map: loadedMap, installing: false, fail };
        basemapErrors.current = errors;
        loadedMap.on("webglcontextlost", cancel);
        loadedMap.on("remove", cancel);
        loadedMap.on("render", reportReady);
        void loadBasemap(theme, controller.signal)
            .then((style) => {
                if (controller.signal.aborted || failed) return;
                errors.installing = true;
                try {
                    installBasemap(loadedMap, style);
                    sources = Object.keys(style.sources);
                } finally {
                    errors.installing = false;
                }
                loadedMap.triggerRepaint();
            })
            .catch(fail);
        return () => {
            cancel();
            if (basemapErrors.current === errors) basemapErrors.current = null;
            loadedMap.off("webglcontextlost", cancel);
            loadedMap.off("remove", cancel);
            loadedMap.off("render", reportReady);
        };
    }, [loadedMap, theme, basemapAttempt]);

    useEffect(() => {
        if (!loadedMap) return;
        const canvas = loadedMap.getCanvas();
        canvas.setAttribute("aria-label", label);
        canvas.setAttribute("aria-describedby", descriptionId);
    }, [loadedMap, label, descriptionId]);

    useEffect(() => {
        if (!loadedMap || expandedOverlap) return;
        const canvas = loadedMap.getCanvas();
        const popup = new Popup({
            closeButton: false,
            closeOnClick: true,
            closeOnMove: true,
            focusAfterOpen: false,
            offset: 18,
            maxWidth: `${Math.max(100, Math.min(260, canvas.clientWidth - 24))}px`,
            className: "map-preview-node-hint",
        });
        let previous = "";
        const hide = () => {
            previous = "";
            popup.remove();
        };
        const show = (x: number, y: number) => {
            if (loadedMap.isMoving()) {
                hide();
                return;
            }
            const features = loadedMap.queryRenderedFeatures(
                [
                    [x - 2, y - 2],
                    [x + 2, y + 2],
                ],
                { layers: [markerLayer, raisedLayer] },
            );
            const ids = renderedIds(features);
            const group =
                spiderfyEnabled &&
                overlapGroups.current.find((group) =>
                    group.nodes.some((node) => ids.includes(node.id)),
                );
            if (group) {
                hide();
                return;
            }
            const feature = features[0];
            if (!ids.length || feature?.geometry.type !== "Point") {
                hide();
                return;
            }
            const text =
                ids.length > 1
                    ? "Multiple nodes here · Select to choose a name"
                    : String(feature.properties.name);
            const key = ids.join(":");
            if (key === previous && popup.isOpen()) return;
            previous = key;
            const [longitude, latitude] = feature.geometry.coordinates;
            popup.setText(text).setLngLat([longitude, latitude]).addTo(loadedMap);
        };
        const hover = (event: { point: { x: number; y: number }; originalEvent: MouseEvent }) => {
            if (!matchMedia("(any-hover: hover)").matches) return;
            show(event.point.x, event.point.y);
        };
        const focus = () => show(canvas.clientWidth / 2, canvas.clientHeight / 2);
        const escape = (event: KeyboardEvent) => {
            if (event.key === "Escape") hide();
        };
        loadedMap.on("mousemove", hover);
        loadedMap.on("mouseout", hide);
        loadedMap.on("movestart", hide);
        loadedMap.on("click", hide);
        canvas.addEventListener("focus", focus);
        canvas.addEventListener("blur", hide);
        canvas.addEventListener("keydown", escape);
        return () => {
            hide();
            loadedMap.off("mousemove", hover);
            loadedMap.off("mouseout", hide);
            loadedMap.off("movestart", hide);
            loadedMap.off("click", hide);
            canvas.removeEventListener("focus", focus);
            canvas.removeEventListener("blur", hide);
            canvas.removeEventListener("keydown", escape);
        };
    }, [loadedMap, specimenScene, scene.paths, clustered, expandedOverlap, spiderfyEnabled]);

    useEffect(() => {
        setExpandedOverlap(null);
        setOverlaps([]);
        overlapGroups.current = [];
        overlapFallbacks.current = [];
        if (!loadedMap) return;
        excludeRaisedLabels(loadedMap, selectedId);
        if (!spiderfyEnabled) return;
        let dirty = true;
        let signature = "";
        const invalidate = () => {
            dirty = true;
        };
        const sourceChanged = ({ sourceId }: { sourceId: string }) => {
            if (sourceId === "markers") invalidate();
        };
        const collapse = () => {
            setExpandedOverlap(null);
            invalidate();
        };
        const update = () => {
            if (!dirty || !loadedMap.isSourceLoaded("markers")) return;
            dirty = false;
            const { clientWidth: width, clientHeight: height } = loadedMap.getCanvas();
            const zoom = loadedMap.getZoom();
            const points = loadedMap
                .queryRenderedFeatures({ layers: [markerLayer] })
                .flatMap((feature) => {
                    if (feature.geometry.type !== "Point") return [];
                    const point = loadedMap.project(
                        feature.geometry.coordinates as [number, number],
                    );
                    if (point.x < 0 || point.y < 0 || point.x > width || point.y > height)
                        return [];
                    return [
                        {
                            id: String(feature.properties[previewId]),
                            x: point.x,
                            y: point.y,
                            radius: zoom < roleZoom ? 6 : feature.properties.confidence ? 15 : 10,
                        },
                    ];
                });
            let groups = screenOverlaps(points);
            if (regional) {
                overlapFallbacks.current = [];
                groups = groups.filter((group) => {
                    if (overlapFan(group, width, height)) return true;
                    overlapFallbacks.current.push(group);
                    return false;
                });
            }
            const next = JSON.stringify(groups);
            if (signature === next) return;
            signature = next;
            overlapGroups.current = groups;
            setOverlaps(groups);
        };
        loadedMap.on("render", update);
        loadedMap.on("sourcedata", sourceChanged);
        loadedMap.on("move", invalidate);
        loadedMap.on("movestart", collapse);
        loadedMap.on("resize", collapse);
        return () => {
            loadedMap.off("render", update);
            loadedMap.off("sourcedata", sourceChanged);
            loadedMap.off("move", invalidate);
            loadedMap.off("movestart", collapse);
            loadedMap.off("resize", collapse);
            overlapGroups.current = [];
            overlapFallbacks.current = [];
        };
    }, [loadedMap, specimenScene, clustered, spiderfyEnabled, regional]);

    const overlapMembership = JSON.stringify(
        spiderfyEnabled
            ? overlaps.map((group) => ({ id: group.id, ids: group.nodes.map((node) => node.id) }))
            : [],
    );
    useEffect(() => {
        if (!loadedMap) return;
        const groups = JSON.parse(overlapMembership) as { id: string; ids: string[] }[];
        excludeRaisedLabels(
            loadedMap,
            selectedId,
            groups.flatMap((group) => group.ids),
            groups.find((group) => group.id === expandedOverlap)?.ids ?? [],
        );
    }, [loadedMap, selectedId, overlapMembership, expandedOverlap]);

    useEffect(() => {
        if (
            !loadedMap ||
            (!selectedId && presentation !== "workspace") ||
            !onClearSelection ||
            expandedOverlap
        )
            return;
        const canvas = loadedMap.getCanvas();
        const clearSelection = (event: KeyboardEvent) => {
            if (
                event.key !== "Escape" ||
                event.defaultPrevented ||
                event.repeat ||
                event.target !== canvas
            )
                return;
            event.preventDefault();
            event.stopPropagation();
            setCenterPickMissed(false);
            onClearSelection();
        };
        canvas.addEventListener("keydown", clearSelection);
        return () => canvas.removeEventListener("keydown", clearSelection);
    }, [loadedMap, selectedId, onClearSelection, expandedOverlap, presentation]);

    useEffect(() => {
        if (!loadedMap || regional) return;
        const layers = [labelLayer, evidenceLabelLayer, raisedLabelLayer];
        let hidden = new Map<string, { source: string; id: string }>();
        const fitNames = () => {
            const { clientWidth: width, clientHeight: height } = loadedMap.getCanvas();
            const edges: [[number, number], [number, number]][] = [
                [
                    [0, 0],
                    [1, height],
                ],
                [
                    [width - 1, 0],
                    [width, height],
                ],
                [
                    [0, 0],
                    [width, 1],
                ],
                [
                    [0, height - 1],
                    [width, height],
                ],
            ];
            const next = new Map<string, { source: string; id: string }>();
            for (const edge of edges) {
                for (const feature of loadedMap.queryRenderedFeatures(edge, { layers })) {
                    const id = String(feature.properties[previewId]);
                    const source = feature.source;
                    next.set(`${source}:${id}`, { source, id });
                }
            }
            // Opacity does not remove symbols from hit queries, so a clipped name can be restored without relayout or source rewrites.
            for (const [key, feature] of hidden)
                if (!next.has(key))
                    loadedMap.setFeatureState(feature, { nameOutsideViewport: false });
            for (const [key, feature] of next)
                if (!hidden.has(key))
                    loadedMap.setFeatureState(feature, { nameOutsideViewport: true });
            hidden = next;
        };
        loadedMap.on("render", fitNames);
        return () => {
            loadedMap.off("render", fitNames);
            for (const feature of hidden.values()) {
                if (loadedMap.getSource(feature.source))
                    loadedMap.removeFeatureState(feature, "nameOutsideViewport");
            }
        };
    }, [loadedMap, regional]);

    useLayoutEffect(() => {
        if (!initialCamera) return;
        if (focusRequest !== 0 || initialCamera.registryInterrupted || initialCamera.center)
            initialCameraDone.current = true;
        if (initialCameraDone.current) return;
        if (initialCamera.registryComplete && initialBounds.current === undefined) {
            const bounds = new LngLatBounds();
            for (const { coordinates } of scene.markers) bounds.extend([...coordinates]);
            initialBounds.current = bounds.isEmpty() ? null : bounds;
        }
        if (!loadedMap || initialBounds.current === undefined) return;
        initialCameraDone.current = true;
        if (initialBounds.current) fitBounds(loadedMap, initialBounds.current);
    }, [loadedMap, initialCamera, scene.markers, focusRequest]);

    useEffect(() => {
        if (!loadedMap || usesInitialCamera) return;
        if (framing.current?.map === loadedMap && framing.current.sceneId === sceneId) return;
        framing.current = { map: loadedMap, sceneId };
        frameSpecimen(loadedMap);
    }, [loadedMap, sceneId, usesInitialCamera]);

    useLayoutEffect(() => {
        if (!loadedMap || !roleColors) return;
        const source = loadedMap.getSource<GeoJSONSource>("markers");
        if (!source) return;
        const previous = markerSnapshot.current;
        const update = updateMarkers(
            source,
            previous?.source === source ? previous.byId : undefined,
            markerIndex,
            roleColors,
        );
        markerSnapshot.current = { source, byId: markerIndex };
        const clusterUpdate =
            source.getClusterOptions().cluster !== clustered
                ? source.setClusterOptions({ cluster: clustered })
                : undefined;
        if (!update && !clusterUpdate) return;
        markerRevision.current += 1;
        setClusterError(false);
        void Promise.all([update, clusterUpdate]).catch((error: Error) => {
            if (loadedMap.getSource("markers") === source)
                loadedMap.fire(new MapLibreErrorEvent(error));
        });
    }, [loadedMap, roleColors, markerIndex, clustered]);

    const registrySettled = initialCamera?.registryComplete || initialCamera?.registryInterrupted;
    useLayoutEffect(() => {
        if (loadedMap && presentation === "workspace" && registrySettled)
            return prepareRoleIcons(loadedMap);
    }, [loadedMap, presentation, registrySettled]);

    useEffect(() => {
        const paths = loadedMap?.getSource<GeoJSONSource>("paths");
        if (!loadedMap || !paths) return;
        void paths
            .setData({
                type: "FeatureCollection",
                features: scene.paths.map(({ id, coordinates, confidence, branch }) => ({
                    type: "Feature",
                    properties: {
                        [previewId]: id,
                        confidence: confidence ?? "strong",
                        ...(branch !== undefined && branchProperties(branch)),
                    },
                    geometry: {
                        type: "LineString",
                        coordinates: coordinates.map((point) => [...point]),
                    },
                })),
            })
            .catch((error: Error) => {
                if (loadedMap.getSource("paths") === paths)
                    loadedMap.fire(new MapLibreErrorEvent(error));
            });
    }, [loadedMap, scene.paths]);

    useLayoutEffect(() => {
        const source = loadedMap?.getSource<GeoJSONSource>(intendedAreaSource);
        if (!loadedMap || !source) return;
        void source.setData(intendedArea ?? empty).catch((error: Error) => {
            if (loadedMap.getSource(intendedAreaSource) === source)
                loadedMap.fire(new MapLibreErrorEvent(error));
        });
    }, [loadedMap, intendedArea]);

    useEffect(() => {
        const neighbors = loadedMap?.getSource<GeoJSONSource>(neighborSource);
        if (!loadedMap || !neighbors) return;
        void neighbors
            .setData({
                type: "FeatureCollection",
                features: (scene.neighbors ?? []).map(({ id, coordinates, bidirectional }) => ({
                    type: "Feature",
                    properties: { [previewId]: id, bidirectional },
                    geometry: {
                        type: "LineString",
                        coordinates: coordinates.map((point) => [...point]),
                    },
                })),
            })
            .catch((error: Error) => {
                if (loadedMap.getSource(neighborSource) === neighbors)
                    loadedMap.fire(new MapLibreErrorEvent(error));
            });
    }, [loadedMap, scene.neighbors]);

    useEffect(() => {
        if (!loadedMap || !roleColors) return;
        const chosen = loadedMap.getSource<GeoJSONSource>(chosenSource);
        if (!chosen) return;
        void chosen
            .setData(
                selected
                    ? { type: "FeatureCollection", features: [markerFeature(selected, roleColors)] }
                    : empty,
            )
            .catch(() => {
                // MapLibre reports source errors through the map's error handler.
            });
    }, [loadedMap, roleColors, selected]);

    useEffect(() => {
        if (!loadedMap) return;
        if (selected && focusRequest !== lastFocus.current) {
            const zoom = Math.max(
                labelZoom + (regional ? 1 : 0.5),
                loadedMap.getZoom(),
                zoomTarget.current ?? minZoom,
            );
            loadedMap.easeTo({
                center: [...selected.coordinates],
                zoom,
                duration: selectionFocusDuration,
            });
        }
        lastFocus.current = focusRequest;
    }, [loadedMap, selected, focusRequest, regional]);

    useEffect(() => {
        if (!loadedMap || !routeFitRequest || lastRouteFit.current === routeFitRequest) return;
        const bounds = new LngLatBounds();
        if (routeFitRequest.points) {
            for (const point of routeFitRequest.points) bounds.extend([...point]);
        } else {
            if (!scene.paths.length && !routeFitRequest.includeMarkers) return;
            for (const { coordinates } of scene.paths)
                for (const point of coordinates) bounds.extend([...point]);
            for (const { coordinates, confidence, presentation } of scene.markers)
                if (confidence && presentation !== "gap") bounds.extend([...coordinates]);
        }
        lastRouteFit.current = routeFitRequest;
        if (bounds.isEmpty()) return;
        initialCameraDone.current = true;
        fitBounds(loadedMap, bounds, routeFitRequest.getLeftInset(), selectionFocusDuration);
    }, [loadedMap, routeFitRequest, scene.paths, scene.markers]);

    useEffect(() => {
        if (!loadedMap) return;
        let reportedReady = false;
        let previousReport: string | undefined;
        const diagnostics = frameDiagnosticsEnabled();
        const listClusters = clustered && !regional;
        const reportRenderedScene = () => {
            // Neither playback nor the basemap gates preview readiness.
            if (!["markers", "paths", chosenSource].every((id) => loadedMap.isSourceLoaded(id)))
                return;
            if (!reportedReady) {
                reportedReady = true;
                setStatus((current) => (current === "loading" ? "ready" : current));
            }
            const visible =
                clustered && (listClusters || diagnostics) ? visibleClusters(loadedMap) : [];
            if (!regional) {
                const nextClusters = JSON.stringify(visible);
                if (nextClusters !== clusterSignature.current) {
                    clusterSignature.current = nextClusters;
                    setClusters(visible);
                }
            }
            if (!diagnostics) {
                if (!listClusters) loadedMap.off("render", reportRenderedScene);
                return;
            }
            const features = new Map<string, MapGeoJSONFeature[]>();
            for (const feature of loadedMap.queryRenderedFeatures({
                layers: fixtureReportLayers,
            })) {
                if (
                    [labelLayer, evidenceLabelLayer, raisedLabelLayer].includes(feature.layer.id) &&
                    loadedMap.getFeatureState({
                        source: feature.source,
                        id: String(feature.properties[previewId]),
                    }).nameOutsideViewport
                )
                    continue;
                const layer = features.get(feature.layer.id);
                if (layer) layer.push(feature);
                else features.set(feature.layer.id, [feature]);
            }
            const query = (...layers: string[]) =>
                renderedIds(layers.flatMap((layer) => features.get(layer) ?? [])).sort();
            const weakPathIds = query(weakPathLayer),
                strongPathIds = query(pathLayer);
            const renderedLabels = (field: string, ...layers: string[]) =>
                Object.fromEntries(
                    layers
                        .flatMap((layer) => features.get(layer) ?? [])
                        .map(
                            ({ properties }) =>
                                [String(properties[previewId]), properties[field]] as const,
                        )
                        .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)),
                );
            const hopLabels = renderedLabels("hopLabel", hopLayer, raisedHopLayer);
            const evidenceLabelIds = query(evidenceLabelLayer);
            const detail = {
                sceneId,
                zoom: Math.round(loadedMap.getZoom() * 100) / 100,
                markerIds: query(markerLayer, raisedLayer),
                pathIds: [...new Set([...strongPathIds, ...weakPathIds])],
                gapIds: query(gapLayer),
                gapPrefixes: renderedLabels("prefix", gapLayer),
                gapHopLabels: renderedLabels("hopLabel", gapHopLayer),
                strongPathIds,
                weakPathIds,
                weakPathHaloIds: query(weakPathHaloLayer),
                roleIds: query(roleLayer),
                labelIds: query(labelLayer, evidenceLabelLayer),
                evidenceLabelIds,
                raisedIds: query(raisedLayer),
                selectedNameplateIds: query(raisedLabelLayer),
                ambiguousIds: query(ambiguousLayer, raisedAmbiguousLayer),
                clusterCounts: visible.map(({ count }) => count),
                hopLabels,
            };
            const signature = JSON.stringify(detail);
            if (signature === previousReport) return;
            previousReport = signature;
            loadedMap.getContainer().dispatchEvent(
                new CustomEvent("map-preview-rendered", {
                    bubbles: true,
                    detail,
                }),
            );
        };

        loadedMap.on("render", reportRenderedScene);
        loadedMap.triggerRepaint();
        return () => {
            loadedMap.off("render", reportRenderedScene);
        };
    }, [loadedMap, sceneId, clustered, regional]);

    useEffect(() => {
        if (!trackViewportNodes) return;
        if (!loadedMap || status !== "ready") {
            reportViewportNodes(null);
            return;
        }

        const stage = loadedMap.getContainer().parentElement!;
        let previous: readonly string[] | undefined;
        let offsets: ReadonlyMap<string, number> | undefined;
        const report = () => {
            if (loadedMap.isMoving()) return;
            offsets ??= projectViewportNodes(loadedMap, scene.markers);
            const halfHeight = stage.clientHeight / 2;
            const ids: string[] = [];
            for (const [id, offset] of offsets) if (offset <= halfHeight) ids.push(id);
            const last = previous;
            if (last?.length === ids.length && ids.every((id, index) => id === last[index])) return;
            previous = ids;
            reportViewportNodes(ids);
        };
        const update = () => {
            offsets = undefined;
            report();
        };
        // A dock drag changes the crop without changing projected positions.
        const observer = new ResizeObserver(report);
        observer.observe(stage);
        loadedMap.on("moveend", update);
        update();
        return () => {
            observer.disconnect();
            loadedMap.off("moveend", update);
        };
    }, [loadedMap, status, scene.markers, trackViewportNodes]);

    useEffect(() => {
        if (!loadedMap || status !== "ready") return;
        if (liveFlow) return mountLiveFlow(loadedMap, liveFlow, frameDiagnosticsEnabled());
        if (!flow || !playback || document.hidden) return;
        const source = loadedMap.getSource<GeoJSONSource>(flowSource);
        if (!source) return;
        return playPreviewFlow(source, flow, playback, finishFlow, (error) => {
            console.error("The packet flow could not play.", error);
            finishFlow();
        });
    }, [loadedMap, status, flow, playback, liveFlow]);

    useEffect(() => {
        if (!loadedMap || !flow || !frameDiagnosticsEnabled()) return;
        const flowIds = typeof flow === "function" ? null : new Set(flow.map(({ id }) => id));
        let previous: string | undefined;
        const reportFlow = () => {
            const routes = new globalThis.Map<string, Set<string>>();
            for (const { properties } of loadedMap.queryRenderedFeatures({ layers: flowLayers })) {
                const { route, kind } = properties;
                if (typeof route !== "string" || typeof kind !== "string") continue;
                if (flowIds && !flowIds.has(route)) return;
                const kinds = routes.get(route) ?? new Set<string>();
                kinds.add(kind);
                routes.set(route, kinds);
            }
            const activity = [...routes.keys()]
                .sort()
                .map((routeId) => ({ routeId, kinds: [...routes.get(routeId)!].sort() }));
            const signature = JSON.stringify(activity);
            if (signature === previous) return;
            previous = signature;
            loadedMap.getContainer().dispatchEvent(
                new CustomEvent("map-preview-flow-rendered", {
                    bubbles: true,
                    detail: { sceneId, routes: activity },
                }),
            );
        };
        loadedMap.on("render", reportFlow);
        return () => {
            loadedMap.off("render", reportFlow);
        };
    }, [loadedMap, flow, sceneId]);

    const ready = status === "ready";
    const basemapStatus =
        status === "error"
            ? "unavailable"
            : basemap &&
                basemap.map === loadedMap &&
                basemap.theme === theme &&
                basemap.attempt === basemapAttempt
              ? basemap.status
              : "loading";
    function retry() {
        setLoadedPreview(null);
        setStatus("loading");
        setAttempt((value) => value + 1);
    }

    function changeZoom(direction: -1 | 1) {
        if (!loadedMap) return;
        const previous = zoomTarget.current ?? loadedMap.getZoom();
        const next = Math.max(minZoom, Math.min(maxZoom, previous + direction));
        if (next === previous) return;
        initialCameraDone.current = true;
        clusterRequest.current += 1;
        zoomTarget.current = next;
        loadedMap.zoomTo(next, { duration: 320, easeId: "preview-zoom" });
    }

    function fitAll() {
        if (!loadedMap) return;
        initialCameraDone.current = true;
        clusterRequest.current += 1;
        fitScene(loadedMap, scene, mapCenter, selectedId);
    }

    function fitArea() {
        if (!loadedMap || !intendedArea) return;
        const { geometry } = intendedArea;
        const polygons =
            geometry.type === "Polygon" ? [geometry.coordinates] : geometry.coordinates;
        const bounds = new LngLatBounds();
        for (const [outer] of polygons) {
            for (const [lng, lat] of outer) bounds.extend([lng, lat]);
        }
        cancelPendingMapPick();
        fitBounds(loadedMap, bounds, prepareAreaFit?.(), selectionFocusDuration);
    }

    const zoomLevel =
        zoom < roleZoom
            ? `Dots · below ${roleZoom}`
            : zoom < labelZoom
              ? `Role glyphs · ${roleZoom}–${labelZoom}`
              : `Names · ${labelZoom}+`;

    const controls = (
        <>
            <span className="map-preview-zoom">
                {ready ? `Zoom ${zoom.toFixed(1)} · ${zoomLevel}` : "Map controls"}
            </span>
            <RadioGroup
                className="map-preview-theme"
                aria-label="Map theme"
                value={theme}
                onValueChange={(value) => {
                    if (value === "light" || value === "dark") setTheme(value);
                }}
            >
                <Radio className="map-preview-button" value="light">
                    Light
                </Radio>
                <Radio className="map-preview-button" value="dark">
                    Dark
                </Radio>
            </RadioGroup>
            {(!regional || onClusterToggle) && (
                <div className="map-preview-control-pair">
                    {onClusterToggle && (
                        <Button
                            className="map-preview-button"
                            aria-pressed={scene.clustered ?? false}
                            disabled={!ready}
                            onClick={() => onClusterToggle(!scene.clustered)}
                        >
                            Clustering
                        </Button>
                    )}
                    {!regional && (
                        <Button
                            className="map-preview-button"
                            aria-pressed={spiderfy}
                            disabled={!ready}
                            onClick={() => setSpiderfy((value) => !value)}
                        >
                            Spiderfy
                        </Button>
                    )}
                </div>
            )}
            <Button className="map-preview-button" disabled={!ready} onClick={fitAll}>
                {regional ? "Fit all nodes" : "Fit example"}
            </Button>
            {presentation === "specimen" && (
                <div className="map-preview-control-pair">
                    <Button
                        className="map-preview-button map-preview-zoom-button"
                        aria-label="Zoom out"
                        disabled={!ready || zoom <= minZoom}
                        onClick={() => changeZoom(-1)}
                    >
                        −
                    </Button>
                    <Button
                        className="map-preview-button map-preview-zoom-button"
                        aria-label="Zoom in"
                        disabled={!ready || zoom >= maxZoom}
                        onClick={() => changeZoom(1)}
                    >
                        +
                    </Button>
                </div>
            )}
        </>
    );
    const instructions = `Drag or use arrow keys to pan. On touch, use two fingers. Use the map controls or + / − to zoom. Press Enter on the map to pick at the crosshair. Selecting a node zooms in. ${presentation === "workspace" ? "Pick a cluster or overlapping nodes to list its nodes." : `Pick a cluster to expand it.${spiderfyEnabled ? " Pick overlapping nodes to open a chooser." : ""}`}${onClearSelection ? " Press Escape on the map to clear selection." : ""}`;

    return (
        <div
            className="map-preview"
            data-presentation={presentation}
            data-map-state={status}
            data-map-theme={theme}
            data-basemap-state={basemapStatus}
        >
            <div hidden ref={artwork}>
                {previewRoles.map((role) => (
                    <span key={role} data-tone={nodeRoles[role].tone}>
                        <NodeRoleIcon role={role} />
                    </span>
                ))}
            </div>
            {presentation === "specimen" ? (
                <div className="map-preview-toolbar">{controls}</div>
            ) : (
                <MapWorkspaceControls
                    geographyControls={geographyControls}
                    open={settingsOpen ?? localSettingsOpen}
                    onOpenChange={(open) => {
                        if (open) (onLayersOpenChange ?? setLocalLayersOpen)(false);
                        const change = onSettingsOpenChange ?? setLocalSettingsOpen;
                        change(open);
                    }}
                    layersOpen={layersOpen ?? localLayersOpen}
                    onLayersOpenChange={(open) => {
                        if (open) (onSettingsOpenChange ?? setLocalSettingsOpen)(false);
                        const change = onLayersOpenChange ?? setLocalLayersOpen;
                        change(open);
                    }}
                    theme={theme}
                    onThemeChange={setTheme}
                    clustered={scene.clustered ?? false}
                    onClusterChange={onClusterToggle}
                    showScopeAreas={showScopeAreas}
                    onShowScopeAreasChange={setShowScopeAreas}
                    neighborControl={neighborControl}
                    ready={ready}
                    canZoomIn={zoom < maxZoom}
                    canZoomOut={zoom > minZoom}
                    onZoom={changeZoom}
                    onFit={fitAll}
                />
            )}
            {renderControls?.(ready)}
            <div className="map-preview-stage">
                <div className="map-preview-canvas" ref={container} hidden={status === "error"} />
                {ready && spiderfyEnabled && loadedMap && (
                    <MapOverlap
                        map={loadedMap}
                        groups={overlaps}
                        markers={scene.markers}
                        selectedId={selectedId}
                        expanded={expandedOverlap}
                        onExpandedChange={setExpandedOverlap}
                        onStackActivate={cancelPendingMapPick}
                        openRef={openOverlap}
                        theme={theme}
                        onPick={(id) => {
                            setExpandedOverlap(null);
                            onPick([id]);
                        }}
                    />
                )}
                {ready && (
                    <span className="map-preview-crosshair" aria-hidden="true">
                        +
                    </span>
                )}
                {ready && selectedArea && (
                    <div className="map-intended-area" ref={measureAreaInsets} data-tone="violet">
                        <output id={areaLabelId}>
                            <strong title={selectedArea.properties.name}>
                                {selectedArea.properties.name}
                            </strong>{" "}
                            {intendedScope && <code title={intendedScope}>{intendedScope}</code>}
                        </output>
                        <Switch
                            aria-label="Scope areas"
                            aria-describedby={areaLabelId}
                            checked={showScopeAreas}
                            onCheckedChange={setShowScopeAreas}
                        >
                            <SwitchThumb />
                        </Switch>
                        <PanelIconButton
                            label="Fit area"
                            onClick={fitArea}
                            disabled={!showScopeAreas}
                        >
                            <svg
                                className="ks-glyph"
                                viewBox="0 0 24 24"
                                fill="none"
                                stroke="currentColor"
                                strokeWidth="2"
                                strokeLinecap="round"
                                strokeLinejoin="round"
                            >
                                <path d="M8 4H4v4m12-4h4v4M4 16v4h4m12-4v4h-4" />
                                <rect x="8" y="8" width="8" height="8" rx="1" />
                            </svg>
                        </PanelIconButton>
                    </div>
                )}
                <div className="map-preview-status" role="status">
                    {status === "loading" && (
                        <p>{usesInitialCamera ? "Loading map…" : "Loading map example…"}</p>
                    )}
                    {status === "error" && (
                        <p>
                            {usesInitialCamera
                                ? "The map couldn’t load. You can still use Find node."
                                : "The map couldn’t load. The example details are still available."}
                        </p>
                    )}
                    {ready && centerPickMissed && (
                        <p>
                            No node or cluster at the crosshair. Pan the map or use the lists below.
                        </p>
                    )}
                </div>
                {status === "error" && (
                    <Button className="map-preview-button map-preview-retry" onClick={retry}>
                        Retry map
                    </Button>
                )}
            </div>
            {(presentation === "specimen" ||
                basemapStatus === "error" ||
                (ready && cameraDebug)) && (
                <div className="map-preview-map-meta">
                    {ready && cameraDebug && <code>{cameraDebug}</code>}
                    {(presentation === "specimen" || basemapStatus === "error") && (
                        <p role="status">
                            {basemapStatus === "ready"
                                ? "Live basemap · OpenFreeMap"
                                : basemapStatus === "loading"
                                  ? "Loading OpenFreeMap basemap…"
                                  : basemapStatus === "error"
                                    ? "Basemap unavailable · Showing map overlays only"
                                    : null}
                        </p>
                    )}
                    {basemapStatus === "error" && (
                        <Button
                            className="map-preview-button"
                            onClick={() => setBasemapAttempt((value) => value + 1)}
                        >
                            Retry basemap
                        </Button>
                    )}
                </div>
            )}
            <p
                className={presentation === "specimen" ? "map-preview-help" : "ks-visually-hidden"}
                id={descriptionId}
            >
                {instructions}
            </p>
            {ready && scene.clustered && !regional && (clusters.length > 0 || clusterError) && (
                <div className="map-preview-clusters">
                    {clusters.map(({ id, count, coordinates }, index) => (
                        <Button
                            key={id}
                            className="map-preview-button"
                            onClick={(event) => {
                                if (loadedMap)
                                    void expandCluster(
                                        loadedMap,
                                        id,
                                        coordinates,
                                        event.currentTarget,
                                    );
                            }}
                        >
                            Expand {clusters.length > 1 ? `cluster ${index + 1}` : "cluster"} ·{" "}
                            {count} nodes
                        </Button>
                    ))}
                    {clusterError && (
                        <p role="status">
                            This cluster couldn’t expand. Turn off clustering to see individual
                            nodes.
                        </p>
                    )}
                </div>
            )}
            {ready && regional && clusterError && (
                <p className="map-preview-help" role="status">
                    This cluster couldn’t expand. Turn off clustering or use Find node.
                </p>
            )}
        </div>
    );
}
