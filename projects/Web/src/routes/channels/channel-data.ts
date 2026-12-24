import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import type { Client } from "graphql-ws";
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import type { ChannelKind } from "../../components/channels/channel-kind-icon";
import { liveActivityStore } from "../../live-activity";

export type ChannelSummary = {
    id: string;
    name: string;
    kind: ChannelKind;
    latestArrival: string | null;
};
type PacketScope = {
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
    firstPacket: PacketScope;
    receptionCount: number;
};
type PageInfo = { hasNextPage: boolean; endCursor: string | null };
type Connection<T> = { edges: { node: T }[]; pageInfo: PageInfo };
type ChannelResponse = {
    id: string;
    name: string;
    kind: string;
    latestMessage: { firstArrivedAt: string } | null;
};
type MessageResponse = Omit<Message, "sender"> & {
    claimedSenderName: string | null;
};

const messageFields = `id text claimedSenderName sentAt firstArrivedAt lastArrivedAt firstPacket { scopeName unresolvedScopeCode } receptionCount`;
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

function message(row: MessageResponse): Message {
    return {
        id: row.id,
        text: row.text,
        sender: row.claimedSenderName,
        sentAt: row.sentAt,
        firstArrivedAt: row.firstArrivedAt,
        lastArrivedAt: row.lastArrivedAt,
        firstPacket: row.firstPacket,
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

// Resolving packetPayload costs 9,001 per message. Only request it for the open inspector.
export function useMessageGroup(channelId: string | null, messageId?: string) {
    return useQuery({
        queryKey: ["mesh-channel-message-group", channelId, messageId],
        enabled: !!channelId && !!messageId,
        queryFn: async ({ signal }) => {
            const data = await request<{
                meshChannelMessageById:
                    | {
                          __typename: "MeshChannelMessage";
                          id: string;
                          channel: { id: string } | null;
                          packetPayload: { id: string };
                      }
                    | { __typename: "MeshChannelMessageNotFoundError" }
                    | null;
            }>(
                `query MessageGroup($id: ID!) { meshChannelMessageById(id: $id) { __typename ... on MeshChannelMessage { id channel { id } packetPayload { id } } } }`,
                { id: messageId },
                signal,
            );
            const row = data.meshChannelMessageById;
            return row?.__typename === "MeshChannelMessage" &&
                row.id === messageId &&
                row.channel?.id === channelId
                ? row.packetPayload.id
                : null;
        },
        gcTime: 0,
        retry: false,
        refetchOnWindowFocus: false,
    });
}
