import { queryOptions, useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { createContext, use, useEffect, useEffectEvent, useMemo } from "react";
import { useLocation } from "@tanstack/react-router";
import { useStore } from "zustand";
import { nodeRegistryStore } from "../../nodes/node-registry";
import type { PacketTableRow } from "../../components/packets/packet-table";
import {
    GroupPathsDocument,
    GroupOverviewDocument,
    GroupRegionsDocument,
    GroupReceptionsDocument,
    type GroupFieldsFragment,
    type GroupPathsQueryVariables,
    type GroupOverviewQueryVariables,
    type GroupReceptionsQueryVariables,
    type PathPageFragment,
} from "../../generated/graphql";
import { showFullGroup, useInvestigationSearch } from "../../receptions/investigation-search";
import {
    advertSignatureWarnings,
    messageBody,
    nextPage,
    packetGraphQL,
    receptionObserver,
} from "../../receptions/packet-data";
import { groupSelection } from "../../receptions/packet-groups";
import { pathPrefixBytes } from "../../receptions/path-prefix";

function evidence<T>(
    node:
        | { __typename: "MeshPacketGroup"; evidence: T }
        | { __typename: "MeshPacketGroupNotFoundError" }
        | null,
) {
    if (node?.__typename !== "MeshPacketGroup") throw new Error("Packet group unavailable");
    return node.evidence;
}

async function readReceptions(variables: GroupReceptionsQueryVariables, signal: AbortSignal) {
    const result = await packetGraphQL().request({
        document: GroupReceptionsDocument,
        variables,
        signal,
    });
    if (
        variables.reception &&
        result.meshPacketGroupById?.__typename === "MeshPacketGroupNotFoundError"
    )
        return { next: null, items: [] };
    const { edges, pageInfo } = evidence(result.meshPacketGroupById).receptions;
    return {
        next: nextPage(pageInfo, variables.after ?? null),
        items: edges.map(({ node, observerPathReceptionCount, ...edge }) => ({
            ...edge,
            id: node.id,
            arrivedAt: node.arrivedAt,
            ...receptionObserver(node.observer),
            region: node.region?.code ?? "Unavailable",
            rssi: node.rssi,
            snr: node.snr,
            code: node.packet.displayAlias ?? node.packet.shortHash,
            observerPathReceptionCount:
                observerPathReceptionCount == null ? null : Number(observerPathReceptionCount),
        })),
    };
}

async function readPaths(variables: GroupPathsQueryVariables, signal: AbortSignal) {
    const result = await packetGraphQL().request({
        document: GroupPathsDocument,
        variables,
        signal,
    });
    return pathPage(evidence(result.meshPacketGroupById).paths, variables.after ?? null);
}

function pathPage({ edges, pageInfo }: PathPageFragment, after: string | null) {
    const kinds = {
        FLOOD_HISTORY: "flood",
        DIRECT_REMAINING_ROUTE: "direct",
        TRACE_PROGRESS: "trace",
    } as const;
    return {
        next: nextPage(pageInfo, after),
        items: edges.map(({ node: { key, path, receptionCount, possibleRepeatCount } }) => ({
            key,
            kind: path ? kinds[path.kind] : ("unknown" as const),
            width: path ? pathPrefixBytes[path.prefixWidth] : null,
            prefixes: path?.prefixes ?? [],
            progressLength: path?.progressLength ?? null,
            receptionCount: Number(receptionCount),
            possibleRepeatCount: Number(possibleRepeatCount),
        })),
    };
}

export function useSubmission() {
    return useLocation({ select: (location) => location.state.packetSearchSubmission });
}

export function overviewOptions(variables: GroupOverviewQueryVariables, submission?: string) {
    return queryOptions({
        queryKey: ["packet-groups", variables.id, submission, "overview", variables],
        gcTime: 0,
        staleTime: Infinity,
        retry: false,
        queryFn: async ({ signal }) => {
            const { meshPacketGroupById: group } = await packetGraphQL().request({
                document: GroupOverviewDocument,
                variables,
                signal,
            });
            if (!group) throw new Error("Missing group response");
            return group.__typename === "MeshPacketGroup" ? group : null;
        },
    });
}

export function usePages<T extends { id: string } | { key: string } | { code: string }>(
    key: readonly [string, { id: string | number }],
    read: (
        after: string | null,
        signal: AbortSignal,
    ) => Promise<{ next: string | null; items: T[] }>,
    enabled = true,
) {
    const query = useInfiniteQuery({
        queryKey: ["packet-groups", key[1].id, useSubmission(), ...key],
        enabled,
        initialPageParam: null as string | null,
        queryFn: ({ pageParam, signal }) => read(pageParam, signal),
        getNextPageParam: (page) => page.next,
        retry: false,
    });
    const items = useMemo(() => {
        const byId = new Map<string, T>();
        for (const page of query.data?.pages ?? [])
            for (const item of page.items)
                byId.set("id" in item ? item.id : "key" in item ? item.key : item.code, item);
        return [...byId.values()];
    }, [query.data]);
    const loadMore = () => {
        void query.fetchNextPage({ cancelRefetch: false });
    };
    return {
        items,
        nextCursor: query.data?.pages.at(-1)?.next,
        lastPageAfter: query.data?.pageParams.at(-1),
        more: query.hasNextPage,
        loading: enabled && (query.isPending || query.isFetchingNextPage),
        refreshing: enabled && query.isRefetching,
        error: query.isError,
        nextPageFailed: query.isFetchNextPageError,
        retry: query.isFetchNextPageError
            ? loadMore
            : () => {
                  void query.refetch();
              },
        loadMore,
    };
}

export function useSelectedReception(id: string | undefined, full: boolean, reception?: string) {
    const { search } = useInvestigationSearch();
    const variables: GroupReceptionsQueryVariables = {
        id: id!,
        ...groupSelection(search),
        scope: full ? "FULL" : "MATCHING",
        reception: reception ?? search.reception,
    };
    return useQuery({
        queryKey: ["packet-groups", id, useSubmission(), "selected-reception", variables],
        enabled: !!id && !!variables.reception,
        queryFn: async ({ signal }) => {
            const page = await readReceptions(variables, signal);
            return page.items.find((item) => item.id === variables.reception) ?? null;
        },
        retry: false,
        staleTime: Infinity,
    });
}

export function usePathPages(id: string | undefined, full: boolean, pathKey: string | undefined) {
    const { search } = useInvestigationSearch();
    const variables: GroupReceptionsQueryVariables = {
        id: id!,
        ...groupSelection(search),
        scope: full ? "FULL" : "MATCHING",
        path: pathKey,
    };
    return usePages(
        ["receptions", variables],
        (after, signal) => readReceptions({ ...variables, after }, signal),
        !!id && !!pathKey,
    );
}

export function useGroupReceptions(id: string, full: boolean, pathKey: string) {
    const page = usePathPages(id, full, pathKey);
    const selected = useSelectedReception(id, full).data;
    const items = useMemo(
        () =>
            selected?.pathKey === pathKey && !page.items.some((item) => item.id === selected.id)
                ? [...page.items, selected]
                : page.items,
        [page.items, selected, pathKey],
    );
    return { ...page, items };
}

export function useExactPath(
    variables: GroupPathsQueryVariables,
    key: string | undefined,
    enabled: boolean,
) {
    return useQuery({
        queryKey: ["packet-groups", variables.id, useSubmission(), "selected-path", variables, key],
        enabled,
        queryFn: async ({ signal }) =>
            (await readPaths({ ...variables, key }, signal)).items[0] ?? null,
        retry: false,
    });
}

export function usePacketSummary(payload: GroupFieldsFragment["payload"], enabled: boolean) {
    const advert = payload?.__typename === "AdvertPayload" ? payload : null;
    const advertKey =
        advert?.signatureStatus === "VERIFIED" ? advert.publicKey?.toLowerCase() : undefined;
    const nodes = useStore(nodeRegistryStore, (state) =>
        enabled && advertKey ? state.nodesById : undefined,
    );
    const advertNodeId = useMemo(() => {
        if (!nodes) return;
        for (const node of nodes.values())
            if (node.hasAcceptedAdvert && node.publicKey.toLowerCase() === advertKey)
                return node.id;
    }, [nodes, advertKey]);
    const message = payload?.__typename === "GroupTextPayload" ? payload.chatMessage : null;
    return {
        advertNodeId,
        advertPublicKey: advert?.publicKey ?? undefined,
        advertSignatureWarning: advert?.signatureStatus
            ? advertSignatureWarnings[advert.signatureStatus]
            : undefined,
        message: message ? { ...message, text: messageBody(message) } : null,
        channelHash: payload?.__typename === "GroupTextPayload" ? payload.channelHash : null,
    };
}

export const MappedPaths = createContext<
    ReadonlyMap<string, { light: string; dark: string }> | undefined
>(undefined);

export function useGroupEvidence(row: PacketTableRow, completeGroup = false) {
    const { search, updateSearch } = useInvestigationSearch();
    const full = completeGroup ? showFullGroup(search) : search.evidence === "all";
    const { id } = row;
    const variables: GroupPathsQueryVariables = {
        id,
        ...groupSelection(search),
        scope: full ? "FULL" : "MATCHING",
    };
    const selected = useSelectedReception(id, full);
    const selectedPath = selected.data?.pathKey ?? search.path;
    const client = useQueryClient();
    const submission = useSubmission();
    const group = row.group!;
    const packetSummary = usePacketSummary(group.payload, true);
    const overview = overviewOptions({ ...variables, includeSummary: true }, submission);
    const initial = async () => evidence(await client.fetchQuery(overview));
    const paths = usePages(["paths", variables], async (after, signal) =>
        after
            ? readPaths({ ...variables, after }, signal)
            : pathPage((await initial()).paths, null),
    );
    const index = paths.items.findIndex((path) => path.key === selectedPath);
    const offPage = !!selectedPath && !!paths.more && index < 0;
    const exact = useExactPath(variables, selectedPath, offPage);
    // Keep the expanded item in its reading position until the exact lookup settles.
    const selection = JSON.stringify([submission, variables, selectedPath]);
    const expanded = useMemo<{ index?: number; path?: (typeof paths.items)[number] }>(
        () => ({}),
        [selection],
    );
    const verified = exact.isSuccess && exact.fetchStatus === "idle";
    const extra = offPage && (verified ? exact.data : (expanded.path ?? exact.data));
    const position = expanded.index ?? paths.items.length;
    const pathItems = useMemo(() => {
        if (!extra) return paths.items;
        const items = paths.items.slice();
        items.splice(position, 0, extra);
        return items;
    }, [paths.items, extra, position]);
    useEffect(() => {
        expanded.index = extra ? position : index < 0 ? undefined : index;
        expanded.path = extra || paths.items[index];
    }, [expanded, position, extra, paths.items, index]);
    const absent =
        !!search.path &&
        !full &&
        !paths.loading &&
        !paths.refreshing &&
        !paths.error &&
        (!search.reception || (selected.isSuccess && !selected.isFetching)) &&
        (!offPage || verified) &&
        index < 0 &&
        !extra;
    const clearPath = useEffectEvent(() => {
        updateSearch(
            (current) => ({
                ...current,
                path: undefined,
                reception: undefined,
                inspect: undefined,
            }),
            { replace: true },
        );
    });
    useEffect(() => {
        if (absent) clearPath();
    }, [absent, id, selectedPath]);
    const regions = usePages(["regions", variables], async (after, signal) => {
        const { edges, pageInfo } = after
            ? evidence(
                  (
                      await packetGraphQL().request({
                          document: GroupRegionsDocument,
                          variables: { ...variables, after },
                          signal,
                      })
                  ).meshPacketGroupById,
              ).regions
            : (await initial()).regions;
        return {
            next: nextPage(pageInfo, after),
            items: edges.map(({ node, receptionCount, ...edge }) => ({
                ...edge,
                code: node.code,
                receptionCount: Number(receptionCount),
            })),
        };
    });
    return {
        ...packetSummary,
        full,
        canChangeScope: !completeGroup || !!search.forwarding,
        summary: full ? { ...group, ...group.full } : group,
        paths: {
            ...paths,
            items: pathItems,
            colors: use(MappedPaths),
            refreshing: paths.refreshing || (offPage && exact.isFetching),
            error: paths.error || selected.isError || (offPage && exact.isError),
            retry: () => {
                if (selected.isError) void selected.refetch();
                if (offPage && exact.isError) void exact.refetch();
                if (paths.error) paths.retry();
            },
        },
        regions,
        selectedPath,
        selectedReception: selected.data?.id,
        selectPath: (path?: string) =>
            updateSearch(
                (current) => ({ ...current, path, reception: undefined, inspect: undefined }),
                {
                    replace: true,
                },
            ),
        setFull: (value: boolean) =>
            updateSearch((current) => ({ ...current, evidence: value ? "all" : undefined }), {
                replace: true,
            }),
    };
}

export function useReopenGroup(group: string | undefined) {
    const client = useQueryClient();
    const submission = useSubmission();
    return () => {
        if (group)
            void client.invalidateQueries(
                { queryKey: ["packet-groups", group, submission] },
                { cancelRefetch: false },
            );
    };
}
