import { useQuery } from "@tanstack/react-query";
import { useStore } from "zustand";
import { NodeTelemetryDocument, type NodeTelemetryQuery } from "../../generated/graphql";
import { liveActivityStore } from "../../live-activity";
import { packetGraphQL } from "../../receptions/packet-data";
import { observationRange, type Period } from "../observation-period";

export type TelemetrySeries = NonNullable<
    NodeTelemetryQuery["meshNodeTelemetry"]
>["series"][number];
export type TelemetryStats = TelemetrySeries["summary"];

export function useNodeTelemetry(nodeId: string, period: Period) {
    const paused = useStore(liveActivityStore, (state) => state.activityPaused);
    return useQuery({
        queryKey: ["node-telemetry", nodeId, period],
        queryFn: async ({ signal }) => {
            const { meshNodeTelemetry } = await packetGraphQL().request({
                document: NodeTelemetryDocument,
                variables: { nodeId, ...observationRange(period) },
                signal,
            });
            if (!meshNodeTelemetry) throw new Error("Missing telemetry response.");
            return meshNodeTelemetry;
        },
        gcTime: 0,
        refetchInterval: paused ? false : 30_000,
        retry: false,
    });
}
