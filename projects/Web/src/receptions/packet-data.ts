import { GraphQLClient } from "graphql-request";
import type { PacketSummary } from "../components/packets/packet-summary";
import type { PacketTableRow } from "../components/packets/packet-table";
import type { PacketTypeCode } from "../components/packets/packet-type-badge";
import type { RouteKind } from "../components/packets/route-badge";
import {
    PacketFilterOptionsDocument,
    PacketHistoryDocument,
    type AdvertSignatureStatus,
    type MeshNodeRole,
    type MeshPacketReceptionFilterInput,
    type MeshPacketSearchInput,
    type MeshPacketType,
    type LiveReceptionFragment,
    type PacketFilterOptionsQuery,
    type PacketSummaryFieldsFragment,
    type ReceptionObserverFragment,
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

export const routes = {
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

// GraphQL instants can differ below millisecond precision.
export function sortableInstant(value: string) {
    return value.replace(
        /(?:\.(\d{1,9}))?Z$/,
        (_, fraction?: string) => `.${(fraction ?? "").padEnd(9, "0")}Z`,
    );
}

export function matchesArrivalRange(arrivedAt: string, from: string, to: string) {
    const at = sortableInstant(arrivedAt);
    return at >= sortableInstant(from) && at < sortableInstant(to);
}

export function packetTypeCode(type: number): PacketTypeCode | undefined {
    const code = `0x${type.toString(16).padStart(2, "0").toUpperCase()}`;
    return Object.hasOwn(packetTypes, code) ? (code as PacketTypeCode) : undefined;
}

const controlLabels = {
    DISCOVERY_REQUEST: "Discovery request",
    DISCOVERY_RESPONSE: "Discovery response",
    UNKNOWN: "Unknown subtype",
} as const;

function tagLabel(tag: unknown): string {
    return typeof tag === "number" || typeof tag === "string" ? `Tag ${tag}` : "";
}

export function messageBody({
    claimedSenderName,
    text,
}: {
    claimedSenderName: string | null;
    text: string;
}) {
    const prefix = claimedSenderName && `${claimedSenderName}: `;
    return prefix && text.startsWith(prefix) ? text.slice(prefix.length) : text;
}

export const advertSignatureWarnings = {
    VERIFIED: undefined,
    NOT_CHECKED: "Not checked",
    MALFORMED: "Malformed",
    INVALID_SIGNATURE: "Invalid signature",
} satisfies Record<AdvertSignatureStatus, string | undefined>;

export function advertSummary(
    { name, role }: { name: string | null; role: MeshNodeRole | null },
    fallbackName?: string,
) {
    return {
        role:
            role === "CLIENT" || role === "REPEATER" || role === "ROOM_SERVER" || role === "SENSOR"
                ? role
                : "NONE",
        name: name?.trim() || fallbackName,
    } as const;
}

export function payloadSummary(payload: PacketSummaryFieldsFragment | null): PacketSummary {
    switch (payload?.__typename) {
        case "AdvertPayload":
            return advertSummary(payload);
        case "GroupTextPayload": {
            const message = payload.chatMessage;
            if (message) {
                return {
                    channel: message.channel?.name ?? null,
                    sender: message.claimedSenderName,
                    text: messageBody(message),
                };
            }
            return payload.channelHash
                ? `Group text · channel hash ${payload.channelHash}`
                : "Group text";
        }
        case "RequestPayload":
        case "ResponsePayload":
        case "TextPayload":
        case "PathPayload":
            return [
                payload.sourceHash && `Source ${payload.sourceHash}`,
                payload.destinationHash && `Destination ${payload.destinationHash}`,
            ]
                .filter(Boolean)
                .join(" · ");
        case "AckPayload":
            return payload.checksumHex ? `Checksum ${payload.checksumHex}` : "";
        case "TracePayload":
            return tagLabel(payload.tag);
        case "GroupDataPayload":
            return payload.channelHash ? `Channel hash ${payload.channelHash}` : "";
        case "AnonymousRequestPayload":
            return payload.destinationHash ? `Destination ${payload.destinationHash}` : "";
        case "MultipartPayload": {
            const inner =
                payload.payloadType === null ? undefined : packetTypeCode(payload.payloadType);
            return [
                inner && `Inner: ${packetTypes[inner][1]}`,
                payload.remaining === null ? "" : `${payload.remaining} remaining`,
            ]
                .filter(Boolean)
                .join(" · ");
        }
        case "ControlPayload":
            return [
                payload.subtype && controlLabels[payload.subtype],
                tagLabel(payload.discovery?.tag),
            ]
                .filter(Boolean)
                .join(" · ");
        case "Reserved12Payload":
        case "Reserved13Payload":
        case "Reserved14Payload":
        case "RawCustomPayload":
            return "";
        default:
            return "Payload details unavailable";
    }
}

export function receptionRow(node: LiveReceptionFragment): PacketReception {
    const packet = node.packet.__typename === "MeshPacket" ? node.packet : undefined;
    const payload = packet?.payload;
    const packetType = payload ? packetTypeCode(payload.type) : undefined;

    return {
        id: node.id,
        sharedPayloadId: node.sharedPayloadId,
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
        summary:
            node.packet.__typename === "MeshPacketDecodeError"
                ? node.packet.message
                : payloadSummary(node.packet.payload),
    };
}

export function observerLabel(observer: { name: string | null; publicKey: string } | null) {
    return observer?.name || observer?.publicKey || "Unavailable";
}

export function receptionObserver(observer: ReceptionObserverFragment | null) {
    return {
        observer: observerLabel(observer),
        observerKey: observer?.publicKey,
        matchingNode: observer?.matchingNode,
    };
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
