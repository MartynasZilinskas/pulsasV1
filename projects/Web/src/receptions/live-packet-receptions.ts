import { print } from "graphql";
import type { Client } from "graphql-ws";
import { createStore } from "zustand/vanilla";
import type { PacketTableRow, PacketTableStatusRow } from "../components/packets/packet-table";
import {
    LivePacketReceptionsDocument,
    type LivePacketReceptionsSubscription,
    type LiveReceptionFragment,
} from "../generated/graphql.ts";
import { liveActivityStore } from "../live-activity.ts";
import { packetFeed, retainLiveReception } from "./live-receptions.ts";
import { receptionRow, type PacketReception } from "./packet-data.ts";

const query = print(LivePacketReceptionsDocument);
type Entry = PacketReception | PacketTableStatusRow;
type Boundary = PacketTableStatusRow & { resumedAt?: string };
type Markers = ReadonlyMap<string | null, Boundary>;
export const packetTimeline = createStore<Markers>(() => new Map());

function boundaryRows({ resumedAt, ...marker }: Boundary): PacketTableStatusRow[] {
    if (!resumedAt) return [marker];
    return [{ id: `${marker.id}:resume`, status: "resumed", occurredAt: resumedAt }, marker];
}

function pruneMarkers() {
    const { receptions, evicted } = packetFeed.getState();
    if (!evicted) return;
    const previous = packetTimeline.getState();
    if (!previous.size) return;
    const retained = new Set(receptions.map(({ id }) => id));
    const next = new Map(previous);
    for (const anchor of previous.keys()) {
        if (anchor === null || !retained.has(anchor)) next.delete(anchor);
    }
    if (next.size !== previous.size) packetTimeline.setState(next, true);
}

function mark(
    status: "live" | "paused" | "lost-connection",
    occurredAt = new Date().toISOString(),
) {
    const anchor = packetFeed.getState().receptions[0]?.id ?? null;
    const markers = packetTimeline.getState();
    const previous = markers.get(anchor);
    const interruption = previous?.status === "paused" || previous?.status === "lost-connection";
    const id = previous?.id ?? `live-boundary:${anchor ?? "initial"}`;
    let marker: Boundary;
    if (status === "live") {
        if (interruption && !previous.resumedAt) marker = { ...previous, resumedAt: occurredAt };
        else if (previous) return;
        else marker = { id, status: anchor === null ? "live" : "resumed", occurredAt };
    } else {
        if (interruption && !previous.resumedAt) return;
        // Toggling without a new packet reopens the same pause.
        const samePause = status === "paused" && previous?.status === "paused";
        marker = { id, status, occurredAt: samePause ? previous.occurredAt : occurredAt };
    }
    packetTimeline.setState(new Map(markers).set(anchor, marker), true);
}

export function subscribeToLivePacketReceptions() {
    type Operation = { dispose?: () => void; delivering: boolean };
    let operation: Operation | undefined;
    let pausedOperation: Operation | undefined;
    let requestedClient: Client | undefined;
    let paused = false;

    function stop(status?: "paused" | "lost-connection", dispose = true, occurredAt?: string) {
        const current = operation;
        if (!current) return;
        operation = undefined;
        if (dispose) current.dispose?.();
        if (status) mark(status, occurredAt);
    }

    function reconcile(manualResume = false) {
        const { activityPaused, socketClient, disconnectedAt, transportStatus } =
            liveActivityStore.getState();
        if (activityPaused) {
            paused = true;
            stop("paused");
            return;
        }
        // A packet operation can end without closing the shared WebSocket.
        const retry = manualResume && !operation && transportStatus === "connected";
        if (!paused && requestedClient === socketClient && !retry) return;
        if (operation && requestedClient !== socketClient)
            stop(
                "lost-connection",
                false,
                disconnectedAt === undefined ? undefined : new Date(disconnectedAt).toISOString(),
            );
        paused = false;
        requestedClient = socketClient;
        if (!socketClient) return;

        const current: Operation = { delivering: false };
        operation = current;
        const lost = (dispose = false) => {
            if (operation === current) stop("lost-connection", dispose);
        };
        current.dispose = socketClient.subscribe<LivePacketReceptionsSubscription>(
            { query },
            {
                next(result) {
                    if (operation !== current) return;
                    if (!result.data) return lost(true);
                    let reception = result.data.meshPacketReceptionProcessed;
                    // A missing group code or route must not disconnect an otherwise usable feed.
                    for (const { path } of result.errors ?? []) {
                        if (!reception || path?.[0] !== "meshPacketReceptionProcessed")
                            return lost(true);
                        if (path[1] === "pathAssessment") {
                            reception = { ...reception, pathAssessment: null };
                        } else if (path[1] !== "packet" || path[2] !== "sharedPayload") {
                            return lost(true);
                        }
                    }
                    if (!reception) return;
                    if (!current.delivering && !liveActivityStore.getState().packetLivePaused) {
                        current.delivering = true;
                        mark("live");
                    }
                    retainLiveReception(reception);
                },
                error: () => lost(),
                complete: () => lost(),
            },
        );
    }

    const unbindMarkers = packetFeed.subscribe(pruneMarkers);
    const unsubscribe = liveActivityStore.subscribe((next, previous) => {
        const manualResume = previous.packetLivePaused && !next.packetLivePaused;
        if (next.packetLivePaused && !previous.packetLivePaused) {
            pausedOperation = operation;
            if (operation) operation.delivering = false;
            mark("paused");
        } else if (
            manualResume &&
            operation &&
            operation === pausedOperation &&
            next.transportStatus === "connected"
        ) {
            // Manual resume reopens an existing feed. Reconnection still needs delivery.
            const anchor = packetFeed.getState().receptions[0]?.id ?? null;
            if (packetTimeline.getState().get(anchor)?.status === "paused") mark("live");
        }
        if (manualResume) pausedOperation = undefined;
        reconcile(manualResume);
    });
    pruneMarkers();
    if (liveActivityStore.getState().packetLivePaused) mark("paused");
    reconcile();
    return () => {
        unsubscribe();
        unbindMarkers();
        stop(
            operation?.delivering || packetFeed.getState().receptions.length ? "paused" : undefined,
        );
    };
}

export function groupDisplayRows(
    rows: readonly PacketTableRow[],
    live: readonly LiveReceptionFragment[],
    markers: Markers,
) {
    const gaps = [...markers].filter(
        ([, marker]) => marker.status === "paused" || marker.status === "lost-connection",
    );
    if (!gaps.length) return rows;
    // Only the first reception creates a group row. Further hearings can separate
    // pauses without moving that row or introducing another one.
    const positions = new Map(live.map(({ id }, index) => [id, index]));
    const result: (PacketTableRow | PacketTableStatusRow)[] = [];
    let next = 0;
    for (const [anchor, marker] of gaps.reverse()) {
        const boundary = anchor === null ? live.length : positions.get(anchor);
        if (boundary === undefined) continue;
        while (next < rows.length) {
            const row = rows[next];
            const index = positions.get(row.group?.firstReceptionId ?? row.id);
            if (index === undefined || index >= boundary) break;
            result.push(row);
            next++;
        }
        result.push(...boundaryRows(marker));
    }
    return result.concat(rows.slice(next));
}

// The rolling buffer retains immutable fragments across snapshots. Key by object, not ID,
// so a corrected reception never reuses the old presentation.
const liveRows = new WeakMap<LiveReceptionFragment, PacketReception>();

export function packetDisplayRows(
    history: readonly PacketReception[],
    live: readonly LiveReceptionFragment[],
    markers: Markers,
    evicted: boolean,
    matches: (row: PacketReception) => boolean,
) {
    const rows: Entry[] = [];
    const seen = new Set<string>();
    let betweenSegments: Boundary | undefined;
    for (const [index, reception] of live.entries()) {
        let row = liveRows.get(reception);
        if (!row) {
            row = receptionRow(reception);
            liveRows.set(reception, row);
        }
        const marker = markers.get(row.id);
        if (marker) {
            if (index === 0) rows.push(...boundaryRows(marker));
            else if (seen.size) betweenSegments ??= marker;
        }
        if (!matches(row)) continue;
        if (betweenSegments) rows.push(...boundaryRows(betweenSegments));
        betweenSegments = undefined;
        seen.add(row.id);
        rows.push(row);
    }
    const first = markers.get(null);
    if (first && !evicted && (seen.size || !live.length)) rows.push(...boundaryRows(first));
    if (evicted && (seen.size > 0 || history.length > 0))
        rows.push({ id: "live-retention-boundary", status: "history-gap" });
    for (const row of history) {
        if (seen.has(row.id)) continue;
        seen.add(row.id);
        rows.push(row);
    }
    return { rows, loadedReceptions: seen.size };
}
