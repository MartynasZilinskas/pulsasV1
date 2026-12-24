import { useQuery } from "@tanstack/react-query";
import { useStore } from "zustand";
import {
    type FloodOverlapMode,
    type MeshObserverActivityFilterInput,
    ObserverActivityDocument,
    ObserverChoicesDocument,
    type ObserverChoicesQuery,
    ObserverOverlapDocument,
} from "../../generated/graphql";
import { liveActivityStore } from "../../live-activity";
import { nextPage, packetGraphQL } from "../../receptions/packet-data";
import { observationRange, type Period } from "../observation-period";

export function useObserverChoices(active: boolean) {
    const paused = useStore(liveActivityStore, (state) => state.activityPaused);
    return useQuery({
        queryKey: ["observer-choices"],
        enabled: active,
        queryFn: async ({ signal }) => {
            const client = packetGraphQL();
            const choices = [];
            let after: string | null = null;
            do {
                const page: ObserverChoicesQuery = await client.request({
                    document: ObserverChoicesDocument,
                    variables: { after },
                    signal,
                });
                for (const { node } of page.observers.edges) {
                    choices.push({
                        ...node,
                        uptimeSeconds:
                            node.uptimeSeconds == null ? null : Number(node.uptimeSeconds),
                        deviceUptimeSeconds:
                            node.deviceUptimeSeconds == null
                                ? null
                                : Number(node.deviceUptimeSeconds),
                    });
                }
                after = nextPage(page.observers.pageInfo, after);
            } while (after);
            return choices;
        },
        refetchInterval: paused ? false : 30_000,
        retry: false,
    });
}

export function useObserverComparison(
    period: Period,
    filter: MeshObserverActivityFilterInput,
    a: string,
    b: string,
    mode: FloodOverlapMode,
    active: boolean,
) {
    const paused = useStore(liveActivityStore, (state) => state.activityPaused);
    return useQuery({
        queryKey: ["observer-comparison", period, filter, a, b, mode],
        enabled: active && !!a && a !== b,
        queryFn: async ({ signal }) => {
            const range = observationRange(period);
            const client = packetGraphQL();
            async function activity(observerId: string) {
                const { observerActivitySummary: result } = await client.request({
                    document: ObserverActivityDocument,
                    variables: { ...range, filter, observerId },
                    signal,
                });
                if (result?.__typename !== "MeshObserverActivitySummary")
                    throw new Error(result?.message ?? "Missing observer activity.");
                return result;
            }
            async function compare() {
                const { observerFloodOverlap: result } = await client.request({
                    document: ObserverOverlapDocument,
                    variables: { ...range, filter, observerAId: a, observerBId: b, mode },
                    signal,
                });
                if (result?.__typename !== "MeshObserverFloodOverlap")
                    throw new Error(result?.message ?? "Missing observer overlap.");
                return result;
            }
            // Three reads exceed one operation's budget. Publish only a complete selection.
            const [first, second, overlap] = await Promise.all([
                activity(a),
                b ? activity(b) : undefined,
                b ? compare() : undefined,
            ]);
            return { ...range, first, second, overlap };
        },
        gcTime: 0,
        refetchInterval: paused ? false : 30_000,
        retry: false,
    });
}
