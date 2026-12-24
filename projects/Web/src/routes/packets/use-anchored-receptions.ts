import { useInfiniteQuery } from "@tanstack/react-query";
import { useCallback, useEffect, useId, useMemo, useState } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { isInvalidHistoryCursor, receptionHistoryFilter } from "../../receptions/reception-history";
import { readReceptionPage } from "../../receptions/packet-data";
import { parsePacketSearch } from "../../receptions/packet-search";
import { packetMode, type InvestigationSearch } from "../../receptions/investigation-search";
import { useReceptionDetail } from "./packet-overview";
import type { usePacketTraffic } from "./use-packet-traffic";

type Continuation = { arrivedTo: string; cursor: string; direction: "newer" | "older" };

export function useAnchoredReceptions(
    traffic: ReturnType<typeof usePacketTraffic>,
    search: InvestigationSearch,
    navigation: number,
) {
    const instance = useId();
    const [chain, setChain] = useState<{
        id?: string;
        selected?: string;
        scope: string;
        entry: number;
        enteredAt: string;
        navigation: number;
    }>(() => ({
        scope: traffic.resetKey,
        entry: 0,
        enteredAt: new Date().toISOString(),
        navigation,
    }));
    const filter = receptionHistoryFilter(search);
    const reception = packetMode(search) === "groups" ? undefined : search.reception;
    const detail = useReceptionDetail(
        chain.id,
        !filter.arrivedTo && chain.scope === traffic.resetKey,
    );
    const key = ["packets-anchored-receptions", instance, chain.entry, chain.scope, chain.id];
    const anchored = useInfiniteQuery({
        queryKey: key,
        enabled:
            Boolean(chain.id) &&
            chain.scope === traffic.resetKey &&
            (Boolean(filter.arrivedTo) || detail.isSuccess),
        initialPageParam: null as Continuation | null,
        queryFn: async ({ pageParam, signal }) => {
            let arrivedTo = pageParam?.arrivedTo ?? filter.arrivedTo ?? chain.enteredAt;
            if (!pageParam && !filter.arrivedTo && detail.data) {
                const arrival = Date.parse(detail.data.arrivedAt);
                // The next whole millisecond is strictly above even a sub-millisecond anchor.
                if (arrival >= Date.parse(arrivedTo))
                    arrivedTo = new Date(arrival + 1).toISOString();
            }
            const page = await readReceptionPage(
                { ...filter, arrivedTo },
                !pageParam
                    ? { aroundReceptionId: chain.id }
                    : pageParam.direction === "newer"
                      ? { before: pageParam.cursor }
                      : { after: pageParam.cursor },
                signal,
                search.packetSearch ? parsePacketSearch(search.packetSearch) : undefined,
            );
            return { ...page, arrivedTo };
        },
        getNextPageParam: (page): Continuation | null =>
            page.next ? { arrivedTo: page.arrivedTo, cursor: page.next, direction: "older" } : null,
        getPreviousPageParam: (page): Continuation | null =>
            page.previous
                ? { arrivedTo: page.arrivedTo, cursor: page.previous, direction: "newer" }
                : null,
        staleTime: "static",
        retry: false,
    });
    const rows = useMemo(
        () => anchored.data?.pages.flatMap((page) => page.rows) ?? [],
        [anchored.data],
    );

    const sameScope = chain.scope === traffic.resetKey;
    const anchorMiss = Boolean(anchored.data && !rows.some((row) => row.id === chain.id));
    const { fetchPreviousPage, hasPreviousPage, isFetching } = anchored;
    const canLoadNewer = Boolean(chain.id && sameScope && !anchorMiss && hasPreviousPage);
    const loadNewer = useCallback(() => {
        if (canLoadNewer && !isFetching && !anchored.error)
            void fetchPreviousPage({ cancelRefetch: false });
    }, [canLoadNewer, isFetching, anchored.error, fetchPreviousPage]);
    const startsAtAnchor = anchored.data?.pageParams[0] === null;
    useEffect(() => {
        // After the first prepend, the leading page has a cursor instead of the anchor parameter.
        if (startsAtAnchor) loadNewer();
    }, [startsAtAnchor, loadNewer]);

    if (chain.selected !== reception || chain.navigation !== navigation || !sameScope) {
        const inChain =
            sameScope &&
            reception &&
            (chain.id === reception || (!anchorMiss && rows.some(({ id }) => id === reception)));
        const normal = traffic.rows.some((row) => !("status" in row) && row.id === reception);
        const filterEdit =
            !sameScope && chain.selected === reception && chain.navigation === navigation;
        // Do not jump on live eviction or on an ordinary filter edit of the same selection.
        if (
            !reception ||
            inChain ||
            normal ||
            traffic.historyReady ||
            traffic.error ||
            (filterEdit && !chain.id)
        ) {
            const id = inChain
                ? chain.id
                : normal || (filterEdit && !chain.id)
                  ? undefined
                  : reception;
            const sameChain = id === chain.id && sameScope;
            setChain({
                id,
                selected: reception,
                scope: traffic.resetKey,
                entry: sameChain ? chain.entry : chain.entry + 1,
                enteredAt:
                    sameChain || !id || filter.arrivedTo
                        ? chain.enteredAt
                        : new Date().toISOString(),
                navigation,
            });
        }
    }
    if (!chain.id || !sameScope) return traffic;
    if (anchorMiss) return { ...traffic, anchorState: "miss" as const };

    const error = anchored.error && !anchored.isFetching ? anchored.error : undefined;
    const detailFailed = !filter.arrivedTo && !anchored.data && detail.isError;
    const retry = () => {
        if (anchored.isFetching) return;
        if (detailFailed) void detail.refetch();
        else if (isInvalidHistoryCursor(error))
            setChain((current) => ({ ...current, id: reception, entry: current.entry + 1 }));
        else if (anchored.isFetchPreviousPageError)
            void anchored.fetchPreviousPage({ cancelRefetch: false });
        else if (anchored.isFetchNextPageError)
            void anchored.fetchNextPage({ cancelRefetch: false });
        else void anchored.refetch({ cancelRefetch: false });
    };
    const historyError =
        error || detailFailed ? "Reception history could not be loaded." : undefined;
    if (!anchored.data) {
        // A probe that misses must leave the ordinary viewport and its focused row in place.
        return {
            ...traffic,
            anchorState: "probing" as const,
            ...(historyError && { error: historyError, retry }),
        };
    }
    return {
        ...traffic,
        rows,
        matchesReception: (row: PacketTableRow) =>
            rows.some(({ id }) => id === row.id) || traffic.matchesReception(row),
        loadedReceptions: rows.length,
        anchorState: "ready" as const,
        onJumpToStart: () => setChain({ ...chain, id: undefined }),
        resetKey: `${traffic.resetKey}/${chain.entry}`,
        historyReady: true,
        paginationKey: anchored.data.pages.length,
        hasMore: anchored.hasNextPage,
        isLoadingMore: anchored.isFetchingNextPage,
        isLoadingNewer: anchored.isFetchingPreviousPage,
        isLoading: false,
        error: historyError,
        retry,
        loadMore: () => {
            if (!anchored.isFetching && !error)
                void anchored.fetchNextPage({ cancelRefetch: false });
        },
        loadNewer: canLoadNewer ? loadNewer : undefined,
    };
}
