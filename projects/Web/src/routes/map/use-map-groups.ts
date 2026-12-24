import { useQueries } from "@tanstack/react-query";
import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import { nodeRegistryStore } from "../../nodes/node-registry";
import type { PacketTableRow } from "../../components/packets/packet-table";
import {
    GroupMapAssessmentsDocument,
    GroupMapPageDocument,
    type GroupMapPageQueryVariables,
} from "../../generated/graphql";
import {
    clearGroup,
    packetMode,
    showFullGroup,
    useInvestigationSearch,
} from "../../receptions/investigation-search";
import { nextPage, packetGraphQL, receptionRow } from "../../receptions/packet-data";
import { groupSelection } from "../../receptions/packet-groups";
import { pathBranches } from "../../receptions/path-branches";
import { useReceptionTraffic } from "../../receptions/use-reception-traffic";
import { useReceptionDetail } from "../packets/packet-overview";
import { useGroupHistory } from "../packets/use-group-history";
import { usePages, useSelectedReception } from "../packets/use-group-evidence";
import { usePacketMode, usePacketPresentation } from "../packets/use-packet-mode";
import { usePacketFilters } from "../packets/use-packet-traffic";
import type { LocatedMapAnchor } from "./map-active-panel";
import { groupGeography, type StoredRoute } from "./group-geography";

async function mapPage(variables: GroupMapPageQueryVariables, signal: AbortSignal) {
    const { meshPacketGroupById: group } = await packetGraphQL().request({
        document: GroupMapPageDocument,
        variables,
        signal,
    });
    if (group?.__typename !== "MeshPacketGroup") throw new Error("Packet group unavailable");
    const { edges, pageInfo } = group.evidence.receptions;
    return {
        next: nextPage(pageInfo, variables.after ?? null),
        items: edges.map((edge) => ({ ...edge, id: edge.node.id })),
    };
}

// Query identity is a single immutable assessment. Only cache misses reach this
// transport, where two 15,000-cost assessments fit under the 36,000 budget.
function assessmentReader() {
    type Assessment = { id: string; pathAssessment: StoredRoute };
    type Pending = {
        id: string;
        resolve: (value: Assessment) => void;
        reject: (error: unknown) => void;
    };
    const pending: Pending[] = [];
    async function read(batch: Pending[]) {
        const [first, second] = batch;
        try {
            const result = await packetGraphQL().request({
                document: GroupMapAssessmentsDocument,
                variables: { id: first.id, second: second?.id ?? first.id, pair: !!second },
            });
            for (const request of batch) {
                const item = request === first ? result.first : result.second;
                if (item?.__typename === "MeshPacketReception" && item.id === request.id)
                    request.resolve(item);
                else request.reject(new Error("Missing map reception"));
            }
        } catch (error) {
            for (const request of batch) request.reject(error);
        }
    }
    return (id: string) =>
        new Promise<Assessment>((resolve, reject) => {
            pending.push({ id, resolve, reject });
            if (pending.length === 1)
                queueMicrotask(() => {
                    while (pending.length) void read(pending.splice(0, 2));
                });
        });
}

function useMapEvidence(
    group: PacketTableRow | undefined,
    anchors: ReadonlyMap<string, LocatedMapAnchor>,
) {
    const minimum = useStore(nodeRegistryStore, (state) => state.minimumHopPrefixBytes);
    const { search, updateSearch } = useInvestigationSearch();
    const full = showFullGroup(search);
    const selected = useSelectedReception(group?.id, full);
    const path = selected.data?.pathKey ?? search.path;
    const id = group?.id;
    const variables: GroupMapPageQueryVariables = {
        id: id!,
        ...groupSelection(search),
        scope: full ? "FULL" : "MATCHING",
    };
    const page = usePages(
        ["map", variables],
        (after, signal) => mapPage({ ...variables, after }, signal),
        !!group,
    );
    const scoped = { ...variables, path };
    const specific = !!group && !!path && page.more;
    const extra = usePages(
        ["map-path", scoped],
        (after, signal) => mapPage({ ...scoped, after }, signal),
        specific,
    );
    const rows = useMemo(() => {
        if (!specific) return page.items;
        const byId = new Map([...page.items, ...extra.items].map((item) => [item.id, item]));
        return [...byId.values()];
    }, [page.items, extra.items, specific]);
    const [palette, setPalette] = useState(() => ({ id, branches: pathBranches([]) }));
    const branches = useMemo(
        () =>
            pathBranches(
                rows.map(({ pathKey }) => pathKey),
                palette.id === id ? palette.branches : undefined,
            ),
        [id, rows, palette],
    );
    if (palette.id !== id || palette.branches !== branches) setPalette({ id, branches });
    const [readAssessment] = useState(assessmentReader);
    const routes = useQueries({
        queries: rows.map(({ id }) => ({
            queryKey: ["map-assessment", id],
            enabled: !!group,
            staleTime: Infinity,
            retry: false,
            queryFn: () => readAssessment(id),
        })),
        combine: combineAssessments,
    });
    const geography = useMemo(() => {
        const byId = new Map<string, StoredRoute>(
            routes.items.map((item) => [item.id, item.pathAssessment]),
        );
        return groupGeography(rows, byId, anchors, minimum, path, branches);
    }, [rows, routes.items, anchors, minimum, path, branches]);
    return {
        ...geography,
        inspectedReceptionId:
            search.inspect === "reception" &&
            selected.isSuccess &&
            !selected.isStale &&
            selected.fetchStatus === "idle"
                ? selected.data?.id
                : undefined,
        isolated: !!path,
        showAllPaths: () =>
            updateSearch(
                (current) => ({
                    ...current,
                    path: undefined,
                    reception: undefined,
                    inspect: undefined,
                }),
                { replace: true },
            ),
        loaded: routes.items.length,
        total: (full ? group?.group?.fullReceptionCount : group?.group?.receptionCount) ?? 0,
        more: page.more,
        refreshing: page.refreshing || (specific && extra.refreshing),
        loading: page.loading || (specific && extra.loading) || routes.loading,
        error: page.error || (specific && extra.error) || !!routes.failed.length,
        loadMore: page.loadMore,
        retry: () => {
            if (page.error) page.retry();
            if (specific && extra.error) extra.retry();
            for (const retry of routes.failed) void retry();
        },
    };
}

function combineAssessments(
    results: readonly {
        data?: { id: string; pathAssessment: StoredRoute };
        isFetching: boolean;
        isError: boolean;
        refetch: () => Promise<unknown>;
    }[],
) {
    return {
        items: results.flatMap((result) => (result.data ? [result.data] : [])),
        loading: results.some((result) => result.isFetching),
        failed: results.filter((result) => result.isError).map((result) => result.refetch),
    };
}

export function useMapGroups(anchors: ReadonlyMap<string, LocatedMapAnchor>) {
    const { search, updateSearch } = useInvestigationSearch();
    const mode = packetMode(search);
    const groups = mode === "groups";
    const receptions = useReceptionTraffic(!groups);
    const [filtersOpen, setFiltersOpen] = useState(false);
    const filters = usePacketFilters(receptions.range, filtersOpen);
    const grouped = useGroupHistory(search);
    const group = search.group ? grouped.selected : undefined;
    const evidence = useMapEvidence(group, anchors);
    const receptionId = search.group ? evidence.inspectedReceptionId : search.reception;
    const detail = useReceptionDetail(receptionId);
    const reception =
        detail.data && detail.data.id === receptionId ? receptionRow(detail.data) : undefined;
    const selectedId = search.group ?? search.reception;
    const list = { ...receptions, ...(groups ? grouped.traffic : {}), mode };
    const row: PacketTableRow | undefined =
        list.rows.find(
            (row): row is PacketTableRow => !("status" in row) && row.id === selectedId,
        ) ??
        group ??
        (search.group ? undefined : reception);
    const { previousView: previous } = usePacketPresentation(list, receptions.resetKey, selectedId);
    const { setMode, modeCheck } = usePacketMode(row, grouped.detail);
    useEffect(() => {
        if (groups && !search.group && row?.sharedPayloadId)
            updateSearch((current) => ({ ...current, group: row.sharedPayloadId ?? undefined }), {
                replace: true,
            });
    }, [groups, search.group, row, updateSearch]);
    const active = search.inspect === "reception" ? reception : search.group ? group : row;
    const activeId = search.inspect === "reception" ? search.reception : selectedId;
    return {
        traffic: previous?.list ?? list,
        now: receptions.referenceTime,
        filters: { ...filters, open: filtersOpen, setOpen: setFiltersOpen },
        groups,
        setMode,
        modeCheck,
        switching: !!previous,
        selectedId: previous ? previous.selectedId : selectedId,
        selectedScope: active?.id === activeId ? active?.scope : undefined,
        retryRefresh: groups && grouped.refreshError ? grouped.retryRefresh : undefined,
        refreshing: grouped.detail.isRefetching,
        activate: (next: PacketTableRow, replace = false) => {
            if (previous || next.id === selectedId) return;
            updateSearch(
                (current) => ({
                    ...current,
                    ...clearGroup,
                    node: undefined,
                    packetMode: mode,
                    group: next.group?.id,
                    reception: next.group ? undefined : next.id,
                }),
                { replace },
            );
        },
        group,
        groupPending: grouped.detail.isPending,
        groupError: grouped.detail.isError,
        retryGroup: () => {
            void grouped.detail.refetch();
        },
        evidence,
    };
}
