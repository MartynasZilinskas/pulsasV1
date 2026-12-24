import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { buildSchema, execute, parse, validate } from "graphql";
import {
    LivePacketReceptionsDocument,
    GroupOverviewDocument,
    GroupMapPageDocument,
    GroupMapAssessmentsDocument,
    PacketGroupDocument,
    PacketGroupHistoryDocument,
    PacketGroupHistogramDocument,
    GroupReceptionsDocument,
    GroupPathsDocument,
    GroupRegionsDocument,
    PacketReceptionOverviewDocument,
} from "../src/generated/graphql.ts";
import { advertSummary, receptionRow, readReceptionPage } from "../src/receptions/packet-data.ts";
import { packetDisplayRows } from "../src/receptions/live-packet-receptions.ts";
import {
    applyHearing,
    groupRow,
    liveGroupRows,
    mergePendingHearings,
    newerGroup,
    reconcileGroups,
} from "../src/receptions/packet-groups.ts";
import { packetMode, validateInvestigationSearch } from "../src/receptions/investigation-search.ts";

const schema = buildSchema(
    readFileSync(new URL("../graphql/gateway.graphql", import.meta.url), "utf8"),
);

test("live group deltas count only proven new arrivals and leave distinct evidence alone", () => {
    const instant = (fraction) => `2026-12-01T12:00:00.${fraction}Z`;
    const summary = {
        receptionCount: 100,
        firstArrivedAt: instant("1"),
        lastArrivedAt: instant("2001"),
        pathCount: 5,
        observerCount: 4,
        possibleRepeatCount: 7,
    };
    const row = {
        id: "a",
        arrivedAt: summary.firstArrivedAt,
        group: { ...summary, full: summary, fullReceptionCount: 100 },
    };
    const event = {
        id: "new",
        sharedPayloadId: "a",
        arrivedAt: instant("200101"),
        observer: { id: "observer" },
        packet: { __typename: "MeshPacket", routeType: "FLOOD", payload: null },
    };
    const selection = { filter: { observerIds: ["observer"] } };
    const next = applyHearing(row, event, selection);
    assert.equal(next.group.receptionCount, 101);
    assert.equal(next.group.full.receptionCount, 101);
    assert.equal(next.group.fullReceptionCount, 101);
    assert.equal(next.group.lastArrivedAt, event.arrivedAt);
    for (const key of ["pathCount", "observerCount", "possibleRepeatCount"])
        assert.equal(next.group[key], summary[key]);
    assert.deepEqual(applyHearing(next, event, selection), next);
    const older = applyHearing(
        next,
        { ...event, id: "earlier", arrivedAt: instant("01") },
        selection,
    );
    assert.equal(older.group.receptionCount, 101);
    assert.equal(older.arrivedAt, instant("01"));
    assert.equal(older.group.firstReceptionId, "earlier");
    const pending = applyHearing(
        older,
        { ...event, arrivedAt: instant("4"), observer: { id: "another" } },
        selection,
    );
    const authoritative = {
        ...row,
        group: { ...row.group, pathCount: 6, full: { ...summary, observerCount: 5 } },
    };
    const merged = mergePendingHearings(authoritative, pending);
    assert.equal(merged.group.pathCount, 6);
    assert.equal(merged.group.full.observerCount, 5);
    assert.equal(merged.group.receptionCount, 101);
    assert.equal(merged.group.fullReceptionCount, 102);
    assert.equal(merged.group.lastArrivedAt, event.arrivedAt);
    assert.equal(merged.group.full.lastArrivedAt, instant("4"));
    assert.equal(merged.arrivedAt, instant("01"));
    assert.equal(merged.group.full.firstReceptionId, "earlier");
    assert.deepEqual(mergePendingHearings(merged, pending), merged);
    for (const filter of [
        { filter: { observerIds: ["another"] } },
        { filter: {}, search: { term: "text" } },
    ]) {
        const unverified = applyHearing(row, event, filter);
        assert.equal(unverified.group.receptionCount, 100);
        assert.equal(unverified.group.full.receptionCount, 101);
    }
    assert.ok(newerGroup(row, older));
    assert.ok(newerGroup({ ...row, id: "b" }, row));
    assert.ok(newerGroup({ ...row, group: undefined }, row));
});

test("displacement is bounded, protects the reading window and cannot override newer facts", () => {
    const previous = Array.from({ length: 200 }, (_, i) => ({ id: String(i) }));
    const protectedIds = new Set(["96", "97", "102", "199"]);
    const latest = { id: "5", count: 19 };
    const next = [latest, previous[5]];
    const retained = reconcileGroups(previous, next, protectedIds);
    assert.equal(retained.length, 32 + protectedIds.size + 1);
    assert.ok([...protectedIds, "95", "98"].every((id) => retained.some((row) => row.id === id)));
    assert.equal(
        retained.find((row) => row.id === "5"),
        latest,
    );
});

test("group refresh replaces facts without moving retained rows or duplicating overlapping pages", () => {
    const first = { id: "A" },
        second = { id: "B" },
        newer = { id: "C" },
        older = { id: "D" };
    const late = { id: "A", arrivedAt: "2026-11-18T10:00:00Z" };
    const previous = [first, second];
    assert.deepEqual(reconcileGroups(previous, [newer, second, second, late, older]), [
        newer,
        late,
        second,
        older,
    ]);
    assert.deepEqual(reconcileGroups(previous, [newer, second]), [newer, first, second]);
    assert.deepEqual(reconcileGroups([], [second, late]), [second, late]);
});

test("legacy reception links and grouped selections use distinct, validated navigation state", () => {
    const reception = "fea00000-0000-4000-8000-000000000001";
    const group = "fea00000-0000-4000-8000-000000000010";
    assert.equal(packetMode({}), "groups");
    assert.equal(packetMode({ reception }), "receptions");
    const selection = {
        group,
        reception,
        path: "102:a1!b2!F1",
        evidence: "all",
        inspect: "reception",
    };
    const validated = validateInvestigationSearch(selection);
    assert.equal(packetMode(validated), "groups");
    assert.equal(validated.path, selection.path);
    for (const invalid of [
        { group, packetMode: "receptions" },
        { group, node: reception },
        { path: "x" },
        { group, path: "\0" },
        { group, inspect: "reception" },
        { group, evidence: "wrong" },
    ])
        assert.throws(() => validateInvestigationSearch(invalid));
});

function reception(id, packet) {
    return {
        id,
        arrivedAt: "2026-11-18T12:00:00Z",
        observer: { id: "reporter", publicKey: "ab".repeat(32) },
        packet,
    };
}

function packet(payload) {
    return {
        __typename: "MeshPacket",
        shortHash: "012345",
        routeType: "TRANSPORT_FLOOD",
        pathPrefixWidth: "ONE_BYTE",
        scopeName: "#transport-scope",
        payload,
    };
}

test("processed hearings fill missing group summaries independently of arrival counts", () => {
    const arrivedAt = "2026-11-18T12:00:00Z";
    const counts = {
        firstArrivedAt: arrivedAt,
        lastArrivedAt: arrivedAt,
        firstReceptionId: "first",
        firstRegionCodes: ["VNO"],
        regionCount: 1,
        routeTypes: ["TRANSPORT_FLOOD"],
        receptionCount: 1,
        observerCount: 1,
        pathCount: 1,
        possibleRepeatCount: 0,
        unknownPathReceptionCount: 0,
    };
    const node = {
        id: "group",
        displayAlias: "G-123",
        payloadType: "ADVERT",
        payloadVersion: 0,
        payload: null,
        summary: counts,
        full: counts,
    };
    const history = groupRow(node);
    const advert = { __typename: "AdvertPayload", type: 4, name: "Tower", role: "REPEATER" };
    const decoded = {
        ...reception("first", packet(advert)),
        sharedPayloadId: node.id,
        region: { code: "VNO" },
    };
    const selection = { filter: { regionCodes: ["VNO"] } };
    const show = (rows, events) => liveGroupRows(rows, events, selection, false, false);
    const [filled] = show([history], [decoded]);
    assert.deepEqual(filled.summary, { name: "Tower", role: "REPEATER" });
    assert.equal(filled.group.receptionCount, 1);
    assert.equal(filled.group.payload, null);
    assert.equal(history.summary, "Summary unavailable");
    assert.deepEqual(
        show([history], [{ ...decoded, region: { code: "KUN" } }])[0].summary,
        history.summary,
    );
    const later = Array.from({ length: 500 }, (_, i) => ({
        ...decoded,
        id: `other-${i}`,
        sharedPayloadId: "another-group",
        region: { code: "KUN" },
    }));
    const [retained] = reconcileGroups([filled], show([history], later));
    assert.deepEqual(retained.summary, filled.summary);
    assert.deepEqual(mergePendingHearings(history, retained).summary, filled.summary);
    assert.equal(reconcileGroups([], [history])[0].summary, history.summary);
    const fresh = groupRow({ ...node, payload: { ...advert, name: "Updated" } });
    assert.deepEqual(show([fresh], [decoded])[0].summary, fresh.summary);
    assert.deepEqual(mergePendingHearings(fresh, retained).summary, fresh.summary);
    const missing = { ...decoded, id: "earlier", packet: packet(null) };
    assert.deepEqual(show([], [decoded, missing])[0].summary, filled.summary);
    const chat = {
        __typename: "GroupTextPayload",
        type: 5,
        chatMessage: { channel: { name: "#lt" }, claimedSenderName: "Ada", text: "Ada: Hello" },
    };
    const text = groupRow({ ...node, payloadType: "GROUP_TEXT" });
    const [message] = show([text], [{ ...decoded, packet: packet(chat) }]);
    assert.deepEqual(message.summary, { channel: "#lt", sender: "Ada", text: "Hello" });
});

test("live groups use observed paths and matching hearings without inventing a group code", () => {
    const first = {
        ...reception("a", { ...packet(null), displayAlias: "WIRE", pathHops: [{ prefix: "ab" }] }),
        region: { code: "VNO" },
        sharedPayloadId: "group",
    };
    const second = { ...first, id: "b", observer: { id: "second" } };
    const other = {
        ...first,
        id: "c",
        region: { code: "KUN" },
        packet: { ...first.packet, pathHops: [] },
    };
    const events = [other, second, first];
    const selection = { filter: { regionCodes: ["VNO"] } };
    const rows = liveGroupRows([], events, selection, false, false);
    assert.equal(rows.length, 1);
    const [row] = rows;
    assert.equal(row.id, "group");
    assert.equal(row.group.provisional, true);
    assert.equal(row.group.displayAlias, undefined);
    assert.equal(row.sharedPayloadId, undefined);
    assert.equal(row.group.firstReceptionId, "a");
    assert.equal(row.group.observerCount, 2);
    assert.equal(row.group.receptionCount, 2);
    assert.equal(row.group.fullReceptionCount, 3);
    assert.equal(row.group.pathCount, 1);
    assert.equal(row.group.fullPathCount, 2);
    const coded = {
        ...second,
        packet: { ...second.packet, sharedPayload: { id: "group", displayAlias: "G-123" } },
    };
    const [live] = liveGroupRows([], [other, coded, first], selection, false, false);
    assert.equal(live.group.displayAlias, "G-123");
    assert.equal(live.code, "G-123");
    assert.equal(receptionRow(coded).code, "WIRE");
    const mismatch = { ...coded, sharedPayloadId: "different" };
    const [uncoded] = liveGroupRows([], [mismatch], selection, false, false);
    assert.equal(uncoded.group.displayAlias, undefined);
    const wider = { ...other, id: "d", packet: { ...other.packet, pathPrefixWidth: "TWO_BYTES" } };
    assert.equal(
        liveGroupRows([], [wider, other], { filter: {} }, false, false)[0].group.pathCount,
        2,
    );
    assert.deepEqual(
        liveGroupRows([], events, { filter: { arrivedFrom: first.arrivedAt } }, false, false),
        [],
    );
    assert.deepEqual(liveGroupRows([], [other], selection, false, false), []);
    assert.deepEqual(
        liveGroupRows([], events, { filter: {}, search: { term: "x" } }, false, false),
        [],
    );
    const saved = { ...row, group: { ...row.group, provisional: false, displayAlias: "G-1" } };
    const overlap = liveGroupRows([saved], events, selection, false, false);
    assert.equal(overlap.length, 1);
    assert.equal(overlap[0].group.displayAlias, "G-1");
    assert.equal(overlap[0].group.fullReceptionCount, 3);
    const standalone = {
        ...first,
        id: "earlier",
        arrivedAt: "2026-11-18T11:00:00Z",
        sharedPayloadId: null,
    };
    assert.deepEqual(liveGroupRows([saved], [standalone], selection, false, true), [saved]);
    assert.equal(liveGroupRows([saved], [standalone], selection, false, false)[1].id, "earlier");
});

test("selected summary fields reach the real history and live row mappers", async (t) => {
    const node = reception(
        "reception",
        packet({ __typename: "AckPayload", type: 3, checksumHex: "00000000" }),
    );
    const advert = reception(
        "advert",
        packet({ __typename: "AdvertPayload", type: 4, name: "Hilltop", role: "REPEATER" }),
    );
    const chat = reception(
        "chat",
        packet({
            __typename: "GroupTextPayload",
            type: 5,
            channelHash: "d9",
            chatMessage: {
                channel: { name: "#test" },
                claimedSenderName: "Ąžuolas",
                text: "Ąžuolas: Hello",
            },
        }),
    );
    t.mock.method(globalThis, "fetch", async (url, init) => {
        assert.equal(url.href, "http://127.0.0.1:5173/graphql");
        const { query, variables } = JSON.parse(init.body);
        const document = parse(query);
        assert.deepEqual(validate(schema, document), []);
        const result = await execute({
            schema,
            document,
            variableValues: variables,
            rootValue: {
                meshPacketReceptions: {
                    edges: [{ node }, { node: advert }, { node: chat }],
                    pageInfo: { hasPreviousPage: false, hasNextPage: false },
                },
            },
        });
        assert.equal(result.errors, undefined);
        return Response.json(result);
    });
    globalThis.location = { origin: "http://127.0.0.1:5173" };
    t.after(() => delete globalThis.location);

    const history = await readReceptionPage({}, { after: null }, AbortSignal.timeout(1000));
    assert.equal(history.rows[0].summary, "Checksum 00000000");
    assert.deepEqual(history.rows[1].summary, { role: "REPEATER", name: "Hilltop" });
    assert.deepEqual(history.rows[2].summary, {
        channel: "#test",
        sender: "Ąžuolas",
        text: "Hello",
    });
    for (const document of [
        LivePacketReceptionsDocument,
        GroupOverviewDocument,
        GroupMapPageDocument,
        GroupMapAssessmentsDocument,
        PacketReceptionOverviewDocument,
        PacketGroupDocument,
        PacketGroupHistoryDocument,
        PacketGroupHistogramDocument,
        GroupReceptionsDocument,
        GroupPathsDocument,
        GroupRegionsDocument,
    ]) {
        assert.deepEqual(validate(schema, document), []);
    }
    const pathAssessment = {
        pathKind: "FLOOD_HISTORY",
        status: "RESOLVED",
        hops: [
            {
                position: 0,
                prefix: "ab",
                outcome: "RESOLVED",
                selectedCandidate: { nodeId: "relay" },
            },
        ],
    };
    const live = await execute({
        schema,
        document: LivePacketReceptionsDocument,
        rootValue: {
            meshPacketReceptionProcessed: {
                ...chat,
                pathAssessment,
                packet: {
                    ...chat.packet,
                    pathHops: [{ prefix: "ab" }],
                    sharedPayload: { id: "group", displayAlias: "G-123" },
                },
            },
        },
    });
    assert.equal(live.errors, undefined);
    const received = live.data.meshPacketReceptionProcessed;
    assert.deepEqual(structuredClone(received.pathAssessment), pathAssessment);
    assert.equal(received.packet.pathHops[0].prefix, "ab");
    assert.deepEqual(structuredClone(received.packet.sharedPayload), {
        id: "group",
        displayAlias: "G-123",
    });
    assert.equal(received.observer.publicKey, chat.observer.publicKey);
    assert.deepEqual(
        packetDisplayRows(
            history.rows,
            [live.data.meshPacketReceptionProcessed],
            new Map(),
            false,
            () => true,
        ).rows,
        [history.rows[2], history.rows[0], history.rows[1]],
    );
});

test("groups and individual receptions carry the same packet summary destinations", async () => {
    const summary = {
        firstArrivedAt: "2026-11-18T12:00:00Z",
        lastArrivedAt: "2026-11-18T12:00:00Z",
        firstReceptionId: "first",
        receptionCount: 1,
        pathCount: 1,
        unknownPathReceptionCount: 0,
        possibleRepeatCount: 0,
        observerCount: 1,
        regionCount: 1,
        firstRegionCodes: ["VNO"],
        routeTypes: ["FLOOD"],
    };
    const advert = {
        __typename: "AdvertPayload",
        type: 4,
        role: "REPEATER",
        name: "Hilltop",
        publicKey: "ab".repeat(32),
        signatureStatus: "VERIFIED",
    };
    const chat = {
        __typename: "GroupTextPayload",
        type: 5,
        channelHash: "d9",
        chatMessage: {
            id: "message",
            channel: { id: "channel", name: "#test" },
            claimedSenderName: "Ada",
            text: "Ada: Hello",
        },
    };
    for (const payload of [advert, chat]) {
        const result = await execute({
            schema,
            document: PacketReceptionOverviewDocument,
            variableValues: { id: "rx" },
            rootValue: {
                minimumHopPrefixBytes: 2,
                meshPacketReceptionById: {
                    ...reception("rx", {
                        ...packet(payload),
                        id: "p",
                        pathPrefixWidth: "ONE_BYTE",
                    }),
                    __typename: "MeshPacketReception",
                    observer: null,
                },
            },
        });
        assert.equal(result.errors, undefined);
        assert.deepEqual(
            structuredClone(result.data.meshPacketReceptionById.packet.payload),
            payload,
        );
    }
    const groups = [advert, chat].map((payload, i) => ({
        __typename: "MeshPacketGroup",
        id: `group-${i}`,
        displayAlias: `G-${i}`,
        payloadType: i ? "GROUP_TEXT" : "ADVERT",
        payloadVersion: 0,
        payload,
        summary,
    }));
    const rootValue = {
        meshPacketGroups: {
            edges: groups.map((node) => ({ node })),
            pageInfo: { hasPreviousPage: false, hasNextPage: false },
        },
    };
    for (const includeSummary of [true, false]) {
        const result = await execute({
            schema,
            document: PacketGroupHistoryDocument,
            variableValues: { filter: {}, includeSummary },
            rootValue,
        });
        assert.equal(result.errors, undefined);
        const [ad, message] = result.data.meshPacketGroups.edges.map(
            ({ node }) => groupRow(node).group.payload,
        );
        assert.equal(ad.publicKey, includeSummary ? advert.publicKey : undefined);
        assert.equal(ad.signatureStatus, includeSummary ? "VERIFIED" : undefined);
        assert.equal(message.chatMessage.id, includeSummary ? "message" : undefined);
        assert.equal(message.chatMessage.channel.id, includeSummary ? "channel" : undefined);
        assert.equal(message.chatMessage.channel.name, "#test");
    }
});

test("decoded chat uses only the linked channel and doesn't infer a sender from text", () => {
    const summary = (channel, claimedSenderName, text) =>
        receptionRow(
            reception(
                "chat",
                packet({
                    __typename: "GroupTextPayload",
                    type: 5,
                    channelHash: "d9",
                    chatMessage: { channel, claimedSenderName, text },
                }),
            ),
        ).summary;
    const channel = { name: "#test" };
    assert.deepEqual(summary(channel, "Ada", "Hello"), {
        channel: "#test",
        sender: "Ada",
        text: "Hello",
    });
    assert.deepEqual(summary(channel, "Ada", "Bob: Hello"), {
        channel: "#test",
        sender: "Ada",
        text: "Bob: Hello",
    });
    assert.deepEqual(summary(channel, null, "Status: ready"), {
        channel: "#test",
        sender: null,
        text: "Status: ready",
    });
    assert.deepEqual(summary(null, "Ada", "Ada: Hello"), {
        channel: null,
        sender: "Ada",
        text: "Hello",
    });
});

test("reception detail keeps the reporting observer separate from its advertised node", async () => {
    const publicKey = "ca".repeat(32);
    const tower = { id: "tower", name: "Tower", publicKey, role: "REPEATER" };
    for (const matchingNode of [tower, null, { ...tower, role: null, name: null }]) {
        const observer = { id: "reporter", name: "Radio", publicKey, matchingNode };
        const result = await execute({
            schema,
            document: PacketReceptionOverviewDocument,
            variableValues: { id: "rx" },
            rootValue: {
                minimumHopPrefixBytes: 2,
                meshPacketReceptionById: {
                    ...reception("rx", { __typename: "MeshPacketDecodeError", message: "Failed" }),
                    __typename: "MeshPacketReception",
                    observer,
                },
            },
        });
        assert.equal(result.errors, undefined);
        const reported = result.data.meshPacketReceptionById.observer;
        assert.equal(reported.name, "Radio");
        assert.equal(reported.publicKey, publicKey);
        if (!matchingNode) {
            assert.equal(reported.matchingNode, null);
            continue;
        }
        assert.deepEqual({ ...reported.matchingNode }, matchingNode);
        assert.deepEqual(
            advertSummary(reported.matchingNode, "Unnamed node"),
            matchingNode === tower
                ? { name: "Tower", role: "REPEATER" }
                : { name: "Unnamed node", role: "NONE" },
        );
    }
});

test("each decoded payload summarizes its own facts without repeating Type", () => {
    const cases = [
        [
            "RequestPayload",
            0,
            { sourceHash: "00", destinationHash: "bb" },
            "Source 00 · Destination bb",
        ],
        ["ResponsePayload", 1, { sourceHash: null, destinationHash: "bb" }, "Destination bb"],
        ["TextPayload", 2, { sourceHash: "aa", destinationHash: null }, "Source aa"],
        ["PathPayload", 8, { sourceHash: null, destinationHash: null }, ""],
        ["AckPayload", 3, { checksumHex: null }, ""],
        [
            "AdvertPayload",
            4,
            { role: "REPEATER", name: "Hilltop" },
            { role: "REPEATER", name: "Hilltop" },
        ],
        ["AdvertPayload", 4, { role: "RESERVED5", name: null }, { role: "NONE", name: undefined }],
        ["AdvertPayload", 4, { role: null, name: " " }, { role: "NONE", name: undefined }],
        ["GroupTextPayload", 5, { channelHash: "23" }, "Group text · channel hash 23"],
        ["GroupTextPayload", 5, { channelHash: null }, "Group text"],
        ["GroupDataPayload", 6, { channelHash: "00" }, "Channel hash 00"],
        ["AnonymousRequestPayload", 7, { destinationHash: "aa" }, "Destination aa"],
        ["TracePayload", 9, { tag: 0 }, "Tag 0"],
        ["TracePayload", 9, { tag: null }, ""],
        ["MultipartPayload", 10, { payloadType: 0, remaining: 0 }, "Inner: Request · 0 remaining"],
        ["MultipartPayload", 10, { payloadType: null, remaining: 2 }, "2 remaining"],
        ["MultipartPayload", 10, { payloadType: 2, remaining: null }, "Inner: Text"],
        [
            "ControlPayload",
            11,
            { subtype: "DISCOVERY_REQUEST", discovery: { tag: 0 } },
            "Discovery request · Tag 0",
        ],
        [
            "ControlPayload",
            11,
            { subtype: "DISCOVERY_RESPONSE", discovery: { tag: "4294967295" } },
            "Discovery response · Tag 4294967295",
        ],
        ["ControlPayload", 11, { subtype: "UNKNOWN", discovery: null }, "Unknown subtype"],
        ["ControlPayload", 11, { subtype: null, discovery: null }, ""],
        ["Reserved12Payload", 12, {}, ""],
        ["Reserved13Payload", 13, {}, ""],
        ["Reserved14Payload", 14, {}, ""],
        ["RawCustomPayload", 15, {}, ""],
    ];
    for (const [__typename, type, fields, expected] of cases) {
        const row = receptionRow(reception("reception", packet({ __typename, type, ...fields })));
        assert.equal(row.packetType, `0x${type.toString(16).padStart(2, "0").toUpperCase()}`);
        assert.deepEqual(row.summary, expected, __typename);
    }
});

test("the server's packet decode error is distinct from a missing payload projection", () => {
    const message = "No decoded packet is available for this reception.";
    assert.equal(
        receptionRow(reception("one", packet(null))).summary,
        "Payload details unavailable",
    );
    assert.equal(
        receptionRow(reception("two", { __typename: "MeshPacketDecodeError", message })).summary,
        message,
    );
});
