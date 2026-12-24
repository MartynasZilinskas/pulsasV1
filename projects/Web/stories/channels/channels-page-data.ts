import {
    channelFixtures,
    channelReferenceTime,
    type ChannelFixture,
    type ChannelMessageFixture,
    type ChannelPacketFixture,
} from "../../src/routes/channels/channel-fixtures";

type Scenario = "ready" | "empty" | "retry-directory";

export const previewRecommendedScopes: ReadonlyMap<string, readonly string[]> = new Map([
    ["public", ["#eu", "#lt"]],
]);

export const previewScopeNames = new Map(
    channelFixtures.flatMap((channel) =>
        channel.messages.flatMap((message) => {
            const scope = message.packets[0]?.scope;
            return scope ? [[message.id, scope] as const] : [];
        }),
    ),
);

const channelKinds = {
    public: "STANDARD_PUBLIC",
    hashtag: "HASHTAG",
    "shared-key": "EXPLICIT_KEY",
    unknown: "UNKNOWN",
};
const routeTypes = {
    flood: "FLOOD",
    direct: "DIRECT",
    transportFlood: "TRANSPORT_FLOOD",
    transportDirect: "TRANSPORT_DIRECT",
};
const prefixWidths = { 1: "ONE_BYTE", 2: "TWO_BYTES", 3: "THREE_BYTES" };
const pageSize = 20;

function connection<T>(items: readonly T[], after: string | null) {
    const offset = after === null ? 0 : Number(after);
    const page = items.slice(offset, offset + pageSize);
    const hasNextPage = offset + page.length < items.length;
    return {
        edges: page.map((node) => ({ node })),
        pageInfo: { hasNextPage, endCursor: hasNextPage ? String(offset + page.length) : null },
    };
}

function channel(fixture: ChannelFixture) {
    const latest = fixture.messages.at(-1);
    return {
        __typename: "MeshChannel",
        id: fixture.id,
        name: fixture.name,
        kind: channelKinds[fixture.kind],
        latestMessage: latest ? { firstArrivedAt: latest.firstArrivedAt } : null,
    };
}

function packet(fixture: ChannelPacketFixture) {
    if (fixture.route === "unavailable")
        throw new Error("Channel fixtures require a decoded packet route");
    return {
        __typename: "MeshPacket",
        id: fixture.id,
        shortHash: fixture.code,
        scopeName: fixture.scope?.startsWith("#") ? fixture.scope : null,
        unresolvedScopeCode: fixture.scope?.startsWith("#") ? null : fixture.scope,
        routeType: routeTypes[fixture.route],
        pathPrefixWidth: prefixWidths[fixture.prefixWidth],
        pathHops: fixture.path?.map((prefix) => ({ prefix })) ?? null,
        payload: { type: 5 },
    };
}

function message(fixture: ChannelMessageFixture) {
    const arrival = Date.parse(fixture.firstArrivedAt);
    return {
        id: fixture.id,
        text: fixture.text,
        claimedSenderName: fixture.sender,
        sentAt: fixture.sentAt ?? new Date(arrival - 12_000).toISOString(),
        firstArrivedAt: fixture.firstArrivedAt,
        lastArrivedAt: fixture.packets.at(-1)!.arrivedAt,
        firstPacket: packet(fixture.packets[0]),
        receptionCount: fixture.packets.reduce(
            (count, packet) => count + packet.observers.length,
            0,
        ),
    };
}

const observerKeys = new Map([
    ["Kaunas 1", "1".repeat(64)],
    ["Kaunas 2", "2".repeat(64)],
    ["Vilnius 1", "3".repeat(64)],
]);

function receptions(fixture: ChannelMessageFixture) {
    return fixture.packets.flatMap((item) =>
        item.observers.map((name, index) => {
            const publicKey = observerKeys.get(name);
            if (!publicKey) throw new Error(`Unknown fixture observer: ${name}`);
            return {
                __typename: "MeshPacketReception",
                id: `${item.id}-${index}`,
                sharedPayloadId: `group-${fixture.id}`,
                region: { code: name.startsWith("Kaunas") ? "KUN" : "VNO" },
                broker: { name: "Story broker" },
                pathAssessment: null,
                arrivedAt: item.arrivedAt,
                heardAt: new Date(Date.parse(item.arrivedAt) - 2000).toISOString(),
                rssi: -82 - index * 5,
                snr: 8 - index,
                observer: { id: name, name, publicKey },
                packet: packet(item),
            };
        }),
    );
}

function fixtureResponse(
    operation: string,
    id: unknown,
    after: string | null,
    fixtures: readonly ChannelFixture[],
    variables: { path?: string; reception?: string },
) {
    switch (operation) {
        case "Channels":
            return { meshChannels: connection(fixtures.map(channel), after) };
        case "ChannelMessages": {
            const fixture = fixtures.find((item) => item.id === id);
            return {
                meshChannelById: fixture
                    ? {
                          ...channel(fixture),
                          messages: connection([...fixture.messages].reverse().map(message), after),
                      }
                    : { __typename: "MeshChannelNotFoundError" },
            };
        }
        case "MessageGroup": {
            const owner = fixtures.find((item) =>
                item.messages.some((message) => message.id === id),
            );
            return {
                meshChannelMessageById: owner
                    ? {
                          __typename: "MeshChannelMessage",
                          id,
                          channel: { id: owner.id },
                          packetPayload: { id: `group-${id}` },
                      }
                    : { __typename: "MeshChannelMessageNotFoundError" },
            };
        }
        case "PacketReceptionOverview": {
            const rows = fixtures.flatMap((item) => item.messages.flatMap(receptions));
            return { meshPacketReceptionById: rows.find((item) => item.id === id) };
        }
        case "GroupOverview":
        case "GroupReceptions": {
            const fixture = fixtures
                .flatMap((item) => item.messages)
                .find((item) => `group-${item.id}` === id);
            if (!fixture)
                return { meshPacketGroupById: { __typename: "MeshPacketGroupNotFoundError" } };
            const rows = receptions(fixture);
            const codes = [...new Set(rows.map((row) => row.region.code))];
            const summary = {
                firstReceptionId: rows[0].id,
                firstArrivedAt: rows[0].arrivedAt,
                lastArrivedAt: rows.at(-1)!.arrivedAt,
                receptionCount: rows.length,
                pathCount: fixture.packets.length,
                observerCount: new Set(rows.map((row) => row.observer.id)).size,
                regionCount: codes.length,
                firstRegionCodes: codes,
                routeTypes: [...new Set(rows.map((row) => row.packet.routeType))],
                possibleRepeatCount: 0,
                unknownPathReceptionCount: rows.filter((row) => !row.packet.pathHops).length,
            };
            const regionEdges = codes.map((code) => {
                const matches = rows.filter((row) => row.region.code === code);
                return {
                    node: { code },
                    firstArrivedAt: matches[0].arrivedAt,
                    firstReceptionId: matches[0].id,
                    receptionCount: matches.length,
                };
            });
            const paths = fixture.packets.map((item) => ({
                key: item.id,
                receptionCount: item.observers.length,
                possibleRepeatCount: 0,
                path: item.path && {
                    prefixes: item.path,
                    prefixWidth: prefixWidths[item.prefixWidth],
                    kind: item.route.toLowerCase().includes("direct")
                        ? "DIRECT_REMAINING_ROUTE"
                        : "FLOOD_HISTORY",
                },
            }));
            const edges = rows
                .filter(
                    (row) =>
                        (!variables.path || row.packet.id === variables.path) &&
                        (!variables.reception || row.id === variables.reception),
                )
                .map((node) => ({
                    node,
                    pathKey: node.packet.id,
                    matchesSelection: true,
                    matchesWire: false,
                    possibleRepeat: false,
                }));
            const pageInfo = { hasNextPage: false, endCursor: null };
            return {
                meshPacketGroupById: {
                    __typename: "MeshPacketGroup",
                    id,
                    displayAlias: `G-${fixture.packets[0].code}`,
                    payloadType: "GROUP_TEXT",
                    payloadVersion: 0,
                    payload: null,
                    summary,
                    full: summary,
                    scopeName: fixture.packets[0].scope,
                    evidence: {
                        paths: connection(paths, null),
                        regions: { edges: regionEdges, pageInfo },
                        receptions: { edges, pageInfo },
                    },
                },
            };
        }
    }
}

export function installChannelsPageData(scenario: Scenario = "ready") {
    const originalFetch = window.fetch;
    const now = Date.now;
    const fixtures = scenario === "empty" ? [] : channelFixtures;
    let failDirectory = scenario === "retry-directory";

    Date.now = () => channelReferenceTime;
    window.fetch = async (input, options) => {
        const url = new URL(input instanceof Request ? input.url : input, window.location.href);
        if (url.origin !== window.location.origin || url.pathname !== "/graphql")
            return originalFetch(input, options);

        const request = new Request(input, options);
        request.signal.throwIfAborted();
        if (request.method !== "POST") return new Response(null, { status: 405 });
        const { query, variables } = (await request.json()) as {
            query?: unknown;
            variables?: { id?: unknown; after?: unknown; path?: string; reception?: string };
        };
        request.signal.throwIfAborted();
        const operation =
            typeof query === "string"
                ? /\bquery (Channels|ChannelMessages|MessageGroup|GroupOverview|GroupReceptions|PacketReceptionOverview)\(/.exec(
                      query,
                  )?.[1]
                : undefined;
        const after = variables?.after ?? null;
        if (!operation || (after !== null && (typeof after !== "string" || !/^\d+$/.test(after))))
            return new Response(null, { status: 400 });
        if (operation === "Channels" && failDirectory) {
            failDirectory = false;
            return new Response(null, { status: 503 });
        }
        return Response.json({
            data: fixtureResponse(operation, variables?.id, after, fixtures, variables ?? {}),
        });
    };

    return () => {
        window.fetch = originalFetch;
        Date.now = now;
    };
}
