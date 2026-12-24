import { infiniteQueryOptions, queryOptions } from "@tanstack/react-query";
import { ClientError } from "graphql-request";
import type {
    MeshPacketReceptionFilterInput,
    MeshPacketSearchInput,
} from "../generated/graphql.ts";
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
        forwarding: search.forwarding,
        observerIds: search.observerIds,
        regionCodes: search.regionCodes,
        packetTypes: search.packetTypes,
    };
}

export function receptionHistoryOptions(
    filter: MeshPacketReceptionFilterInput,
    search?: MeshPacketSearchInput,
    submission?: string,
) {
    return infiniteQueryOptions({
        queryKey: ["packet-reception-history", filter, search, search ? submission : undefined],
        queryFn: async ({ client, pageParam, signal }) => {
            const arrivedTo =
                pageParam?.arrivedTo ??
                filter.arrivedTo ??
                (search ? new Date().toISOString() : await client.ensureQueryData(cutoff));
            const page = await readPacketHistory(
                { ...filter, arrivedTo },
                pageParam?.cursor ?? null,
                signal,
                search,
            );
            return { ...page, arrivedTo };
        },
        initialPageParam: null as { cursor: string; arrivedTo: string } | null,
        getNextPageParam: (page) =>
            page.next ? { cursor: page.next, arrivedTo: page.arrivedTo } : null,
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
