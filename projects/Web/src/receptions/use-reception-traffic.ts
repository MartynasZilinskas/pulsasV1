import { useInfiniteQuery } from "@tanstack/react-query";
import { useLocation } from "@tanstack/react-router";
import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import type { PacketTableRow } from "../components/packets/packet-table";
import { useInvestigationSearch } from "./investigation-search";
import { packetDisplayRows, packetTimeline } from "./live-packet-receptions";
import { liveReceptions } from "./live-receptions";
import { matchesArrivalRange, matchesPacketFilters } from "./packet-data";
import { parsePacketSearch } from "./packet-search";
import {
    isInvalidHistoryCursor,
    receptionHistoryFilter,
    receptionHistoryOptions,
} from "./reception-history";

const noMarkers: ReturnType<typeof packetTimeline.getState> = new Map();
const statusLabels = {
    live: "Live reception started at",
    paused: "Live reception paused at",
    resumed: "Live reception resumed at",
    "lost-connection": "Connection lost at",
    "history-gap": "Earlier live receptions not retained",
};

export function useReceptionTraffic(enabled = true) {
    const { search } = useInvestigationSearch();
    const submission = useLocation({ select: (location) => location.state.packetSearchSubmission });
    const [referenceTime, setReferenceTime] = useState(() => new Date().toISOString());
    const { from, to, observerIds, regionCodes, packetTypes, packetSearch } = search;
    const term = useMemo(
        () => (packetSearch ? parsePacketSearch(packetSearch) : undefined),
        [packetSearch],
    );
    const range = useMemo(() => (from && to ? { from, to } : null), [from, to]);
    const bounded = range !== null || term !== undefined;
    useEffect(() => {
        const timer = window.setInterval(() => setReferenceTime(new Date().toISOString()), 1000);
        return () => window.clearInterval(timer);
    }, []);

    const filter = useMemo(
        () => receptionHistoryFilter({ from, to, observerIds, regionCodes, packetTypes }),
        [from, to, observerIds, regionCodes, packetTypes],
    );
    const history = useInfiniteQuery({
        ...receptionHistoryOptions(filter, term, submission),
        enabled,
    });
    const invalidCursor = isInvalidHistoryCursor(history.error);
    const live = useStore(liveReceptions, (state) => (enabled ? state : null));
    const markers = useStore(packetTimeline, (state) => (enabled ? state : noMarkers));
    const historicalRows = useMemo(
        () => history.data?.pages.flatMap((page) => page.rows) ?? [],
        [history.data],
    );
    const display = useMemo(
        () =>
            packetDisplayRows(
                historicalRows,
                bounded || !live ? [] : live.receptions,
                bounded ? noMarkers : markers,
                !bounded && !!live?.evicted,
                (row) => matchesPacketFilters(row, filter),
            ),
        [historicalRows, live, markers, bounded, filter],
    );

    return {
        ...display,
        referenceTime,
        range,
        matchesReception: (row: PacketTableRow) =>
            historicalRows.some(({ id }) => id === row.id) ||
            (!term &&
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
        loadMore: () => {
            if (!history.isFetching && !history.error)
                void history.fetchNextPage({ cancelRefetch: false });
        },
        resetKey: JSON.stringify({ filter, term, submission: term ? submission : undefined }),
        historyReady: history.data !== undefined,
        statusLabels,
    };
}
