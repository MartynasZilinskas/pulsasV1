import { useQuery } from "@tanstack/react-query";
import { print } from "graphql";
import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import {
    NodeObserverChangesDocument,
    NodeObserversDocument,
    type NodeObserverChangesSubscription,
    type NodeObserversQuery,
} from "../generated/graphql.ts";
import { liveActivityStore } from "../live-activity.ts";
import { nextPage, packetGraphQL, sortableInstant } from "../receptions/packet-data.ts";
import { nodeRegistryStore } from "./node-registry.ts";

type Observer = NodeObserversQuery["observers"]["edges"][number]["node"];
type Presence = NonNullable<NodeObserverChangesSubscription["meshObserverChanged"]>;
type Update = Presence & { receivedAt: number; packetStats?: Observer["packetStats"] };
const changes = print(NodeObserverChangesDocument);
export type ObserverRecord = Pick<
    Observer,
    "id" | "publicKey" | "name" | "regionCode" | "status" | "lastStatusAt"
> & {
    nodeId: string | null;
    deviceUptimeSeconds: number | null;
    packetsLastHour: number | null;
    totalPackets: number | null;
    lastPacketAt: string | null;
};

async function readObservers(signal: AbortSignal) {
    const client = packetGraphQL();
    const startedAt = Date.now();
    const rows = new Map<string, Update>();
    let after: string | null = null;
    do {
        const page: NodeObserversQuery = await client.request({
            document: NodeObserversDocument,
            variables: { after },
            signal,
        });
        for (const { node } of page.observers.edges) {
            if (!node.packetStats) throw new Error("Missing observer packet statistics");
            rows.set(node.id, { ...node, receivedAt: Date.now() });
        }
        after = nextPage(page.observers.pageInfo, after);
    } while (after);
    return { rows, startedAt };
}

export function useNodeObservers(view: "all" | "observers") {
    const enabled = view === "observers";
    const registry = useStore(nodeRegistryStore, (state) => state.nodesById);
    const socket = useStore(liveActivityStore, (state) =>
        enabled && !state.activityPaused ? state.socketClient : undefined,
    );
    const { data, isPending, isError, refetch } = useQuery({
        queryKey: ["node-observers", view],
        enabled,
        queryFn: ({ signal }) => readObservers(signal),
        refetchInterval: 60_000,
        gcTime: 0,
        retry: false,
    });
    const [live, setLive] = useState<ReadonlyMap<string, Update>>(() => new Map());
    const [now, setNow] = useState(Date.now);
    useEffect(() => {
        if (!enabled) return;
        setNow(Date.now());
        const timer = window.setInterval(() => setNow(Date.now()), 1000);
        return () => {
            window.clearInterval(timer);
            setLive(new Map());
        };
    }, [enabled]);

    useEffect(() => {
        if (!socket) return;
        return socket.subscribe<NodeObserverChangesSubscription>(
            { query: changes },
            {
                next({ data }) {
                    const row = data?.meshObserverChanged;
                    if (!row) return;
                    const update = { ...row, receivedAt: Date.now() };
                    setLive((previous) => {
                        const last = previous.get(row.id)?.lastStatusAt;
                        if (
                            last &&
                            sortableInstant(last) >= sortableInstant(row.lastStatusAt ?? "")
                        )
                            return previous;
                        return new Map(previous).set(row.id, update);
                    });
                },
                // The periodic snapshot continues if this operation ends.
                error: () => {},
                complete: () => {},
            },
        );
    }, [socket]);

    const byKey = useMemo(() => {
        if (!enabled) return;
        return new Map(
            Array.from(registry.values(), (node) => [node.publicKey.toLowerCase(), node]),
        );
    }, [enabled, registry]);
    const rows = useMemo(() => {
        // A status can arrive while a snapshot is paging. Keep the newer presence and the snapshot's counts.
        const merged = new Map(data?.rows);
        for (const [id, update] of live) {
            const snapshot = merged.get(id);
            if (!snapshot) {
                if (!data || update.receivedAt >= data.startedAt) merged.set(id, update);
            } else if (
                sortableInstant(update.lastStatusAt ?? "") >
                sortableInstant(snapshot.lastStatusAt ?? "")
            ) {
                merged.set(id, { ...update, packetStats: snapshot.packetStats });
            }
        }
        return merged;
    }, [data, live]);
    const observers = useMemo(
        () =>
            Array.from(rows.values(), (row): ObserverRecord => {
                const { id, publicKey, lastStatusAt, packetStats } = row;
                const node = byKey?.get(publicKey.toLowerCase());
                const status =
                    row.status === "ONLINE" &&
                    lastStatusAt &&
                    now - Date.parse(lastStatusAt) >= 60_000
                        ? "STALE"
                        : row.status;
                return {
                    id,
                    publicKey,
                    lastStatusAt,
                    status,
                    nodeId: node?.id ?? null,
                    name: row.name?.trim() || node?.name || null,
                    regionCode:
                        row.regionCode ?? packetStats?.lastRegionCode ?? node?.regionCode ?? null,
                    deviceUptimeSeconds:
                        row.deviceUptimeSeconds == null ? null : Number(row.deviceUptimeSeconds),
                    packetsLastHour: packetStats ? Number(packetStats.packetsLastHour) : null,
                    totalPackets: packetStats ? Number(packetStats.totalPackets) : null,
                    lastPacketAt: packetStats?.lastPacketAt ?? null,
                };
            }),
        [rows, byKey, now],
    );
    return { observers, now, isPending, isError, refetch };
}
