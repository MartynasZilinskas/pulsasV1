import { useQuery } from "@tanstack/react-query";
import { NodeBridgeDocument } from "../generated/graphql";
import { packetGraphQL } from "../receptions/packet-data";
import type { Period } from "../routes/observation-period";

const periods = { "24h": "DAY", "7d": "WEEK", "30d": "MONTH" } as const;

export function useNodeBridge(nodeId: string, period: Period) {
    return useQuery({
        queryKey: ["node-bridge", nodeId, period],
        queryFn: async ({ signal }) => {
            const { meshNodeBridge: report } = await packetGraphQL().request({
                document: NodeBridgeDocument,
                variables: { nodeId, period: periods[period] },
                signal,
            });
            if (!report) return null;
            const impact = report.impact;
            return {
                ...report,
                impact: impact
                    ? {
                          score: impact.score,
                          lostPairs: Number(impact.lostPairs),
                          detourPairs: Number(impact.detourPairs),
                      }
                    : null,
            };
        },
        refetchInterval: (query) => (query.state.data === null ? 2000 : 60_000),
        gcTime: 0,
        retry: false,
    });
}
