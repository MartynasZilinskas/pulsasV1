import type { Map as MapLibre, Point } from "maplibre-gl";
import { playLiveFlows, type FlowFrame, type LiveFlowSource } from "./map-preview-flow";
import {
    ambiguousLayer,
    chosenSource,
    clusterLayer,
    evidenceLabelLayer,
    hopLayer,
    labelLayer,
    markerLayer,
    raisedAmbiguousLayer,
    raisedHopLayer,
    raisedLabelLayer,
    raisedLayer,
    roleZoom,
} from "./map-preview-style";

const trailDash = [6, 4.5];
const dashPeriod = trailDash[0] + trailDash[1];
const margin = 5;

// Canvas can tessellate every dash before clipping, even far outside the viewport.
// Intersect the segment's parameter range with both padded axes in CSS pixels.
function strokeTrail(
    ctx: CanvasRenderingContext2D,
    from: Point,
    to: Point,
    width: number,
    height: number,
) {
    const right = width + margin;
    const bottom = height + margin;
    if (
        (from.x < -margin && to.x < -margin) ||
        (from.x > right && to.x > right) ||
        (from.y < -margin && to.y < -margin) ||
        (from.y > bottom && to.y > bottom)
    )
        return false;

    const dx = to.x - from.x;
    const dy = to.y - from.y;
    // Same-side rejection above also excludes parallel segments outside each boundary.
    let enter = 0;
    let leave = 1;
    if (from.x < -margin) enter = (-margin - from.x) / dx;
    else if (from.x > right) enter = (right - from.x) / dx;
    if (to.x < -margin) leave = (-margin - from.x) / dx;
    else if (to.x > right) leave = (right - from.x) / dx;
    if (from.y < -margin) enter = Math.max(enter, (-margin - from.y) / dy);
    else if (from.y > bottom) enter = Math.max(enter, (bottom - from.y) / dy);
    if (to.y < -margin) leave = Math.min(leave, (-margin - from.y) / dy);
    else if (to.y > bottom) leave = Math.min(leave, (bottom - from.y) / dy);
    if (enter >= leave || (!dx && !dy)) return false;

    // Start partway through the original dash pattern, not at a new dash on the edge.
    ctx.lineDashOffset = enter ? (enter * Math.hypot(dx, dy)) % dashPeriod : 0;
    ctx.beginPath();
    // Roundoff after interpolating very long segments can put a point just beyond the margin.
    ctx.moveTo(
        Math.max(-margin, Math.min(right, from.x + enter * dx)),
        Math.max(-margin, Math.min(bottom, from.y + enter * dy)),
    );
    ctx.lineTo(
        Math.max(-margin, Math.min(right, from.x + leave * dx)),
        Math.max(-margin, Math.min(bottom, from.y + leave * dy)),
    );
    ctx.stroke();
    return true;
}

// Rasterize marker and nameplate cutouts once per map change, not per packet frame.
function markerMask(map: MapLibre, mask: CanvasRenderingContext2D) {
    const large = map.getZoom() >= roleZoom;
    const layers = [
        markerLayer,
        clusterLayer,
        raisedLayer,
        labelLayer,
        evidenceLabelLayer,
        raisedLabelLayer,
        hopLayer,
        raisedHopLayer,
        ambiguousLayer,
        raisedAmbiguousLayer,
    ];
    mask.font = "12px sans-serif";
    for (const { layer, geometry, properties } of map.queryRenderedFeatures({ layers })) {
        if (geometry.type !== "Point") continue;
        const { x, y } = map.project([geometry.coordinates[0], geometry.coordinates[1]]);
        if (layer.id === hopLayer || layer.id === raisedHopLayer) {
            const width = mask.measureText(String(properties.hopLabel)).width + 6;
            const offset = layer.id === raisedHopLayer ? 15.5 : large ? 13.75 : 11.25;
            mask.fillRect(x - width / 2, y - offset - 9, width, 18);
        } else if (layer.id === ambiguousLayer || layer.id === raisedAmbiguousLayer) {
            mask.fillRect(x + 5, y - 10, 18, 20);
        } else if (layer.type === "symbol") {
            const name = String(properties.name ?? "");
            const hop = String(properties.hopLabel ?? "");
            const nameWidth = mask.measureText(name).width;
            // MapLibre wraps names at 14 em in the 12px name style.
            const width = Math.max(nameWidth, mask.measureText(hop).width) + 16;
            const height = 20 * (Math.max(1, Math.ceil(nameWidth / 168)) + Number(!!hop));
            const top = layer.id === raisedLabelLayer ? 17 : large ? 12 : 9;
            mask.fillRect(x - width / 2, y + top, width, height);
        } else {
            let radius = large ? 10 : 7;
            if (properties.confidence) radius = large ? 16 : 13;
            if (layer.id === raisedLayer) radius = properties.confidence ? 19 : 15;
            if (layer.id === clusterLayer) radius = 19;
            mask.beginPath();
            mask.arc(x, y, radius, 0, Math.PI * 2);
            mask.fill();
        }
    }
}

export function mountLiveFlow(map: MapLibre, subscribe: LiveFlowSource, diagnostics: boolean) {
    const canvas = document.createElement("canvas");
    canvas.setAttribute("data-live-flow", "");
    canvas.setAttribute("aria-hidden", "true");
    canvas.style.cssText = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none";
    const ctx = canvas.getContext("2d")!;
    const mask = document.createElement("canvas").getContext("2d")!;
    map.getCanvasContainer().append(canvas);
    let color = "",
        casing = "";
    let dirty = true;
    let width = 0;
    let height = 0;
    let frame: FlowFrame | undefined;
    function theme() {
        color = String(map.getPaintProperty("preview-flow-head", "circle-color"));
        casing = String(map.getPaintProperty("preview-flow-head", "circle-stroke-color"));
        dirty = true;
    }
    theme();
    function draw(data: FlowFrame) {
        frame = data;
        if (dirty && data.features.length) {
            const surface = map.getCanvas();
            if (canvas.width !== surface.width || canvas.height !== surface.height) {
                canvas.width = mask.canvas.width = surface.width;
                canvas.height = mask.canvas.height = surface.height;
            }
            width = surface.clientWidth;
            height = surface.clientHeight;
            const sx = surface.width / Math.max(1, width);
            const sy = surface.height / Math.max(1, height);
            mask.setTransform(sx, 0, 0, sy, 0, 0);
            mask.clearRect(0, 0, width, height);
            markerMask(map, mask);
            ctx.setTransform(sx, 0, 0, sy, 0, 0);
            dirty = false;
        }
        ctx.save();
        ctx.resetTransform();
        ctx.clearRect(0, 0, canvas.width, canvas.height);
        ctx.restore();
        const detail: object[] | undefined = diagnostics ? [] : undefined;
        let painted = false;
        ctx.strokeStyle = color;
        ctx.lineWidth = 3;
        ctx.setLineDash(trailDash);
        for (const { geometry, properties } of data.features) {
            if (geometry.type !== "LineString") continue;
            const [start, end] = geometry.coordinates;
            const from = map.project([start[0], start[1]]);
            const to = map.project([end[0], end[1]]);
            ctx.globalAlpha = properties.opacity;
            if (strokeTrail(ctx, from, to, width, height)) painted = true;
            detail?.push({ ...properties, x1: from.x, y1: from.y, x2: to.x, y2: to.y });
        }
        ctx.setLineDash([]);
        ctx.fillStyle = color;
        for (const { geometry, properties } of data.features) {
            if (geometry.type !== "Point" || properties.kind === "schematic") continue;
            const [lng, lat] = geometry.coordinates;
            const { x: cx, y: cy } = map.project([lng, lat]);
            const head = properties.kind === "head";
            const r = head ? 6 : properties.radius! + (map.getZoom() >= roleZoom ? 5 : 0) + 1.5;
            detail?.push({ ...properties, cx, cy, r });
            const lineWidth = head ? 2 : 3;
            const outer = r + lineWidth / 2;
            if (cx < -outer || cy < -outer || cx > width + outer || cy > height + outer) continue;
            ctx.globalAlpha = properties.opacity;
            ctx.strokeStyle = head ? casing : color;
            ctx.lineWidth = lineWidth;
            ctx.beginPath();
            ctx.arc(cx, cy, r, 0, 2 * Math.PI);
            if (head) ctx.fill();
            ctx.stroke();
            painted = true;
        }
        if (painted) {
            ctx.save();
            ctx.resetTransform();
            ctx.globalAlpha = 1;
            ctx.globalCompositeOperation = "destination-out";
            ctx.drawImage(mask.canvas, 0, 0);
            ctx.restore();
        }
        if (detail)
            canvas.dispatchEvent(
                new CustomEvent("map-live-flow-rendered", { bubbles: true, detail }),
            );
    }
    function invalidate() {
        dirty = true;
    }
    function changed({ sourceId }: { sourceId: string }) {
        if (sourceId === "markers" || sourceId === chosenSource) invalidate();
    }
    function refresh() {
        if (dirty && frame?.features.length) draw(frame);
    }
    map.on("styledata", theme);
    map.on("move", invalidate);
    map.on("resize", invalidate);
    map.on("sourcedata", changed);
    map.on("render", refresh);
    const stop = playLiveFlows(draw, subscribe);
    return () => {
        map.off("styledata", theme);
        map.off("move", invalidate);
        map.off("resize", invalidate);
        map.off("sourcedata", changed);
        map.off("render", refresh);
        stop();
        canvas.remove();
    };
}
