import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { readPacketFilterOptions } from "./packet-data";

export function usePacketFilterOptions(enabled: boolean) {
    return useQuery({
        queryKey: ["packet-reception-filter-options"],
        enabled,
        queryFn: ({ signal }) => readPacketFilterOptions(signal),
        staleTime: 0,
        refetchOnWindowFocus: false,
        refetchOnReconnect: false,
        retry: false,
    });
}

export function useObserverLabels(enabled: boolean) {
    const { data } = usePacketFilterOptions(enabled);
    return useMemo(
        () => new Map(data?.observers.map(({ value, label }) => [value, label])),
        [data],
    );
}
