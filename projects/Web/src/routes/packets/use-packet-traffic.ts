import {
    infiniteQueryOptions,
    useInfiniteQuery,
    useQuery,
    useQueryClient,
} from "@tanstack/react-query";
import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import type { PacketTableRow } from "../../components/packets/packet-table";
import type { PacketTypeCode } from "../../components/packets/packet-type-badge";
import type { HistogramRange } from "../../components/ui/time-histogram";
import type { MeshPacketReceptionFilterInput } from "../../generated/graphql";
import { liveReceptions } from "../../receptions/live-receptions";
import {
    packetDisplayRows,
    packetTimeline,
    subscribeToLivePacketReceptions,
} from "./live-packet-receptions";
import {
    matchesArrivalRange,
    matchesPacketFilters,
    packetTypes,
    readPacketFilterOptions,
    readPacketHistory,
} from "./packet-data";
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
const emptyFilters: TrafficFilterValues = { packetType: [], scope: [], observer: [], region: [] };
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

function packetHistoryOptions(
    visit: readonly ["packet-reception-history", string],
    filter: MeshPacketReceptionFilterInput,
) {
    return infiniteQueryOptions({
        queryKey: [...visit, filter],
        queryFn: ({ pageParam, signal }) => readPacketHistory(filter, pageParam, signal),
        initialPageParam: null as string | null,
        getNextPageParam: (lastPage) => lastPage.next,
        staleTime: Infinity,
        // Keep previously loaded filter pages for this visit, even after a long pause.
        gcTime: Infinity,
    });
}

export function usePacketTraffic() {
    const queryClient = useQueryClient();
    const [visit] = useState(() => ["packet-reception-history", new Date().toISOString()] as const);
    const historyEnd = visit[1];
    const [referenceTime, setReferenceTime] = useState(historyEnd);
    const [range, setRange] = useState<HistogramRange | null>(null);
    const [filterValues, setFilters] = useState(emptyFilters);
    const bounded = range !== null;
    useEffect(() => {
        if (!bounded) return subscribeToLivePacketReceptions();
    }, [bounded]);
    useEffect(() => {
        const timer = window.setInterval(() => setReferenceTime(new Date().toISOString()), 1000);
        return () => window.clearInterval(timer);
    }, []);

    const filter = useMemo(
        (): MeshPacketReceptionFilterInput => ({
            arrivedFrom: range?.from,
            arrivedTo: range?.to ?? historyEnd,
            observerIds: filterValues.observer,
            regionCodes: filterValues.region,
            packetTypes: filterValues.packetType.map(
                (type) => packetTypes[type as PacketTypeCode][0],
            ),
        }),
        [filterValues, historyEnd, range],
    );
    const historyOptions = packetHistoryOptions(visit, filter);
    const history = useInfiniteQuery(historyOptions);
    useEffect(
        () => () => queryClient.removeQueries({ queryKey: visit, type: "inactive" }),
        [queryClient, visit],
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
        setRange,
        filterValues,
        filterGroups,
        setFilterValues(key: TrafficFilterKey, values: readonly string[]) {
            if (key === "scope") return;
            const supported =
                key === "packetType"
                    ? values.filter((value) => Object.hasOwn(packetTypes, value))
                    : values;
            setFilters((current) => ({ ...current, [key]: [...supported].sort() }));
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
        isLoadingMore: history.isFetchingNextPage,
        loadMore: () => {
            if (!history.isFetching) void history.fetchNextPage({ cancelRefetch: false });
        },
        resetKey: JSON.stringify(filter),
        historyReady: history.data !== undefined,
        statusLabels,
    };
}
