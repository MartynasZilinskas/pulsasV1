import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { NodeActivityDocument, NodeAdvertReceptionsDocument } from "../../generated/graphql";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import { nextPage, packetGraphQL } from "../../receptions/packet-data";

export function useNodeDetails({ id }: MeshNodeRecord) {
    const activity = useQuery({
        queryKey: ["node-activity", id],
        queryFn: async ({ signal }) => {
            const result = await packetGraphQL().request({
                document: NodeActivityDocument,
                variables: { id },
                signal,
            });
            return result.meshNodeActivity;
        },
        retry: false,
    });
    const history = useInfiniteQuery({
        queryKey: ["node-advert-receptions", id],
        initialPageParam: null as string | null,
        queryFn: async ({ pageParam, signal }) => {
            const { meshNodeAdvertReceptions: page } = await packetGraphQL().request({
                document: NodeAdvertReceptionsDocument,
                variables: { id, after: pageParam },
                signal,
            });
            return {
                next: nextPage(page.pageInfo, pageParam),
                rows: page.edges.map(({ node: { packet, region, ...row } }) => ({
                    ...row,
                    regionCode: region?.code ?? null,
                    hops:
                        packet.__typename === "MeshPacket"
                            ? (packet.pathHops?.length ?? null)
                            : null,
                })),
            };
        },
        getNextPageParam: (page) => page.next,
        retry: false,
    });
    return {
        activity: activity.data,
        activityPending: activity.isPending,
        activityError: activity.isError,
        retryActivity: () => void activity.refetch(),
        receptions: history.data?.pages.flatMap((page) => page.rows) ?? [],
        receptionsPending: history.isPending,
        receptionsError: history.isError,
        retryReceptions: () =>
            void (history.isFetchNextPageError ? history.fetchNextPage() : history.refetch()),
        hasMore: history.hasNextPage,
        loadingMore: history.isFetchingNextPage,
        loadMore: () => void history.fetchNextPage(),
    };
}
