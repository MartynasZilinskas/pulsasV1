import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useStore } from "zustand";
import { TrafficDistributionsDocument, TrafficOverviewDocument } from "../../generated/graphql";
import { liveActivityStore } from "../../live-activity";
import type { InvestigationSearch } from "../../receptions/investigation-search";
import { packetGraphQL } from "../../receptions/packet-data";
import { observationRange, type Period } from "../observation-period";

export function useMeshTraffic(
    period: Period,
    filter: Pick<InvestigationSearch, "regionCodes" | "observerIds" | "packetTypes">,
    active = true,
) {
    const paused = useStore(liveActivityStore, (state) => state.activityPaused);
    return useQuery({
        queryKey: ["mesh-traffic", period, filter],
        enabled: active,
        placeholderData: keepPreviousData,
        queryFn: async ({ signal }) => {
            const range = observationRange(period);
            const variables = { ...range, filter };
            const client = packetGraphQL();
            // Three traffic reads exceed the single-operation cost budget. Pin both to the same range.
            const [
                { meshTrafficSummary: summary, meshTrafficTrend: trend },
                { meshTrafficDistributions: distributions },
            ] = await Promise.all([
                client.request({ document: TrafficOverviewDocument, variables, signal }),
                client.request({ document: TrafficDistributionsDocument, variables, signal }),
            ]);
            if (!summary || !trend || !distributions)
                throw new Error("Incomplete mesh traffic response.");
            return { ...range, filter, summary, trend, distributions };
        },
        gcTime: 0,
        refetchInterval: paused ? false : 30_000,
        retry: false,
    });
}
