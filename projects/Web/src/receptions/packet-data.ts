import { GraphQLClient } from "graphql-request";
import type { PacketTableRow } from "../components/packets/packet-table";
import type { PacketTypeCode } from "../components/packets/packet-type-badge";
import type { RouteKind } from "../components/packets/route-badge";
import {
    PacketFilterOptionsDocument,
    PacketHistoryDocument,
    type MeshPacketReceptionFilterInput,
    type MeshPacketSearchInput,
    type MeshPacketType,
    type PacketFilterOptionsQuery,
    type LiveReceptionFragment,
    type RouteType,
} from "../generated/graphql.ts";

export function packetGraphQL() {
    return new GraphQLClient(new URL("/graphql", location.origin).href);
}

export const packetTypes = {
    "0x00": ["REQUEST", "Request"],
    "0x01": ["RESPONSE", "Response"],
    "0x02": ["TEXT", "Text"],
    "0x03": ["ACK", "Ack"],
    "0x04": ["ADVERT", "Advert"],
    "0x05": ["GROUP_TEXT", "Group text"],
    "0x06": ["GROUP_DATA", "Group data"],
    "0x07": ["ANONYMOUS_REQUEST", "Anonymous request"],
    "0x08": ["PATH", "Path"],
    "0x09": ["TRACE", "Trace"],
    "0x0A": ["MULTIPART", "Multipart"],
    "0x0B": ["CONTROL", "Control"],
    "0x0C": ["RESERVED12", "Reserved 0x0C"],
    "0x0D": ["RESERVED13", "Reserved 0x0D"],
    "0x0E": ["RESERVED14", "Reserved 0x0E"],
    "0x0F": ["RAW_CUSTOM", "Raw custom"],
} as const satisfies Record<PacketTypeCode, readonly [MeshPacketType, string]>;

const routes = {
    DIRECT: "direct",
    FLOOD: "flood",
    TRANSPORT_DIRECT: "transportDirect",
    TRANSPORT_FLOOD: "transportFlood",
} as const satisfies Record<RouteType, RouteKind>;

export type PacketReception = PacketTableRow & {
    observerId: string | null;
    regionCode: string | null;
};

export function matchesPacketFilters(row: PacketTableRow, filter: MeshPacketReceptionFilterInput) {
    const observerId = "observerId" in row ? row.observerId : null;
    const regionCode = "regionCode" in row ? row.regionCode : null;
    return (
        (!filter.observerIds?.length ||
            (typeof observerId === "string" && filter.observerIds.includes(observerId))) &&
        (!filter.regionCodes?.length ||
            (typeof regionCode === "string" && filter.regionCodes.includes(regionCode))) &&
        (!filter.packetTypes?.length ||
            (row.packetType !== undefined &&
                filter.packetTypes.includes(packetTypes[row.packetType][0])))
    );
}

export function matchesArrivalRange(arrivedAt: string, from: string, to: string) {
    // Keep the precision of GraphQL instants when comparing against millisecond-precision UI bounds.
    const sortable = (value: string) =>
        value.replace(
            /(?:\.(\d{1,9}))?Z$/,
            (_, fraction?: string) => `.${(fraction ?? "").padEnd(9, "0")}Z`,
        );
    const at = sortable(arrivedAt);
    return at >= sortable(from) && at < sortable(to);
}

export function receptionRow(node: LiveReceptionFragment): PacketReception {
    const packet = node.packet.__typename === "MeshPacket" ? node.packet : undefined;
    const payload = packet?.payload;
    const typeCode = payload && `0x${payload.type.toString(16).padStart(2, "0").toUpperCase()}`;
    const packetType =
        typeCode && Object.hasOwn(packetTypes, typeCode) ? (typeCode as PacketTypeCode) : undefined;
    let summary = "Payload details unavailable";
    if (node.packet.__typename === "MeshPacketDecodeError") summary = node.packet.message;
    else if (packetType) {
        summary = packetTypes[packetType][1];
        if (payload && "name" in payload && payload.name)
            summary = `${payload.name} · node announcement`;
        if (payload && "channelHash" in payload && payload.channelHash)
            summary = `${summary} · channel hash ${payload.channelHash}`;
        if (packetType === "0x02") summary = "Text message · encrypted contents unavailable";
        if (packetType === "0x03") summary = "Acknowledgement for a received packet";
        if (packetType === "0x09") summary = "Path trace";
    }

    return {
        id: node.id,
        arrivedAt: node.arrivedAt,
        observerId: node.observer?.id ?? null,
        regionCode: node.region?.code ?? null,
        region: node.region?.code ?? "Unavailable",
        code: packet?.displayAlias ?? packet?.shortHash ?? "—",
        route: packet ? routes[packet.routeType] : "unavailable",
        packetType,
        scope: packet?.scopeName ?? undefined,
        unresolvedScopeCode: packet?.unresolvedScopeCode ?? undefined,
        scopeUnavailable: !packet,
        summary,
    };
}

export function observerLabel(observer: { name: string | null; publicKey: string } | null) {
    return observer?.name || observer?.publicKey || "Unavailable";
}

export function nextPage(
    { hasNextPage, endCursor }: { hasNextPage: boolean; endCursor: string | null },
    after: string | null,
) {
    if (!hasNextPage) return null;
    if (!endCursor || endCursor === after) throw new Error("Packet query cursor did not advance");
    return endCursor;
}

export async function readPacketHistory(
    filter: MeshPacketReceptionFilterInput,
    after: string | null,
    signal: AbortSignal,
    search?: MeshPacketSearchInput,
) {
    return readReceptionPage(filter, { after }, signal, search);
}

export async function readReceptionPage(
    filter: MeshPacketReceptionFilterInput,
    page: { after?: string | null; before?: string; aroundReceptionId?: string },
    signal: AbortSignal,
    search?: MeshPacketSearchInput,
) {
    const { meshPacketReceptions } = await packetGraphQL().request({
        document: PacketHistoryDocument,
        variables: { ...page, filter, search, ...(page.before ? { first: null, last: 32 } : {}) },
        signal,
    });
    const { hasPreviousPage, startCursor } = meshPacketReceptions.pageInfo;
    return {
        rows: meshPacketReceptions.edges.map(({ node }) => receptionRow(node)),
        next: nextPage(meshPacketReceptions.pageInfo, page.after ?? null),
        previous: nextPage(
            { hasNextPage: hasPreviousPage, endCursor: startCursor },
            page.before ?? null,
        ),
    };
}

export async function readPacketFilterOptions(signal: AbortSignal) {
    const client = packetGraphQL();
    const observers: { value: string; label: string }[] = [];
    const regions: { value: string; label: string }[] = [];
    let observersAfter: string | null = null;
    let regionsAfter: string | null = null;
    let readObservers = true;
    let readRegions = true;
    while (readObservers || readRegions) {
        const page: PacketFilterOptionsQuery = await client.request({
            document: PacketFilterOptionsDocument,
            variables: { observersAfter, regionsAfter, readObservers, readRegions },
            signal,
        });
        if ((readObservers && !page.observers) || (readRegions && !page.regions))
            throw new Error("Packet filter catalog response is incomplete");
        for (const { node } of page.observers?.edges ?? []) {
            observers.push({ value: node.id, label: observerLabel(node) });
        }
        for (const { node } of page.regions?.edges ?? []) {
            regions.push({ value: node.code, label: node.code });
        }
        observersAfter = page.observers ? nextPage(page.observers.pageInfo, observersAfter) : null;
        regionsAfter = page.regions ? nextPage(page.regions.pageInfo, regionsAfter) : null;
        readObservers = observersAfter !== null;
        readRegions = regionsAfter !== null;
    }
    observers.sort((left, right) => left.label.localeCompare(right.label));
    return { observers, regions };
}
