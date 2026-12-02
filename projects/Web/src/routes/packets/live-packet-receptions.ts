import { print } from "graphql";
import type { Client } from "graphql-ws";
import { createStore } from "zustand/vanilla";
import type { PacketTableStatusRow } from "../../components/packets/packet-table";
import {
    LivePacketReceptionsDocument,
    type LivePacketReceptionsSubscription,
    type LiveReceptionFragment,
} from "../../generated/graphql.ts";
import { liveActivityStore } from "../../live-activity.ts";
import { liveReceptions, retainLiveReception } from "../../receptions/live-receptions.ts";
import { receptionRow, type PacketReception } from "./packet-data.ts";

const query = print(LivePacketReceptionsDocument);
type Entry = PacketReception | PacketTableStatusRow;
type Boundary = PacketTableStatusRow & { resumedAt?: string };
type Markers = ReadonlyMap<string | null, Boundary>;
export const packetTimeline = createStore<Markers>(() => new Map());

function pruneMarkers() {
    const { receptions, evicted } = liveReceptions.getState();
    if (!evicted) return;
    const previous = packetTimeline.getState();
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
    const anchor = liveReceptions.getState().receptions[0]?.id ?? null;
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
        marker = { id, status, occurredAt };
    }
    packetTimeline.setState(new Map(markers).set(anchor, marker), true);
}

export function subscribeToLivePacketReceptions() {
    type Operation = { dispose?: () => void; delivering: boolean };
    let operation: Operation | undefined;
    let requestedClient: Client | undefined;
    let paused = false;

    function stop(status?: "paused" | "lost-connection", dispose = true, occurredAt?: string) {
        const current = operation;
        if (!current) return;
        operation = undefined;
        if (dispose) current.dispose?.();
        if (status) mark(status, occurredAt);
    }

    function reconcile() {
        const { activityPaused, socketClient, disconnectedAt } = liveActivityStore.getState();
        if (activityPaused) {
            paused = true;
            stop("paused");
            return;
        }
        if (!paused && requestedClient === socketClient) return;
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
                    if (result.errors?.length || !result.data) return lost(true);
                    const reception = result.data.meshPacketReceptionProcessed;
                    if (!reception) return;
                    if (!current.delivering) {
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

    const unbindMarkers = liveReceptions.subscribe(pruneMarkers);
    const unsubscribe = liveActivityStore.subscribe(reconcile);
    pruneMarkers();
    reconcile();
    return () => {
        unsubscribe();
        unbindMarkers();
        stop(
            operation?.delivering || liveReceptions.getState().receptions.length
                ? "paused"
                : undefined,
        );
    };
}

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
        const row = receptionRow(reception);
        const marker = markers.get(row.id);
        if (marker) {
            if (index === 0) rows.push(marker);
            else if (seen.size) betweenSegments ??= marker;
        }
        if (!matches(row)) continue;
        if (betweenSegments) rows.push(betweenSegments);
        betweenSegments = undefined;
        seen.add(row.id);
        rows.push(row);
    }
    const first = markers.get(null);
    if (first && !evicted && (seen.size || !live.length)) rows.push(first);
    if (evicted && (seen.size > 0 || history.length > 0))
        rows.push({ id: "live-retention-boundary", status: "history-gap" });
    for (const row of history) {
        if (seen.has(row.id)) continue;
        seen.add(row.id);
        rows.push(row);
    }
    return { rows, loadedReceptions: seen.size };
}
