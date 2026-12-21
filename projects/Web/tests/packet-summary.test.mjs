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
    PacketGroupsByIdsDocument,
    PacketGroupHistoryDocument,
    PacketGroupHistogramDocument,
    GroupReceptionsDocument,
    GroupPathsDocument,
    GroupRegionsDocument,
    GroupObserversDocument,
    PacketReceptionOverviewDocument,
} from "../src/generated/graphql.ts";
import { advertSummary, receptionRow, readReceptionPage } from "../src/receptions/packet-data.ts";
import { packetDisplayRows } from "../src/receptions/live-packet-receptions.ts";
import { applyHearing, newerGroup, reconcileGroups } from "../src/receptions/packet-groups.ts";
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
    return { id, arrivedAt: "2026-11-18T12:00:00Z", observer: { id: "reporter" }, packet };
}

function packet(payload) {
    return {
        __typename: "MeshPacket",
        shortHash: "012345",
        routeType: "TRANSPORT_FLOOD",
        scopeName: "#transport-scope",
        payload,
    };
}

test("selected summary fields reach the real history and live row mappers", async (t) => {
    const node = reception(
        "reception",
        packet({ __typename: "AckPayload", type: 3, checksumHex: "00000000" }),
    );
    const advert = reception(
        "advert",
        packet({ __typename: "AdvertPayload", type: 4, name: "Hilltop", role: "REPEATER" }),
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
                    edges: [{ node }, { node: advert }],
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
    for (const document of [
        LivePacketReceptionsDocument,
        GroupOverviewDocument,
        GroupMapPageDocument,
        GroupMapAssessmentsDocument,
        PacketReceptionOverviewDocument,
        PacketGroupDocument,
        PacketGroupsByIdsDocument,
        PacketGroupHistoryDocument,
        PacketGroupHistogramDocument,
        GroupReceptionsDocument,
        GroupPathsDocument,
        GroupRegionsDocument,
        GroupObserversDocument,
    ]) {
        assert.deepEqual(validate(schema, document), []);
    }
    const live = await execute({
        schema,
        document: LivePacketReceptionsDocument,
        rootValue: { meshPacketReceptionProcessed: advert },
    });
    assert.equal(live.errors, undefined);
    assert.deepEqual(
        packetDisplayRows(
            history.rows,
            [live.data.meshPacketReceptionProcessed],
            new Map(),
            false,
            () => true,
        ).rows,
        [history.rows[1], history.rows[0]],
    );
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
