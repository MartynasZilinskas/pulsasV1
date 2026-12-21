import { useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import type { LiveReceptionFragment } from "../../generated/graphql";
import { liveActivityStore } from "../../live-activity";
import { packetMode, type InvestigationSearch } from "../../receptions/investigation-search";
import { liveReceptions } from "../../receptions/live-receptions";
import { matchesPacketFilters, receptionRow } from "../../receptions/packet-data";
import {
    applyHearing,
    groupRow,
    groupSelection,
    newerGroup,
    readGroups,
    readGroupPage,
    reconcileGroups,
    type GroupPageParam,
    type GroupSelection,
} from "../../receptions/packet-groups";
import { isInvalidHistoryCursor } from "../../receptions/reception-history";
import { overviewOptions, usePacketSummaryEnabled, useSubmission } from "./use-group-evidence";

type Row = PacketTableRow;
type Page = Awaited<ReturnType<typeof readGroupPage>>;

// Insert a late arrival on the correct side of the loaded cursor boundaries.
// The original cursors remain valid: the added row is inside that interval.
function insertGroup(pages: Page[], row: Row): Page[] | null {
    const first = pages[0],
        last = pages.at(-1)!;
    if (first.previous && (!first.rows.length || newerGroup(row, first.rows[0]))) return pages;
    if (last.next && (!last.rows.length || newerGroup(last.rows.at(-1)!, row))) return pages;
    for (const [i, page] of pages.entries()) {
        const index = page.rows.findIndex((other) => newerGroup(row, other));
        if (index === -1 && page !== last) continue;
        // Rebase cursor boundaries rather than growing a page indefinitely.
        if (page.rows.length >= 64) return null;
        const rows = page.rows.slice();
        rows.splice(index === -1 ? rows.length : index, 0, row);
        const result = pages.slice();
        result[i] = { ...page, rows };
        return result;
    }
    return pages;
}

function applyBatch(pages: Page[], updates: Map<string, Row | null>, existing: Set<string>) {
    let next = pages.map((page) => ({
        ...page,
        rows: page.rows.flatMap((row) => (updates.has(row.id) ? (updates.get(row.id) ?? []) : row)),
    }));
    for (const row of updates.values()) {
        if (!row || existing.has(row.id)) continue;
        const inserted = insertGroup(next, row);
        if (!inserted) return null;
        next = inserted;
    }
    return next;
}

async function readChanges(
    selection: GroupSelection,
    ids: Set<string>,
    existing: Set<string>,
    readHead: boolean,
    stale: () => boolean,
    signal: AbortSignal,
) {
    const updates = new Map<string, Row | null>();
    if (readHead) {
        const newest = await readGroupPage(selection, {}, signal);
        for (const row of newest.rows) if (!existing.has(row.id)) updates.set(row.id, row);
        if (updates.size && updates.size === newest.rows.length && newest.next) return null;
    }
    const requested = [...ids].filter((id) => !updates.has(id));
    for (let i = 0; i < requested.length; i += 32) {
        if (stale()) return;
        const batch = requested.slice(i, i + 32);
        for (const id of batch) updates.set(id, null);
        for (const row of await readGroups(batch, selection, signal)) updates.set(row.id, row);
    }
    return updates;
}

function pendingChanges() {
    return {
        dirty: new Set<string>(),
        unknown: new Set<string>(),
        checkSearch: false,
        reload: false,
        reconnect: false,
        inspector: new Set<string>(),
        inFlight: new Set<string>(),
    };
}

export function useGroupHistory(search: InvestigationSearch) {
    const enabled = packetMode(search) === "groups";
    const liveHistory = enabled && !search.from;
    const selection = { ...groupSelection(search), includeSummary: usePacketSummaryEnabled() };
    const submission = useSubmission();
    const scope = JSON.stringify([enabled, selection, submission]);
    const [chain, setChain] = useState<{ scope: string; anchor?: string; entry: number }>({
        scope,
        entry: 0,
    });
    if (chain.scope !== scope) setChain({ scope, entry: chain.entry + 1 });
    const client = useQueryClient();
    const queryKey = ["packet-group-history", scope, chain.entry];
    const history = useInfiniteQuery({
        queryKey,
        enabled: enabled && chain.scope === scope,
        initialPageParam: { aroundReceptionId: chain.anchor } as GroupPageParam,
        queryFn: ({ pageParam, signal }) => readGroupPage(selection, pageParam, signal),
        getNextPageParam: (page): GroupPageParam | undefined =>
            page.next ? { after: page.next } : undefined,
        getPreviousPageParam: (page): GroupPageParam | undefined =>
            page.previous ? { before: page.previous } : undefined,
        retry: false,
        staleTime: Infinity,
        // Distinguish a fresh read (even with equal facts) from appended pages.
        structuralSharing: false,
        gcTime: 0,
    });
    const loaded = useMemo(
        () => history.data?.pages.flatMap((page) => page.rows) ?? [],
        [history.data],
    );
    const protectedRows = useRef<ReadonlySet<string>>(new Set());
    const selectedId = search.group ?? search.reception;
    const [display, setDisplay] = useState({ chain, loaded, rows: loaded });
    const onProtectedRows = useCallback(
        (ids: ReadonlySet<string>) => {
            protectedRows.current = ids;
            if (!ids.size) return;
            setDisplay((current) => {
                if (current.rows.length <= current.loaded.length + 32) return current;
                const rows = reconcileGroups(
                    current.rows,
                    current.loaded,
                    new Set([...ids, selectedId ?? ""]),
                );
                const kept = new Set(rows.map((r) => r.id));
                return rows.length === current.rows.length
                    ? current
                    : { ...current, rows: current.rows.filter((row) => kept.has(row.id)) };
            });
        },
        [selectedId],
    );
    const pending = useMemo(pendingChanges, [chain]);
    let rows = display.rows;
    if (display.chain !== chain || display.loaded !== loaded) {
        // Pagination reuses existing pages. Preserve live corrections on those rows,
        // but let genuinely refreshed history replace the presentation.
        const previous = display.chain === chain ? display.rows : [];
        const unchanged = new Set(display.loaded);
        const facts = new Map(previous.map((row) => [row.id, row]));
        const incoming = loaded.map((row) => {
            const previousRow = facts.get(row.id);
            return previousRow && (unchanged.has(row) || pending.dirty.has(row.id))
                ? previousRow
                : row;
        });
        rows = reconcileGroups(
            previous,
            incoming,
            new Set([...protectedRows.current, selectedId ?? ""]),
        );
        setDisplay({ chain, loaded, rows });
    }
    const overview = overviewOptions(
        { id: search.group!, ...selection, scope: search.evidence === "all" ? "FULL" : "MATCHING" },
        submission,
    );
    const detail = useQuery({
        ...overview,
        enabled: enabled && !!search.group,
        refetchOnMount: "always",
        select: (group) => (group ? groupRow(group) : null),
    });
    const publish = useCallback(
        (updates: ReadonlyMap<string, Row | null>) => {
            setDisplay((current) => {
                if (current.chain !== chain) return current;
                return {
                    ...current,
                    rows: current.rows.flatMap((row) =>
                        updates.has(row.id) ? (updates.get(row.id) ?? []) : row,
                    ),
                };
            });
        },
        [chain],
    );
    const listed = rows.find((row) => row.id === selectedId);
    const selected =
        search.group && detail.data === null ? undefined : (listed ?? detail.data ?? undefined);
    const listedInHistory = loaded.some((row) => row.id === selectedId);
    useEffect(() => {
        if (
            search.group &&
            detail.isSuccess &&
            !detail.isFetching &&
            !pending.inspector.has(search.group)
        ) {
            publish(new Map([[search.group, detail.data]]));
            pending.dirty.delete(search.group);
            // An older batch must not overwrite this correction even if the group closes.
            pending.inFlight.delete(search.group);
        }
    }, [
        search.group,
        detail.data,
        detail.dataUpdatedAt,
        detail.isSuccess,
        detail.isFetching,
        listedInHistory,
        publish,
        pending,
    ]);

    const [failed, setFailed] = useState(false);
    const retry = useRef(() => {});
    const currentGroup = useEffectEvent(() => search.group);
    const receive = useEffectEvent((event: LiveReceptionFragment) => {
        const id = event.sharedPayloadId;
        if (!id) {
            // Standalone rows use the live fragment verbatim. Packet search only
            // matches decoded packets, never standalone decode failures.
            if (!liveHistory || selection.search || pending.reload) return false;
            const row = receptionRow(event);
            if (!matchesPacketFilters(row, selection.filter)) return false;
            const snapshot = client.getQueryData<typeof history.data>(queryKey);
            if (snapshot && !client.isFetching({ queryKey })) {
                if (snapshot.pages.some((page) => page.rows.some((item) => item.id === row.id)))
                    return false;
                const pages = insertGroup(snapshot.pages, row);
                if (pages === snapshot.pages) return false;
                if (pages) {
                    client.setQueryData(queryKey, { ...snapshot, pages });
                    return false;
                }
            }
            pending.reload = true;
            return true;
        }
        const inspect =
            id === search.group ||
            !!client
                .getQueryCache()
                .find({ queryKey: ["packet-groups", id, "parent"], type: "active" });
        if (inspect) pending.inspector.add(id);
        if (!liveHistory) return inspect;
        const known = rows.some((row) => row.id === id);
        if (selection.search) {
            // Only a filtered hit can change exact-search precedence. Missing live
            // fields are inconclusive; known groups still need full-count updates.
            const row = receptionRow(event);
            const { observerIds, regionCodes, packetTypes } = selection.filter;
            const eligible = matchesPacketFilters(row, {
                observerIds: row.observerId ? observerIds : undefined,
                regionCodes: row.regionCode ? regionCodes : undefined,
                packetTypes: row.packetType ? packetTypes : undefined,
            });
            if (!eligible && !known) return inspect;
            if (eligible && /^(?:[a-z0-9_-]{8,54}|[a-f0-9]{64})$/i.test(selection.search.term))
                pending.checkSearch = true;
        }
        if (!known) {
            if (pending.checkSearch) return inspect;
            // A whole page of unknown groups can displace the cursor window.
            if (!pending.reload) pending.unknown.add(id);
            if (pending.unknown.size >= 32) pending.reload = true;
            return true;
        }
        pending.dirty.add(id);
        setDisplay((current) => ({
            ...current,
            rows: current.rows.map((row) =>
                row.id === id ? applyHearing(row, event, selection) : row,
            ),
        }));
        return inspect;
    });
    async function reloadHistory(ids: Set<string>, inspect: Set<string>, stopped: () => boolean) {
        const result = await history.refetch({ cancelRefetch: false, throwOnError: true });
        if (stopped() || !result.data) return;
        const refreshed = result.data.pages.flatMap((page) => page.rows);
        const fresh = new Set(refreshed.map((row) => row.id));
        ids.clear();
        if (selection.search) {
            // Only recheck an unrelated inspector when global search precedence
            // may have changed its membership.
            if (
                search.group &&
                !inspect.has(search.group) &&
                search.group === currentGroup() &&
                fresh.has(search.group) !== !!detail.data
            )
                await client.invalidateQueries(
                    { queryKey: ["packet-groups", search.group] },
                    { cancelRefetch: false },
                );
        }
        // A missing row may just have crossed the last loaded cursor. Check retained
        // groups in the same bounded batches, including under global search precedence.
        const retained = reconcileGroups(
            rows,
            refreshed,
            new Set([...protectedRows.current, selectedId ?? ""]),
        );
        for (const row of retained)
            if (row.group && !fresh.has(row.id) && !inspect.has(row.id)) ids.add(row.id);
    }
    const refresh = useEffectEvent(async (periodic: boolean, signal: AbortSignal) => {
        const data = history.data;
        const busy = () =>
            client.isFetching({ queryKey }) || client.getQueryData(queryKey) !== data;
        const stopped = () => signal.aborted || liveActivityStore.getState().activityPaused;
        const reconnect = pending.reconnect;
        const checkSearch = periodic && pending.checkSearch;
        const rebase = liveHistory && (pending.reload || !data);
        const reload = rebase || checkSearch;
        const inspect = new Set(
            [...pending.inspector].filter((id) => id === search.group || !enabled),
        );
        if (search.group && (reconnect || (periodic && pending.dirty.has(search.group))))
            inspect.add(search.group);
        const affected = {
            queryKey: ["packet-groups"],
            predicate: (query: { queryKey: readonly unknown[] }) =>
                reconnect || inspect.has(String(query.queryKey[1])),
        };
        if (client.isFetching(affected) || (liveHistory && busy())) return false;
        const existing = new Set(rows.map((row) => row.id));
        const unknown = pending.unknown;
        pending.unknown = new Set();
        pending.inspector.clear();
        pending.reload = pending.reconnect = false;
        if (reload) pending.checkSearch = false;
        const ids = new Set(unknown);
        if (periodic || reload) {
            for (const id of pending.dirty) if (existing.has(id)) ids.add(id);
            pending.dirty.clear();
        }
        for (const id of inspect) ids.delete(id);
        pending.inFlight = ids;
        const restore = () => {
            pending.reload ||= rebase;
            pending.checkSearch ||= checkSearch;
            for (const id of ids) (unknown.has(id) ? pending.unknown : pending.dirty).add(id);
        };
        try {
            if (reconnect || inspect.size) {
                await client.invalidateQueries(affected, { cancelRefetch: false });
                if (
                    liveHistory &&
                    search.group &&
                    inspect.has(search.group) &&
                    (search.group !== currentGroup() ||
                        client.getQueryState(overview.queryKey)?.status !== "success")
                )
                    pending.dirty.add(search.group);
            }
            if (!liveHistory || (!reload && !ids.size)) return true;
            if (stopped() || busy()) {
                restore();
                return false;
            }
            if (reload) await reloadHistory(ids, inspect, stopped);
            const snapshot = client.getQueryData<typeof data>(queryKey);
            if (!snapshot) return true;
            const stale = () =>
                stopped() ||
                client.isFetching({ queryKey }) > 0 ||
                client.getQueryData(queryKey) !== snapshot;
            const active = currentGroup();
            if (active) ids.delete(active);
            const updates = await readChanges(
                selection,
                ids,
                existing,
                !reload && !snapshot.pages[0].previous && !!unknown.size,
                stale,
                signal,
            );
            if (!updates || stale()) {
                if (updates === null) pending.reload = true;
                restore();
                return false;
            }
            for (const id of updates.keys())
                if (
                    pending.dirty.has(id) ||
                    id === currentGroup() ||
                    (existing.has(id) && !ids.has(id))
                )
                    updates.delete(id);
            if (updates.size) {
                const next = applyBatch(snapshot.pages, updates, existing);
                if (!next) {
                    pending.reload = true;
                    return false;
                }
                client.setQueryData(queryKey, { ...snapshot, pages: next });
                publish(updates);
            }
            if (periodic || reload || (!pending.dirty.size && unknown.size)) setFailed(false);
            return true;
        } catch {
            restore();
            if (!signal.aborted) setFailed(true);
            return true;
        } finally {
            pending.inFlight.clear();
        }
    });
    useEffect(() => {
        setFailed(false);
        const controller = new AbortController();
        let timer: number | undefined;
        let running = false,
            again = false,
            periodic = false;
        let disconnected = liveActivityStore.getState().transportStatus === "disconnected";
        function schedule(delay = 1200) {
            again = true;
            if (
                controller.signal.aborted ||
                running ||
                timer !== undefined ||
                liveActivityStore.getState().activityPaused
            )
                return;
            timer = window.setTimeout(async () => {
                timer = undefined;
                if (liveActivityStore.getState().activityPaused) return;
                const due = periodic;
                running = true;
                again = periodic = false;
                try {
                    if (!(await refresh(due, controller.signal))) {
                        again = true;
                        periodic ||= due;
                    }
                } finally {
                    running = false;
                    if (again) schedule();
                }
            }, delay);
        }
        retry.current = () => {
            periodic = true;
            schedule(0);
        };
        const interval = window.setInterval(() => {
            if (pending.dirty.size || pending.unknown.size || pending.reload || pending.checkSearch)
                retry.current();
        }, 30000);
        const unsubscribe = liveReceptions.subscribe(({ receptions }) => {
            if (
                !liveActivityStore.getState().activityPaused &&
                receptions[0] &&
                receive(receptions[0])
            )
                schedule();
        });
        const activity = liveActivityStore.subscribe((next, previous) => {
            if (next.transportStatus === "disconnected") disconnected = true;
            if (
                (previous.activityPaused && !next.activityPaused) ||
                (next.transportStatus === "connected" && disconnected)
            ) {
                disconnected = false;
                pending.reconnect = true;
                pending.reload = liveHistory;
                schedule();
            }
        });
        return () => {
            controller.abort();
            clearTimeout(timer);
            clearInterval(interval);
            unsubscribe();
            activity();
        };
    }, [pending, liveHistory]);
    const candidate = search.group ? selected?.group?.firstReceptionId : search.reception;
    if (
        enabled &&
        history.data &&
        !listed &&
        candidate &&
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
    return {
        selected,
        detail,
        refreshError: failed || !!(detail.isError && selected),
        retryRefresh: () => {
            if (failed) retry.current();
            if (detail.isError)
                void client.invalidateQueries({ queryKey: ["packet-groups", search.group] });
        },
        traffic: {
            onProtectedRows,
            rows,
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
