import { useInfiniteQuery } from "@tanstack/react-query";
import type { ChannelKind } from "../../components/channels/channel-kind-icon";
import type { RouteKind } from "../../components/packets/route-badge";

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
    observer: { id: string; name: string | null; publicKey: string } | null;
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
};
type ChannelResponse = {
    id: string;
    name: string;
    kind: string;
    latestMessage: { firstArrivedAt: string } | null;
};
type MessageResponse = Omit<Message, "sender" | "firstPacket" | "receptionCount"> & {
    claimedSenderName: string | null;
    firstPacket: PacketResponse;
    receptions: { totalCount: number };
};

const packetFields = `id shortHash routeType pathPrefixWidth pathHops { prefix } payload { type }`;
const messageFields = `id text claimedSenderName sentAt firstArrivedAt lastArrivedAt firstPacket { ${packetFields} } receptions(first: 1) { totalCount }`;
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
        route,
        path: row.pathHops?.map((hop) => hop.prefix) ?? null,
        prefixWidth: widths[row.pathPrefixWidth] ?? 0,
        payloadType: row.payload
            ? `0x${row.payload.type.toString(16).padStart(2, "0").toUpperCase()}`
            : "unknown",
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
                items: row.messages.edges.map(({ node }) => ({
                    id: node.id,
                    text: node.text,
                    sender: node.claimedSenderName,
                    sentAt: node.sentAt,
                    firstArrivedAt: node.firstArrivedAt,
                    lastArrivedAt: node.lastArrivedAt,
                    firstPacket: packet(node.firstPacket),
                    receptionCount: node.receptions.totalCount,
                })),
                nextCursor: nextCursor(row.messages),
            };
        },
        getNextPageParam: (page) => page.nextCursor ?? undefined,
        retry: false,
        refetchOnWindowFocus: false,
    });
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
                `query MessageReceptions($id: ID!, $after: Cursor) { meshChannelMessageById(id: $id) { __typename ... on MeshChannelMessage { receptions(first: 20, after: $after) { totalCount edges { node { id arrivedAt heardAt rssi snr observer { id name publicKey } packet { __typename ... on MeshPacket { ${packetFields} } ... on MeshPacketDecodeError { message } } } } pageInfo { hasNextPage endCursor } } } } }`,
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
