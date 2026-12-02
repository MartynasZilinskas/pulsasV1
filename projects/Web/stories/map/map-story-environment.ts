import { Map as MapLibre } from "maplibre-gl";
import fixtureTile from "./water-fixture.pbf?url&no-inline";
import { createAgent } from "@ui-sdk/react/agent";

const provider = "https://tiles.openfreemap.org";
const fixedTime = new Date("2026-11-30T12:00:00Z");

declare global {
    interface Window {
        mapStoryBrowserTest?: boolean;
        overlapMap?: MapLibre;
        placementMap?: MapLibre;
        overlapComputations?: number;
        overlapComputationsWhileMoving?: number;
        mapStoryAgent?: ReturnType<typeof createAgent>;
    }
}

export function installMapStoryEnvironment(basemap: "ready" | "unavailable") {
    if (window.mapStoryBrowserTest) {
        window.mapStoryAgent ??= createAgent();
        return captureMap();
    }

    const fetchOriginal = window.fetch;
    const now = Date.now;
    Date.now = () => fixedTime.getTime();
    window.fetch = (input, options) => {
        const url = new URL(input instanceof Request ? input.url : input, window.location.href);
        if (url.origin !== provider) return fetchOriginal(input, options);
        const signal = options?.signal ?? (input instanceof Request ? input.signal : undefined);
        if (signal?.aborted) return Promise.reject(signal.reason);
        if (url.pathname === "/styles/positron" || url.pathname === "/styles/dark") {
            if (basemap === "unavailable")
                return Promise.resolve(new Response(null, { status: 503 }));
            const dark = url.pathname.endsWith("/dark");
            return Promise.resolve(
                Response.json({
                    version: 8,
                    sources: {},
                    layers: [
                        {
                            id: "background",
                            type: "background",
                            paint: { "background-color": dark ? "#172028" : "#faf4e8" },
                        },
                        {
                            id: "water",
                            type: "fill",
                            source: "openmaptiles",
                            "source-layer": "water",
                            paint: { "fill-color": dark ? "#234754" : "#a6d5e1" },
                        },
                    ],
                }),
            );
        }
        if (url.pathname === "/planet") {
            return Promise.resolve(
                Response.json({
                    tilejson: "3.0.0",
                    tiles: [new URL(fixtureTile, location.href).href],
                    minzoom: 0,
                    maxzoom: 14,
                    attribution: "OpenFreeMap · © OpenStreetMap",
                }),
            );
        }
        return Promise.reject(new Error(`Unexpected fixture basemap request: ${url.pathname}`));
    };
    return () => {
        window.fetch = fetchOriginal;
        Date.now = now;
    };
}

function captureMap() {
    const addControl = MapLibre.prototype.addControl;
    MapLibre.prototype.addControl = function (...args) {
        if (
            this.getContainer().classList.contains("map-preview-canvas") &&
            window.overlapMap !== this
        ) {
            window.overlapMap = window.placementMap = this;
            const query = this.queryRenderedFeatures;
            this.queryRenderedFeatures = (...args) => {
                const [queryOptions] = args;
                // Only Spiderfy queries the marker layer alone across the full canvas.
                if (
                    queryOptions &&
                    "layers" in queryOptions &&
                    Array.isArray(queryOptions.layers) &&
                    queryOptions.layers.length === 1 &&
                    queryOptions.layers[0] === "preview-marker"
                ) {
                    window.overlapComputations = (window.overlapComputations ?? 0) + 1;
                    if (this.isMoving())
                        window.overlapComputationsWhileMoving =
                            (window.overlapComputationsWhileMoving ?? 0) + 1;
                }
                return query.apply(this, args);
            };
        }
        return addControl.apply(this, args);
    };
    return () => {
        MapLibre.prototype.addControl = addControl;
    };
}
