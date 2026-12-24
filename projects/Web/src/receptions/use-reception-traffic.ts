import { useInfiniteQuery } from "@tanstack/react-query";
import { useLocation } from "@tanstack/react-router";
import { startTransition, useCallback, useEffect, useMemo, useState } from "react";
import type { PacketTableRow } from "../components/packets/packet-table";
import { useInvestigationSearch } from "./investigation-search";
import { packetDisplayRows, packetTimeline } from "./live-packet-receptions";
import { matchesArrivalRange, matchesPacketFilters } from "./packet-data";
import { parsePacketSearch } from "./packet-search";
import {
    isInvalidHistoryCursor,
    receptionHistoryFilter,
    receptionHistoryOptions,
} from "./reception-history";
import { usePacketFeed } from "./use-reception-buffer";

const noMarkers: ReturnType<typeof packetTimeline.getState> = new Map();
const statusLabels = {
    live: "Live reception started at",
    "lost-connection": "Connection lost at",
    "history-gap": "Earlier live receptions not retained",
};

export function useReceptionTime() {
    const [referenceTime, setReferenceTime] = useState(() => new Date().toISOString());
    useEffect(() => {
        const timer = window.setInterval(() => {
            startTransition(() => setReferenceTime(new Date().toISOString()));
        }, 1000);
        return () => window.clearInterval(timer);
    }, []);
    return referenceTime;
}

export function useReceptionTraffic(enabled = true) {
    const { search } = useInvestigationSearch();
    const submission = useLocation({ select: (location) => location.state.packetSearchSubmission });
    const referenceTime = useReceptionTime();
    const { from, to, forwarding, observerIds, regionCodes, packetTypes, packetSearch } = search;
    const term = useMemo(
        () => (packetSearch ? parsePacketSearch(packetSearch) : undefined),
        [packetSearch],
    );
    const range = useMemo(() => (from && to ? { from, to } : null), [from, to]);
    const bounded = range !== null || term !== undefined;
    const filter = useMemo(
        () =>
            receptionHistoryFilter({ from, to, forwarding, observerIds, regionCodes, packetTypes }),
        [from, to, forwarding, observerIds, regionCodes, packetTypes],
    );
    const history = useInfiniteQuery({
        ...receptionHistoryOptions(filter, term, submission),
        enabled,
    });
    const invalidCursor = isInvalidHistoryCursor(history.error);
    const { fetchNextPage, isFetching, error } = history;
    const loadMore = useCallback(() => {
        if (!isFetching && !error) void fetchNextPage({ cancelRefetch: false });
    }, [isFetching, error, fetchNextPage]);
    const { live, markers } = usePacketFeed(enabled && !bounded);
    const historicalRows = useMemo(
        () => history.data?.pages.flatMap((page) => page.rows) ?? [],
        [history.data],
    );
    const display = useMemo(
        () =>
            packetDisplayRows(
                historicalRows,
                live?.receptions ?? [],
                markers ?? noMarkers,
                !!live?.evicted,
                (row) => matchesPacketFilters(row, filter),
            ),
        [historicalRows, live, markers, filter],
    );

    return {
        ...display,
        filter,
        referenceTime,
        range,
        matchesReception: (row: PacketTableRow) =>
            historicalRows.some(({ id }) => id === row.id) ||
            (!term &&
                !forwarding &&
                matchesPacketFilters(row, filter) &&
                (!range || matchesArrivalRange(row.arrivedAt, range.from, range.to))),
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
        loadMore,
        resetKey: JSON.stringify({ filter, term, submission: term ? submission : undefined }),
        historyReady: history.data !== undefined,
        statusLabels,
    };
}
