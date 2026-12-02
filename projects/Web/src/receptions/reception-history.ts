import { infiniteQueryOptions, queryOptions } from "@tanstack/react-query";
import { ClientError } from "graphql-request";
import type { MeshPacketReceptionFilterInput } from "../generated/graphql.ts";
import type { InvestigationSearch } from "./investigation-search.ts";
import { readPacketHistory } from "./packet-data.ts";

// One timestamp per document; only the timestamp, not history pages, skips garbage collection.
const cutoff = queryOptions({
    queryKey: ["packet-reception-history-cutoff"],
    queryFn: () => new Date().toISOString(),
    staleTime: "static",
    networkMode: "always",
    gcTime: Infinity,
});

export function receptionHistoryFilter(
    search: InvestigationSearch,
): MeshPacketReceptionFilterInput {
    return {
        arrivedFrom: search.from,
        arrivedTo: search.to,
        observerIds: search.observerIds,
        regionCodes: search.regionCodes,
        packetTypes: search.packetTypes,
    };
}

export function receptionHistoryOptions(filter: MeshPacketReceptionFilterInput) {
    return infiniteQueryOptions({
        queryKey: ["packet-reception-history", filter],
        queryFn: async ({ client, pageParam, signal }) => {
            const arrivedTo = filter.arrivedTo ?? (await client.ensureQueryData(cutoff));
            return readPacketHistory({ ...filter, arrivedTo }, pageParam, signal);
        },
        initialPageParam: null as string | null,
        getNextPageParam: (lastPage) => lastPage.next,
        staleTime: "static",
        retry: false,
        retryOnMount: false,
    });
}

export function isInvalidHistoryCursor(error: unknown) {
    return (
        error instanceof ClientError &&
        error.response.errors?.some(({ extensions }) => extensions?.code === "INVALID_CURSOR")
    );
}
