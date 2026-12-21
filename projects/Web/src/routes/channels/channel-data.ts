import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { print } from "graphql";
import type { Client } from "graphql-ws";
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { ChannelKind } from "../../components/channels/channel-kind-icon";
import type { RouteKind } from "../../components/packets/route-badge";
import {
    ReceptionObserverFragmentDoc,
    type ReceptionObserverFragment,
} from "../../generated/graphql";
import { liveActivityStore } from "../../live-activity";

export type ChannelSummary = {
    id: string;
    name: string;
    kind: ChannelKind;
    latestArrival: string | null;
};
export type Packet = {
    id: string;
    code: string;
    route: RouteKind;
    path: readonly string[] | null;
    prefixWidth: number;
    payloadType: string;
    scopeName?: string | null;
    unresolvedScopeCode?: string | null;
};
export type Message = {
    id: string;
    text: string;
    sender: string | null;
    sentAt: string;
    firstArrivedAt: string;
    lastArrivedAt: string;
    firstPacket: Packet;
    receptionCount: number;
};
export type Reception = {
    id: string;
    arrivedAt: string;
    heardAt: string | null;
    rssi: number | null;
    snr: number | null;
    observer: ReceptionObserverFragment | null;
    packet: Packet | null;
    decodeError: string | null;
};
type PageInfo = { hasNextPage: boolean; endCursor: string | null };
type Connection<T> = { edges: { node: T }[]; pageInfo: PageInfo };
type PacketResponse = {
    id: string;
    shortHash: string;
    routeType: string;
    pathPrefixWidth: string;
    pathHops: { prefix: string }[] | null;
    payload: { type: number } | null;
    scopeName?: string | null;
    unresolvedScopeCode?: string | null;
};
type ChannelResponse = {
    id: string;
    name: string;
    kind: string;
    latestMessage: { firstArrivedAt: string } | null;
};
type MessageResponse = Omit<Message, "sender" | "firstPacket"> & {
    claimedSenderName: string | null;
    firstPacket: PacketResponse;
};

const packetFields = `id shortHash routeType pathPrefixWidth pathHops { prefix } payload { type } scopeName unresolvedScopeCode`;
const messageFields = `id text claimedSenderName sentAt firstArrivedAt lastArrivedAt firstPacket { ${packetFields} } receptionCount`;
const messageUpserted = `subscription ChannelMessageUpserted($channelId: ID!) { meshChannelMessageUpserted(channelId: $channelId) { ${messageFields} } }`;
const channelFields = `id name kind latestMessage { firstArrivedAt }`;
const nextCursor = ({ pageInfo }: { pageInfo: PageInfo }) =>
    pageInfo.hasNextPage ? pageInfo.endCursor : null;

async function request<T>(
    query: string,
    variables: Record<string, unknown>,
    signal: AbortSignal,
): Promise<T> {
    const response = await fetch("/graphql", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ query, variables }),
        signal,
    });
    if (!response.ok) throw new Error(`Channel request failed (${response.status})`);
    const result = (await response.json()) as { data?: T; errors?: { message: string }[] };
    if (result.errors?.length || !result.data) throw new Error("Channel data could not be loaded");
    return result.data;
}

function channel(row: ChannelResponse): ChannelSummary {
    const kinds: Record<string, ChannelKind> = {
        STANDARD_PUBLIC: "public",
        HASHTAG: "hashtag",
        EXPLICIT_KEY: "shared-key",
        UNKNOWN: "unknown",
    };
    return {
        id: row.id,
        name: row.name,
        kind: kinds[row.kind] ?? "unknown",
        latestArrival: row.latestMessage?.firstArrivedAt ?? null,
    };
}

function packet(row: PacketResponse): Packet {
    const routes: Record<string, RouteKind> = {
        FLOOD: "flood",
        DIRECT: "direct",
        TRANSPORT_FLOOD: "transportFlood",
        TRANSPORT_DIRECT: "transportDirect",
    };
    const route = routes[row.routeType];
    if (!route) throw new Error("Unsupported packet route");
    const widths: Record<string, number> = {
        ONE_BYTE: 1,
        TWO_BYTES: 2,
        THREE_BYTES: 3,
        RESERVED: 4,
    };
    return {
        id: row.id,
        code: row.shortHash,
        scopeName: row.scopeName,
        unresolvedScopeCode: row.unresolvedScopeCode,
        route,
        path: row.pathHops?.map((hop) => hop.prefix) ?? null,
        prefixWidth: widths[row.pathPrefixWidth] ?? 0,
        payloadType: row.payload
            ? `0x${row.payload.type.toString(16).padStart(2, "0").toUpperCase()}`
            : "unknown",
    };
}

function message(row: MessageResponse): Message {
    return {
        id: row.id,
        text: row.text,
        sender: row.claimedSenderName,
        sentAt: row.sentAt,
        firstArrivedAt: row.firstArrivedAt,
        lastArrivedAt: row.lastArrivedAt,
        firstPacket: packet(row.firstPacket),
        receptionCount: row.receptionCount,
    };
}

export function useChannels() {
    return useInfiniteQuery({
        queryKey: ["mesh-channels"],
        initialPageParam: null as string | null,
        queryFn: async ({ pageParam, signal }) => {
            const data = await request<{ meshChannels: Connection<ChannelResponse> }>(
                `query Channels($after: Cursor) { meshChannels(first: 20, after: $after) { edges { node { ${channelFields} } } pageInfo { hasNextPage endCursor } } }`,
                { after: pageParam },
                signal,
            );
            return {
                items: data.meshChannels.edges.map((edge) => channel(edge.node)),
                nextCursor: nextCursor(data.meshChannels),
            };
        },
        getNextPageParam: (page) => page.nextCursor ?? undefined,
        retry: false,
        refetchOnWindowFocus: false,
    });
}

export function useChannelMessages(channelId: string | null) {
    return useInfiniteQuery({
        queryKey: ["mesh-channel-messages", channelId],
        enabled: Boolean(channelId),
        initialPageParam: null as string | null,
        queryFn: async ({ pageParam, signal }) => {
            const data = await request<{
                meshChannelById:
                    | ({
                          __typename: "MeshChannel";
                          messages: Connection<MessageResponse>;
                      } & ChannelResponse)
                    | { __typename: "MeshChannelNotFoundError" };
            }>(
                `query ChannelMessages($id: ID!, $after: Cursor) { meshChannelById(id: $id) { __typename ... on MeshChannel { ${channelFields} messages(first: 20, after: $after) { edges { node { ${messageFields} } } pageInfo { hasNextPage endCursor } } } } }`,
                { id: channelId, after: pageParam },
                signal,
            );
            const row = data.meshChannelById;
            if (row.__typename === "MeshChannelNotFoundError")
                return { channel: null, items: [] as Message[], nextCursor: null };
            return {
                channel: channel(row),
                items: row.messages.edges.map(({ node }) => message(node)),
                nextCursor: nextCursor(row.messages),
            };
        },
        getNextPageParam: (page) => page.nextCursor ?? undefined,
        retry: false,
        refetchOnWindowFocus: false,
    });
}

export function useLinkedMessage(
    channelId: string | null,
    messageId: string | undefined,
    history: ReturnType<typeof useChannelMessages>["data"],
) {
    const channel = history?.pages[0]?.channel;
    const loaded =
        messageId && channel?.id === channelId
            ? history?.pages.flatMap((page) => page.items).find((item) => item.id === messageId)
            : undefined;
    const lookup = useQuery({
        queryKey: ["mesh-linked-message", channelId, messageId],
        enabled: Boolean(channelId && messageId && channel?.id === channelId && !loaded),
        queryFn: async ({ signal }) => {
            const data = await request<{
                meshChannelMessageById:
                    | (MessageResponse & {
                          __typename: "MeshChannelMessage";
                          channel: { id: string } | null;
                      })
                    | { __typename: "MeshChannelMessageNotFoundError" }
                    | null;
            }>(
                `query LinkedMessage($id: ID!) { meshChannelMessageById(id: $id) { __typename ... on MeshChannelMessage { ${messageFields} channel { id } } } }`,
                { id: messageId },
                signal,
            );
            const row = data.meshChannelMessageById;
            return row?.__typename === "MeshChannelMessage" &&
                row.id === messageId &&
                row.channel?.id === channelId
                ? message(row)
                : null;
        },
        retry: false,
        gcTime: 0,
        refetchOnWindowFocus: false,
    });
    const unavailable = !channelId || (history && channel?.id !== channelId);
    return {
        data: unavailable ? null : (loaded ?? lookup.data),
        isPending: !unavailable && !loaded && lookup.isPending,
        isError: !loaded && lookup.isError,
        refetch: lookup.refetch,
    };
}

function arrivalKey(instant: string) {
    // Date truncates sub-millisecond arrivals; Gateway uses UTC with variable fractional precision.
    return instant.replace(
        /(?:\.(\d{1,9}))?Z$/,
        (_, fraction?: string) => `.${(fraction ?? "").padEnd(9, "0")}Z`,
    );
}

function olderEvidence(current: Message, candidate: Message) {
    return (
        current.receptionCount < candidate.receptionCount ||
        (current.receptionCount === candidate.receptionCount &&
            arrivalKey(current.lastArrivedAt) < arrivalKey(candidate.lastArrivedAt))
    );
}

export function useChannelTimeline(
    channelId: string | null,
    history: ReturnType<typeof useChannelMessages>["data"],
) {
    // The thread is keyed by channel, so this overlay lasts only for the current visit.
    const [live, setLive] = useState<ReadonlyMap<string, Message>>(() => new Map());
    const displayedOrder = useRef(new Map<string, string>());

    useEffect(() => {
        if (!channelId) return;
        type Operation = { dispose?: () => void };
        let requestedClient: Client | undefined;
        let operation: Operation | undefined;

        function stop() {
            const current = operation;
            operation = undefined;
            current?.dispose?.();
        }

        function reconcile() {
            const { activityPaused, socketClient } = liveActivityStore.getState();
            const client = activityPaused ? undefined : socketClient;
            if (client === requestedClient) return;
            requestedClient = client;
            stop();
            if (!client) return;

            const current: Operation = {};
            operation = current;
            const end = () => {
                if (operation === current) stop();
            };
            current.dispose = client.subscribe<{
                meshChannelMessageUpserted: MessageResponse | null;
            }>(
                { query: messageUpserted, variables: { channelId } },
                {
                    next(result) {
                        if (operation !== current) return;
                        if (result.errors?.length || !result.data) return end();
                        const row = result.data.meshChannelMessageUpserted;
                        if (!row) return;
                        try {
                            const item = message(row);
                            setLive((previous) => {
                                const current = previous.get(item.id);
                                return current && olderEvidence(item, current)
                                    ? previous
                                    : new Map(previous).set(item.id, item);
                            });
                        } catch {
                            end();
                        }
                    },
                    error: end,
                    complete: end,
                },
            );
        }

        const unsubscribe = liveActivityStore.subscribe(reconcile);
        reconcile();
        return () => {
            unsubscribe();
            stop();
        };
    }, [channelId]);

    const messages = useMemo(() => {
        const messages = new Map<string, Message>();
        function upsert(item: Message) {
            const current = messages.get(item.id);
            if (!current || !olderEvidence(item, current)) messages.set(item.id, item);
        }
        for (const page of history?.pages ?? []) {
            for (const item of page.items) upsert(item);
        }
        for (const item of live.values()) upsert(item);
        return [...messages.values()]
            .map((item) => ({
                item,
                time: displayedOrder.current.get(item.id) ?? arrivalKey(item.firstArrivedAt),
            }))
            .sort((a, b) => {
                if (a.time !== b.time) return a.time < b.time ? -1 : 1;
                return a.item.id < b.item.id ? -1 : a.item.id > b.item.id ? 1 : 0;
            })
            .map(({ item }) => item);
    }, [history, live]);

    useLayoutEffect(() => {
        // A late hearing can change first retained arrival; don't move a row already on screen.
        for (const item of messages) {
            if (!displayedOrder.current.has(item.id))
                displayedOrder.current.set(item.id, arrivalKey(item.firstArrivedAt));
        }
    }, [messages]);
    return messages;
}

export function useMessageReceptions(messageId: string | null, channelId: string | null) {
    type ReceptionResponse = Omit<Reception, "packet" | "decodeError"> & {
        packet:
            | ({ __typename: "MeshPacket" } & PacketResponse)
            | { __typename: "MeshPacketDecodeError"; message: string };
    };
    return useInfiniteQuery({
        queryKey: ["mesh-channel-message-receptions", channelId, messageId],
        enabled: Boolean(messageId && channelId),
        initialPageParam: null as string | null,
        queryFn: async ({ pageParam, signal }) => {
            const data = await request<{
                meshChannelMessageById:
                    | {
                          __typename: "MeshChannelMessage";
                          receptions: Connection<ReceptionResponse> & { totalCount: number };
                      }
                    | { __typename: "MeshChannelMessageNotFoundError" };
            }>(
                `query MessageReceptions($id: ID!, $after: Cursor) { meshChannelMessageById(id: $id) { __typename ... on MeshChannelMessage { receptions(first: 20, after: $after) { totalCount edges { node { id arrivedAt heardAt rssi snr observer { ...ReceptionObserver } packet { __typename ... on MeshPacket { ${packetFields} } ... on MeshPacketDecodeError { message } } } } pageInfo { hasNextPage endCursor } } } } }
                ${print(ReceptionObserverFragmentDoc)}`,
                { id: messageId, after: pageParam },
                signal,
            );
            const row = data.meshChannelMessageById;
            if (row.__typename === "MeshChannelMessageNotFoundError")
                throw new Error("Message is no longer available");
            return {
                items: row.receptions.edges.map(({ node }): Reception => ({
                    id: node.id,
                    arrivedAt: node.arrivedAt,
                    heardAt: node.heardAt,
                    rssi: node.rssi,
                    snr: node.snr,
                    observer: node.observer,
                    packet: node.packet.__typename === "MeshPacket" ? packet(node.packet) : null,
                    decodeError:
                        node.packet.__typename === "MeshPacketDecodeError"
                            ? node.packet.message
                            : null,
                })),
                totalCount: row.receptions.totalCount,
                nextCursor: nextCursor(row.receptions),
            };
        },
        getNextPageParam: (page) => page.nextCursor ?? undefined,
        retry: false,
        refetchOnWindowFocus: false,
    });
}
