import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import type { PacketTableRow } from "../../components/packets/packet-table";
import type { PacketTypeCode } from "../../components/packets/packet-type-badge";
import type { HistogramRange } from "../../components/ui/time-histogram";
import {
    useInvestigationSearch,
    validateInvestigationSearch,
} from "../../receptions/investigation-search";
import { packetDisplayRows, packetTimeline } from "../../receptions/live-packet-receptions";
import { liveReceptions } from "../../receptions/live-receptions";
import {
    matchesArrivalRange,
    matchesPacketFilters,
    packetTypes,
    readPacketFilterOptions,
} from "../../receptions/packet-data";
import {
    isInvalidHistoryCursor,
    receptionHistoryFilter,
    receptionHistoryOptions,
} from "../../receptions/reception-history";
import { trafficBuckets, trafficReferenceTime, trafficSeries } from "./packet-traffic-fixtures";

export type TrafficFilterKey = "packetType" | "scope" | "observer" | "region";
export type TrafficFilterGroup = {
    key: TrafficFilterKey;
    label: string;
    disabled?: boolean;
    optionsReady?: boolean;
    options: readonly { value: string; label: string; disabled?: boolean }[];
};
type TrafficFilterValues = Record<TrafficFilterKey, readonly string[]>;
const noMarkers: ReturnType<typeof packetTimeline.getState> = new Map();
const statusLabels = {
    live: "Live reception started at",
    paused: "Live reception paused at",
    resumed: "Live reception resumed at",
    "lost-connection": "Connection lost at",
    "history-gap": "Earlier live receptions not retained",
};
const typeOptions = [
    ...Object.entries(packetTypes).map(([value, [, label]]) => ({ value, label })),
    { value: "unavailable", label: "Unavailable", disabled: true },
];

export function usePacketTraffic() {
    const { search, updateSearch } = useInvestigationSearch();
    const [referenceTime, setReferenceTime] = useState(() => new Date().toISOString());
    const { from, to, observerIds, regionCodes, packetTypes: types } = search;
    const range = useMemo(() => (from && to ? { from, to } : null), [from, to]);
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
    const bounded = range !== null;
    useEffect(() => {
        const timer = window.setInterval(() => setReferenceTime(new Date().toISOString()), 1000);
        return () => window.clearInterval(timer);
    }, []);

    const filter = useMemo(
        () => receptionHistoryFilter({ from, to, observerIds, regionCodes, packetTypes: types }),
        [from, to, observerIds, regionCodes, types],
    );
    const history = useInfiniteQuery(receptionHistoryOptions(filter));
    const invalidCursor = isInvalidHistoryCursor(history.error);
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

    const live = useStore(liveReceptions);
    const markers = useStore(packetTimeline);
    const historicalRows = useMemo(
        () => history.data?.pages.flatMap((page) => page.rows) ?? [],
        [history.data],
    );
    const display = useMemo(
        () =>
            packetDisplayRows(
                historicalRows,
                bounded ? [] : live.receptions,
                bounded ? noMarkers : markers,
                !bounded && live.evicted,
                (row) => matchesPacketFilters(row, filter),
            ),
        [historicalRows, live, markers, bounded, filter],
    );

    return {
        ...display,
        buckets: trafficBuckets,
        series: trafficSeries,
        histogramReferenceTime: trafficReferenceTime,
        referenceTime,
        range,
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
            Number(bounded) +
            Object.values(filterValues).filter((values) => values.length > 0).length,
        matchesReception: (row: PacketTableRow) =>
            historicalRows.some(({ id }) => id === row.id) ||
            (matchesPacketFilters(row, filter) &&
                (!range || matchesArrivalRange(row.arrivedAt, range.from, range.to))),
        searchUnavailable: true,
        hashQuery: "",
        setHashQuery: () => {},
        paginationKey: history.data?.pages.length ?? 0,
        hasMore: history.hasNextPage,
        isLoading: history.isPending || history.isRefetching,
        isLoadingMore: history.isFetchingNextPage,
        error:
            history.error && !history.isFetching
                ? invalidCursor
                    ? "Reception history has expired. Retry to reload it."
                    : "Reception history could not be loaded."
                : undefined,
        retry: () => {
            if (history.isFetching) return;
            if (history.isFetchNextPageError && !invalidCursor)
                void history.fetchNextPage({ cancelRefetch: false });
            else void history.refetch({ cancelRefetch: false });
        },
        loadMore: () => {
            if (!history.isFetching && !history.error)
                void history.fetchNextPage({ cancelRefetch: false });
        },
        resetKey: JSON.stringify(filter),
        historyReady: history.data !== undefined,
        statusLabels,
    };
}
