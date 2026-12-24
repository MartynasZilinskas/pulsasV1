import { useQuery, useQueryClient } from "@tanstack/react-query";
import { ClientError } from "graphql-request";
import { useEffect, useMemo, useState } from "react";
import { useStore } from "zustand";
import type { PacketTypeCode } from "../../components/packets/packet-type-badge";
import { packetTypeAppearance } from "../../components/packets/packet-type-palette";
import type { HistogramSeries } from "../../components/ui/time-histogram";
import {
    PacketReceptionHistogramDocument,
    PacketGroupHistogramDocument,
    type MeshPacketReceptionFilterInput,
    type MeshPacketReceptionHistogramWindow,
    type PacketReceptionHistogramQuery,
} from "../../generated/graphql";
import { liveActivityStore } from "../../live-activity";
import { liveReceptions } from "../../receptions/live-receptions";
import {
    matchesArrivalRange,
    matchesPacketFilters,
    packetGraphQL,
    packetTypes,
    receptionRow,
} from "../../receptions/packet-data";
import { useReceptionBuffer } from "../../receptions/use-reception-buffer";

export const packetHistogramPresets = {
    ROLLING_DAY: "Last 24h",
    ROLLING_WEEK: "Last 7d",
    ROLLING_MONTH: "Last 30d",
} as const satisfies Partial<Record<MeshPacketReceptionHistogramWindow, string>>;
export type PacketHistogramPreset = keyof typeof packetHistogramPresets;

const series: readonly HistogramSeries[] = [
    ...Object.entries(packetTypes).map(([code, [key, label]]) => ({
        key,
        label,
        color: packetTypeAppearance(code as PacketTypeCode).histogramColor,
    })),
    {
        key: "unavailable",
        label: "Unavailable",
        color: packetTypeAppearance("unavailable").histogramColor,
    },
];

type Histogram = PacketReceptionHistogramQuery["meshPacketReceptionHistogram"];

export function usePacketHistogram(filter: MeshPacketReceptionFilterInput, groups = false) {
    const [preset, setPreset] = useState<PacketHistogramPreset>("ROLLING_DAY");
    const window = filter.arrivedFrom ? "HISTORICAL" : preset;
    const paused = useStore(liveActivityStore, (state) => state.activityPaused);
    const client = useQueryClient();
    const queryKey = useMemo(
        () =>
            [
                groups ? "packet-group-histogram" : "packet-reception-histogram",
                window,
                filter,
            ] as const,
        [window, filter, groups],
    );
    const query = useQuery({
        queryKey,
        queryFn: async ({ signal }): Promise<Histogram> => {
            if (groups)
                return (
                    await packetGraphQL().request({
                        document: PacketGroupHistogramDocument,
                        variables: { window, filter },
                        signal,
                    })
                ).meshPacketGroupHistogram;
            const previous = client.getQueryData<Histogram>(queryKey);
            const refreshCursor = previous?.nextRefreshCursor ?? null;
            if (previous && refreshCursor && liveActivityStore.getState().activityPaused)
                return previous;
            const read = async (cursor: string | null) =>
                (
                    await packetGraphQL().request({
                        document: PacketReceptionHistogramDocument,
                        variables: { window, filter, refreshCursor: cursor },
                        signal,
                    })
                ).meshPacketReceptionHistogram;
            let next: Histogram;
            try {
                next = await read(refreshCursor);
            } catch (error) {
                if (
                    !refreshCursor ||
                    !(error instanceof ClientError) ||
                    !error.response.errors?.some(
                        ({ extensions }) => extensions?.code === "INVALID_CURSOR",
                    )
                )
                    throw error;
                signal.throwIfAborted();
                return await read(null);
            }
            if (next.isSnapshot || !previous) return next;

            const firstReplacement = Date.parse(next.buckets[0].from);
            const lower = Date.parse(next.from);
            return {
                ...next,
                buckets: [
                    ...previous.buckets.filter(({ from }) => {
                        const start = Date.parse(from);
                        return start >= lower && start < firstReplacement;
                    }),
                    ...next.buckets,
                ],
            };
        },
        staleTime: "static",
        gcTime: 0,
        retry: false,
        retryOnMount: false,
        refetchOnWindowFocus: false,
        refetchOnReconnect: false,
        refetchInterval: window !== "HISTORICAL" && !paused ? 30_000 : false,
    });
    useEffect(() => {
        if (paused && client.getQueryData<Histogram>(queryKey)?.nextRefreshCursor)
            void client.cancelQueries({ queryKey, exact: true });
    }, [client, paused, queryKey]);

    const storedBuckets = useMemo(
        () =>
            query.data?.buckets.map(({ from, to, packetTypes }) => ({
                from,
                to,
                counts: Object.fromEntries(
                    packetTypes.map(({ packetType, count }) => [
                        packetType ?? "unavailable",
                        Number(count),
                    ]),
                ),
            })) ?? [],
        [query.data],
    );
    const sampledAt = query.data?.sampledAt ?? undefined;
    const live = useReceptionBuffer(
        liveReceptions,
        !groups && window !== "HISTORICAL" && !paused && !!sampledAt,
    )?.receptions;
    const buckets = useMemo(() => {
        const open = storedBuckets.at(-1);
        if (!open || !sampledAt || !live?.length) return storedBuckets;

        const seen = new Set<string>();
        const counts = { ...open.counts };
        for (const reception of live) {
            // The server sample is inside the open bucket. Its exclusive read leaves equality to the buffer.
            if (
                seen.has(reception.id) ||
                !matchesArrivalRange(reception.arrivedAt, sampledAt, open.to)
            )
                continue;
            const row = receptionRow(reception);
            if (!matchesPacketFilters(row, filter)) continue;
            // Linked packets without a payload do not expose their stored type on the live fragment.
            if (!row.packetType && reception.packet.__typename === "MeshPacket") continue;

            seen.add(reception.id);
            const key = row.packetType ? packetTypes[row.packetType][0] : "unavailable";
            counts[key] = (counts[key] ?? 0) + 1;
        }
        return seen.size ? [...storedBuckets.slice(0, -1), { ...open, counts }] : storedBuckets;
    }, [filter, live, sampledAt, storedBuckets]);
    return {
        buckets,
        series,
        histogram: {
            preset,
            setPreset,
            sampledAt,
            loading: query.isPending,
            failed: query.isError,
            canRetry: !query.isFetching && !(paused && query.data?.nextRefreshCursor),
            retry: () => {
                void query.refetch({ cancelRefetch: false });
            },
        },
    };
}
