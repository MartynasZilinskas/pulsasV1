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

// Stroke a single segment rather than tessellating hundreds of individual dashes.
// Two texels per CSS pixel keep the half-pixel gap exact at any display scale.
function trailPattern(ctx: CanvasRenderingContext2D, color: string) {
    const tile = document.createElement("canvas");
    tile.width = dashPeriod * 2;
    tile.height = 1;
    const ink = tile.getContext("2d")!;
    ink.fillStyle = color;
    ink.fillRect(0, 0, trailDash[0] * 2, 1);
    return ctx.createPattern(tile, "repeat")!;
}

// Intersect the segment's parameter range with both padded axes in CSS pixels.
function strokeTrail(
    ctx: CanvasRenderingContext2D,
    pattern: CanvasPattern | undefined,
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

    // Keep the original phase, even when the start is far offscreen.
    const x = from.x + enter * dx;
    const y = from.y + enter * dy;
    const length = Math.hypot(dx, dy);
    const phase = (enter * length) % dashPeriod;
    if (pattern) {
        const ux = dx / length;
        const uy = dy / length;
        pattern.setTransform({
            a: ux / 2,
            b: uy / 2,
            c: -uy / 2,
            d: ux / 2,
            e: x - ux * phase,
            f: y - uy * phase,
        });
    } else {
        ctx.lineDashOffset = phase;
    }
    ctx.beginPath();
    // Roundoff after interpolating very long segments can put a point just beyond the margin.
    ctx.moveTo(Math.max(-margin, Math.min(right, x)), Math.max(-margin, Math.min(bottom, y)));
    ctx.lineTo(
        Math.max(-margin, Math.min(right, from.x + leave * dx)),
        Math.max(-margin, Math.min(bottom, from.y + leave * dy)),
    );
    ctx.stroke();
    return true;
}

type Cutout =
    | { x: number; y: number; radius: number }
    | { x: number; y: number; width: number; height: number };

// Cache CSS-pixel geometry rather than copying a viewport-sized mask between canvases.
function markerCutouts(map: MapLibre, ctx: CanvasRenderingContext2D) {
    const cutouts: Cutout[] = [];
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
    ctx.font = "12px sans-serif";
    for (const { layer, geometry, properties } of map.queryRenderedFeatures({ layers })) {
        if (geometry.type !== "Point") continue;
        const { x, y } = map.project([geometry.coordinates[0], geometry.coordinates[1]]);
        if (layer.id === hopLayer || layer.id === raisedHopLayer) {
            const width = ctx.measureText(String(properties.hopLabel)).width + 6;
            const offset = layer.id === raisedHopLayer ? 15.5 : large ? 13.75 : 11.25;
            cutouts.push({ x: x - width / 2, y: y - offset - 9, width, height: 18 });
        } else if (layer.id === ambiguousLayer || layer.id === raisedAmbiguousLayer) {
            cutouts.push({ x: x + 5, y: y - 10, width: 18, height: 20 });
        } else if (layer.type === "symbol") {
            const name = String(properties.name ?? "");
            const hop = String(properties.hopLabel ?? "");
            const nameWidth = ctx.measureText(name).width;
            // MapLibre wraps names at 14 em in the 12px name style.
            const width = Math.max(nameWidth, ctx.measureText(hop).width) + 16;
            const height = 20 * (Math.max(1, Math.ceil(nameWidth / 168)) + Number(!!hop));
            const top = layer.id === raisedLabelLayer ? 17 : large ? 12 : 9;
            cutouts.push({ x: x - width / 2, y: y + top, width, height });
        } else {
            let radius = large ? 10 : 7;
            if (properties.confidence) radius = large ? 16 : 13;
            if (layer.id === raisedLayer) radius = properties.confidence ? 19 : 15;
            if (layer.id === clusterLayer) radius = 19;
            cutouts.push({ x, y, radius });
        }
    }
    return cutouts;
}

export function mountLiveFlow(map: MapLibre, subscribe: LiveFlowSource, diagnostics: boolean) {
    const canvas = document.createElement("canvas");
    canvas.setAttribute("data-live-flow", "");
    canvas.setAttribute("aria-hidden", "true");
    canvas.style.cssText = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none";
    const ctx = canvas.getContext("2d")!;
    const container = map.getCanvasContainer();
    container.append(canvas);
    let color = "",
        casing = "";
    // Both engines support both APIs, but native dashes are faster in Gecko
    // while Chromium can stall tessellating even viewport-clipped dashes.
    const nativeDashes = /\bGecko\//.test(navigator.userAgent);
    let pattern: CanvasPattern | undefined;
    let cutouts: Cutout[] | undefined;
    let dirty = true;
    let width = 0;
    let height = 0;
    let frame: FlowFrame | undefined;
    let pending = 0;
    let lastPaint: CSSNumberish | null = null;
    function theme() {
        const next = String(map.getPaintProperty("preview-flow-head", "circle-color"));
        if (!nativeDashes && next !== color) pattern = trailPattern(ctx, next);
        color = next;
        casing = String(map.getPaintProperty("preview-flow-head", "circle-stroke-color"));
        dirty = true;
    }
    theme();
    function draw(data: FlowFrame) {
        if (dirty && data.features.length) {
            const surface = map.getCanvas();
            if (canvas.width !== surface.width || canvas.height !== surface.height) {
                canvas.width = surface.width;
                canvas.height = surface.height;
            }
            width = surface.clientWidth;
            height = surface.clientHeight;
            const sx = surface.width / Math.max(1, width);
            const sy = surface.height / Math.max(1, height);
            cutouts = undefined;
            ctx.setTransform(sx, 0, 0, sy, 0, 0);
            dirty = false;
        }
        ctx.save();
        ctx.resetTransform();
        ctx.clearRect(0, 0, canvas.width, canvas.height);
        ctx.restore();
        const detail: object[] | undefined = diagnostics ? [] : undefined;
        let painted = false;
        ctx.strokeStyle = pattern ?? color;
        ctx.lineWidth = 3;
        if (!pattern) ctx.setLineDash(trailDash);
        for (const { geometry, properties } of data.features) {
            if (geometry.type !== "LineString") continue;
            const [start, end] = geometry.coordinates;
            const from = map.project([start[0], start[1]]);
            const to = map.project([end[0], end[1]]);
            ctx.globalAlpha = properties.opacity;
            if (strokeTrail(ctx, pattern, from, to, width, height)) painted = true;
            detail?.push({ ...properties, x1: from.x, y1: from.y, x2: to.x, y2: to.y });
        }
        if (!pattern) ctx.setLineDash([]);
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
            ctx.globalAlpha = 1;
            ctx.fillStyle = "black";
            ctx.globalCompositeOperation = "destination-out";
            cutouts ??= markerCutouts(map, ctx);
            for (const shape of cutouts) {
                if ("radius" in shape) {
                    ctx.beginPath();
                    ctx.arc(shape.x, shape.y, shape.radius, 0, Math.PI * 2);
                    ctx.fill();
                } else {
                    ctx.fillRect(shape.x, shape.y, shape.width, shape.height);
                }
            }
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
    // MapLibre applies camera changes in its own RAF. During a gesture, let render
    // consume the latest sample; keep a fallback RAF for gaps between input events.
    function paint() {
        if (pending) cancelAnimationFrame(pending);
        pending = 0;
        if (!frame?.features.length) return;
        const now = document.timeline.currentTime;
        if (now !== null && lastPaint === now) {
            pending = requestAnimationFrame(paint);
            return;
        }
        lastPaint = now;
        draw(frame);
    }
    function refresh() {
        if (dirty || pending) paint();
    }
    // Input can queue a camera frame after the fallback was already requested.
    // Follow MapLibre's input listeners (including drags outside the canvas) so
    // the fallback never paints the old projection ahead of that camera frame.
    function deferFallback() {
        if (!pending) return;
        cancelAnimationFrame(pending);
        pending = requestAnimationFrame(paint);
    }
    function drag() {
        if (pending && map.dragPan.isActive()) deferFallback();
    }
    function playback(data: FlowFrame) {
        frame = data;
        if (!data.features.length) {
            cancelAnimationFrame(pending);
            pending = 0;
            draw(data);
        } else if (map.isMoving() || map.dragPan.isActive() || map.touchZoomRotate.isActive()) {
            pending ||= requestAnimationFrame(paint);
        } else {
            paint();
        }
    }
    map.on("styledata", theme);
    map.on("move", invalidate);
    map.on("resize", invalidate);
    map.on("sourcedata", changed);
    map.on("render", refresh);
    container.ownerDocument.addEventListener("mousemove", drag, { capture: true, passive: true });
    container.addEventListener("touchmove", deferFallback, { passive: true });
    container.addEventListener("wheel", deferFallback, { passive: true });
    const stop = playLiveFlows(playback, subscribe);
    return () => {
        container.ownerDocument.removeEventListener("mousemove", drag, true);
        container.removeEventListener("touchmove", deferFallback);
        container.removeEventListener("wheel", deferFallback);
        map.off("styledata", theme);
        map.off("move", invalidate);
        map.off("resize", invalidate);
        map.off("sourcedata", changed);
        map.off("render", refresh);
        stop();
        canvas.remove();
    };
}
