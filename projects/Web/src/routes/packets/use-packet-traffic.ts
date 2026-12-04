import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import type { PacketTypeCode } from "../../components/packets/packet-type-badge";
import type { HistogramRange } from "../../components/ui/time-histogram";
import {
    useInvestigationSearch,
    validateInvestigationSearch,
} from "../../receptions/investigation-search";
import { packetTypes, readPacketFilterOptions } from "../../receptions/packet-data";
import { receptionHistoryFilter } from "../../receptions/reception-history";
import { useReceptionTraffic } from "../../receptions/use-reception-traffic";
import { usePacketHistogram } from "./use-packet-histogram";

export type TrafficFilterKey = "packetType" | "scope" | "observer" | "region";
export type TrafficFilterGroup = {
    key: TrafficFilterKey;
    label: string;
    disabled?: boolean;
    optionsReady?: boolean;
    options: readonly { value: string; label: string; disabled?: boolean }[];
};
type TrafficFilterValues = Record<TrafficFilterKey, readonly string[]>;
const typeOptions = [
    ...Object.entries(packetTypes).map(([value, [, label]]) => ({ value, label })),
    { value: "unavailable", label: "Unavailable", disabled: true },
];

export function usePacketTraffic() {
    const traffic = useReceptionTraffic();
    const { search, updateSearch } = useInvestigationSearch();
    const { from, to, observerIds, regionCodes, packetTypes: types } = search;
    const histogramFilter = useMemo(
        () => receptionHistoryFilter({ from, to, observerIds, regionCodes, packetTypes: types }),
        [from, to, observerIds, regionCodes, types],
    );
    const histogram = usePacketHistogram(histogramFilter);
    const filterValues: TrafficFilterValues = useMemo(
        () => ({
            packetType: Object.entries(packetTypes).flatMap(([code, [type]]) =>
                types?.includes(type) ? [code] : [],
            ),
            scope: [],
            observer: observerIds ?? [],
            region: regionCodes ?? [],
        }),
        [observerIds, regionCodes, types],
    );
    const {
        data: options,
        isSuccess,
        isFetching,
    } = useQuery({
        queryKey: ["packet-reception-filter-options"],
        queryFn: ({ signal }) => readPacketFilterOptions(signal),
        staleTime: 0,
        refetchOnWindowFocus: false,
        refetchOnReconnect: false,
        retry: false,
    });
    const optionsReady = isSuccess && !isFetching;
    const filterGroups: readonly TrafficFilterGroup[] = useMemo(
        () => [
            { key: "packetType", label: "Packet type", options: typeOptions },
            { key: "scope", label: "Scope", options: [], disabled: true },
            {
                key: "observer",
                label: "Observer",
                optionsReady,
                options: options?.observers ?? [],
            },
            {
                key: "region",
                label: "Region",
                optionsReady,
                options: options?.regions ?? [],
            },
        ],
        [options, optionsReady],
    );

    return {
        ...traffic,
        ...histogram,
        setRange(next: HistogramRange | null) {
            updateSearch((current) => ({ ...current, from: next?.from, to: next?.to }));
        },
        resetFilters() {
            updateSearch(({ reception, node }) => ({ reception, node }));
        },
        filterValues,
        filterGroups,
        setFilterValues(key: TrafficFilterKey, values: readonly string[]) {
            if (key === "scope") return;
            const edit =
                key === "packetType"
                    ? {
                          packetTypes: values.flatMap((value) =>
                              Object.hasOwn(packetTypes, value)
                                  ? [packetTypes[value as PacketTypeCode][0]]
                                  : [],
                          ),
                      }
                    : { [key === "observer" ? "observerIds" : "regionCodes"]: [...values] };
            try {
                validateInvestigationSearch({ ...search, ...edit });
            } catch {
                return false;
            }
            updateSearch((current) => ({ ...current, ...edit }));
        },
        activeFilterCount:
            Number(traffic.range !== null) +
            Object.values(filterValues).filter((values) => values.length > 0).length,
        searchUnavailable: true,
        hashQuery: "",
        setHashQuery: () => {},
    };
}
