import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import {
    NodeActivityDocument,
    NodeAdvertReceptionsDocument,
    NodeObserverReceptionsDocument,
} from "../../generated/graphql";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import type { ObserverRecord } from "../../nodes/use-node-observers";
import {
    nextPage,
    packetGraphQL,
    packetTypeCode,
    sortableInstant,
} from "../../receptions/packet-data";

export function useNodeDetails(
    { id, actsAsObserver, hasAcceptedAdvert }: MeshNodeRecord,
    liveObserver?: ObserverRecord,
) {
    const observerOnly = actsAsObserver && !hasAcceptedAdvert;
    const activity = useQuery({
        queryKey: ["node-activity", id, actsAsObserver, hasAcceptedAdvert],
        queryFn: async ({ signal }) => {
            return packetGraphQL().request({
                document: NodeActivityDocument,
                variables: { id, includeObserver: actsAsObserver, observerOnly },
                signal,
            });
        },
        retry: false,
    });
    const observer = activity.data?.meshNodeById?.observer;
    const live =
        liveObserver?.id === observer?.id &&
        liveObserver &&
        (!observer?.lastStatusAt ||
            sortableInstant(liveObserver.lastStatusAt ?? "") >=
                sortableInstant(observer.lastStatusAt))
            ? liveObserver
            : undefined;
    const stats = observer?.packetStats;
    const observerId = observerOnly ? (liveObserver?.id ?? observer?.id) : undefined;
    const history = useInfiniteQuery({
        queryKey: ["node-receptions", id, hasAcceptedAdvert, observerId],
        enabled: !observerOnly || !!observerId,
        initialPageParam: null as string | null,
        queryFn: async ({ pageParam, signal }) => {
            if (observerOnly) {
                if (!observerId) throw new Error("Missing observer identity");
                const { meshPacketReceptions: page } = await packetGraphQL().request({
                    document: NodeObserverReceptionsDocument,
                    variables: { id: observerId, after: pageParam },
                    signal,
                });
                return {
                    next: nextPage(page.pageInfo, pageParam),
                    rows: page.edges.map(({ node: { packet, region, ...row } }) => ({
                        ...row,
                        regionCode: region?.code ?? null,
                        packetType:
                            packet.__typename === "MeshPacket" && packet.payload
                                ? packetTypeCode(packet.payload.type)
                                : undefined,
                        hops: null,
                        rssi: null,
                        snr: null,
                    })),
                };
            }
            const { meshNodeAdvertReceptions: page } = await packetGraphQL().request({
                document: NodeAdvertReceptionsDocument,
                variables: { id, after: pageParam },
                signal,
            });
            return {
                next: nextPage(page.pageInfo, pageParam),
                rows: page.edges.map(({ node: { packet, region, ...row } }) => ({
                    ...row,
                    packetType: undefined,
                    regionCode: region?.code ?? null,
                    hops:
                        packet.__typename === "MeshPacket"
                            ? (packet.pathHops?.length ?? null)
                            : null,
                })),
            };
        },
        getNextPageParam: (page) => page.next,
        gcTime: 0,
        retry: false,
    });
    return {
        activity: activity.data?.meshNodeActivity,
        observer: observer && {
            ...observer,
            name: live?.name ?? observer.name,
            status: live?.status ?? observer.status,
            lastStatusAt: live?.lastStatusAt ?? observer.lastStatusAt,
            regionCode: live?.regionCode ?? observer.regionCode,
            uptimeSeconds: observer.uptimeSeconds == null ? null : Number(observer.uptimeSeconds),
            deviceUptimeSeconds:
                live?.deviceUptimeSeconds ??
                (observer.deviceUptimeSeconds == null
                    ? null
                    : Number(observer.deviceUptimeSeconds)),
            packetStats: stats && {
                ...stats,
                packetsLastHour: live?.packetsLastHour ?? Number(stats.packetsLastHour),
                totalPackets: live?.totalPackets ?? Number(stats.totalPackets),
                lastPacketAt: live?.lastPacketAt ?? stats.lastPacketAt,
            },
        },
        activityPending: activity.isPending,
        activityError: activity.isError,
        retryActivity: () => void activity.refetch(),
        receptions: history.data?.pages.map((page) => page.rows).flat() ?? [],
        receptionsPending:
            history.isPending && (!observerOnly || !!observerId || activity.isPending),
        receptionsError: history.isError || (observerOnly && !observerId && !activity.isPending),
        retryReceptions: () =>
            void (observerOnly && !observerId
                ? activity.refetch()
                : history.isFetchNextPageError
                  ? history.fetchNextPage()
                  : history.refetch()),
        hasMore: history.hasNextPage,
        loadingMore: history.isFetchingNextPage,
        loadMore: () => void history.fetchNextPage(),
    };
}
