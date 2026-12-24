import { useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import {
    packetMode,
    showFullGroup,
    type InvestigationSearch,
} from "../../receptions/investigation-search";
import { groupDisplayRows } from "../../receptions/live-packet-receptions";
import {
    groupRow,
    groupSelection,
    liveGroupRows,
    mergePendingHearings,
    readGroupPage,
    reconcileGroups,
    type GroupPageParam,
} from "../../receptions/packet-groups";
import { isInvalidHistoryCursor } from "../../receptions/reception-history";
import { usePacketFeed } from "../../receptions/use-reception-buffer";
import { overviewOptions, useSubmission } from "./use-group-evidence";

type Row = PacketTableRow;
const selectGroup = (group: Parameters<typeof groupRow>[0] | null) =>
    group ? groupRow(group) : null;

export function useGroupHistory(search: InvestigationSearch) {
    const enabled = packetMode(search) === "groups";
    const liveHistory = enabled && !search.from && !search.packetSearch;
    const { from, to, forwarding, observerIds, packetTypes, regionCodes, packetSearch } = search;
    const selection = useMemo(
        () => ({
            ...groupSelection({
                from,
                to,
                forwarding,
                observerIds,
                packetTypes,
                regionCodes,
                packetSearch,
            }),
            includeSummary: true,
        }),
        [from, to, forwarding, observerIds, packetTypes, regionCodes, packetSearch],
    );
    const submission = useSubmission();
    const scope = JSON.stringify([enabled, selection, submission]);
    const [chain, setChain] = useState<{
        scope: string;
        anchor?: string;
        atStartFor?: string;
        entry: number;
    }>({ scope, entry: 0 });
    if (chain.scope !== scope) setChain({ scope, entry: chain.entry + 1 });
    const client = useQueryClient();
    const history = useInfiniteQuery({
        queryKey: ["packet-group-history", scope, chain.entry],
        enabled: enabled && chain.scope === scope,
        initialPageParam: { aroundReceptionId: chain.anchor } as GroupPageParam,
        queryFn: ({ pageParam, signal }) => readGroupPage(selection, pageParam, signal),
        getNextPageParam: (page): GroupPageParam | undefined =>
            page.next ? { after: page.next } : undefined,
        getPreviousPageParam: (page): GroupPageParam | undefined =>
            page.previous ? { before: page.previous } : undefined,
        retry: false,
        staleTime: Infinity,
        gcTime: 0,
    });
    const overview = overviewOptions(
        { id: search.group!, ...selection, scope: showFullGroup(search) ? "FULL" : "MATCHING" },
        submission,
    );
    const detail = useQuery({
        ...overview,
        enabled: enabled && !!search.group,
        refetchOnMount: "always",
        select: selectGroup,
    });
    const loaded = useMemo(
        () => history.data?.pages.flatMap((page) => page.rows) ?? [],
        [history.data],
    );
    const selectedId = search.group ?? search.reception;
    const protectedRows = useRef<ReadonlySet<string>>(new Set());
    const onProtectedRows = useCallback((ids: ReadonlySet<string>) => {
        protectedRows.current = ids;
    }, []);
    const { live, markers } = usePacketFeed(liveHistory);
    // Keep cursor pages immutable. A delivery only changes the bounded presentation;
    // an explicit investigation can replace provisional facts with a server snapshot.
    const incoming = useMemo(
        () =>
            liveGroupRows(
                loaded,
                live?.receptions ?? [],
                selection,
                history.hasPreviousPage,
                history.hasNextPage,
            ),
        [loaded, live, selection, history.hasPreviousPage, history.hasNextPage],
    );
    const [display, setDisplay] = useState<{
        chain: typeof chain;
        incoming: readonly Row[];
        rows: Row[];
        detail?: Row | null;
        inspected: ReadonlyMap<string, Row | null>;
    }>({ chain, incoming, rows: [...incoming], inspected: new Map() });
    let rows = display.rows;
    if (
        display.chain !== chain ||
        display.incoming !== incoming ||
        display.detail !== detail.data
    ) {
        const previous = display.chain === chain ? display.rows : [];
        const inspected = new Map(display.chain === chain ? display.inspected : []);
        if (search.group && detail.data !== undefined) inspected.set(search.group, detail.data);
        rows = reconcileGroups(
            previous,
            incoming,
            new Set([...protectedRows.current, selectedId ?? ""]),
        );
        if (inspected.size) {
            const retained = new Set(rows.map((row) => row.id));
            for (const id of inspected.keys()) if (!retained.has(id)) inspected.delete(id);
            rows = rows.flatMap((row) => {
                const snapshot = inspected.get(row.id);
                if (snapshot === undefined) return row;
                return snapshot ? mergePendingHearings(snapshot, row) : [];
            });
        }
        setDisplay({ chain, incoming, rows, detail: detail.data, inspected });
    }
    const listed = rows.find((row) => row.id === selectedId);
    const selected = search.group
        ? detail.data === null
            ? undefined
            : (detail.data ?? (listed?.group?.provisional ? undefined : listed))
        : listed;
    const candidate = search.group ? selected?.group?.firstReceptionId : search.reception;
    if (
        enabled &&
        history.data &&
        !listed &&
        candidate &&
        selectedId !== chain.atStartFor &&
        candidate !== chain.anchor &&
        chain.scope === scope
    )
        setChain({ scope, entry: chain.entry + 1, anchor: candidate });
    const { hasPreviousPage, fetchPreviousPage, isFetching } = history;
    const preload =
        !!chain.anchor && history.data?.pages.length === 1 && hasPreviousPage && !history.error;
    useEffect(() => {
        if (preload && !isFetching) void fetchPreviousPage({ cancelRefetch: false });
    }, [preload, fetchPreviousPage, isFetching]);
    const error =
        history.error && !isFetching && !history.isRefetchError
            ? "Packet groups could not be loaded."
            : undefined;
    const displayRows = useMemo(
        () => (markers && live ? groupDisplayRows(rows, live.receptions, markers) : rows),
        [rows, markers, live],
    );
    return {
        selected,
        detail,
        refreshError: !!(detail.isError && selected),
        retryRefresh: () => {
            if (detail.isError)
                void client.invalidateQueries({ queryKey: ["packet-groups", search.group] });
        },
        traffic: {
            onProtectedRows,
            rows: displayRows,
            resetKey: `groups:${scope}:${chain.entry}`,
            loadedReceptions: rows.length,
            historyReady: !!history.data,
            paginationKey: history.data?.pages.length ?? 0,
            matchesReception: (row: Row) => rows.some((other) => other.id === row.id),
            hasMore: history.hasNextPage,
            isLoading: history.isPending,
            isLoadingMore: history.isFetchingNextPage,
            isLoadingNewer: preload || history.isFetchingPreviousPage,
            anchorState: chain.anchor ? ("ready" as const) : undefined,
            onJumpToStart: chain.anchor
                ? () => setChain({ scope, entry: chain.entry + 1, atStartFor: selectedId })
                : undefined,
            loadNewer: hasPreviousPage
                ? () => {
                      if (!isFetching && !error) void fetchPreviousPage({ cancelRefetch: false });
                  }
                : undefined,
            loadMore: history.isRefetching
                ? undefined
                : () => {
                      if (!isFetching && !error)
                          void history.fetchNextPage({ cancelRefetch: false });
                  },
            error,
            retry: () => {
                if (isInvalidHistoryCursor(history.error))
                    setChain({ ...chain, entry: chain.entry + 1 });
                else if (history.isFetchNextPageError) void history.fetchNextPage();
                else if (history.isFetchPreviousPageError) void fetchPreviousPage();
                else void history.refetch();
            },
        },
    };
}
