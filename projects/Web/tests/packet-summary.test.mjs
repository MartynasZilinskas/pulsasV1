import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { buildSchema, execute, parse, validate } from "graphql";
import {
    LivePacketReceptionsDocument,
    PacketOtherHearingsDocument,
    PacketReceptionOverviewDocument,
} from "../src/generated/graphql.ts";
import { receptionRow, readReceptionPage } from "../src/receptions/packet-data.ts";
import { packetDisplayRows } from "../src/receptions/live-packet-receptions.ts";

const schema = buildSchema(
    readFileSync(new URL("../graphql/gateway.graphql", import.meta.url), "utf8"),
);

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
        PacketReceptionOverviewDocument,
        PacketOtherHearingsDocument,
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
