import assert from "node:assert/strict";
import { test } from "node:test";
import { groupGeography } from "../src/routes/map/group-geography.ts";

const anchors = new Map(
    [..."ABCDOS"].map((id, index) => [
        id,
        { id, name: id, coordinates: [index, 52], publicKey: id.toLowerCase() },
    ]),
);
const edge = (id, pathKey, packet = {}) => ({
    pathKey,
    node: {
        id,
        arrivedAt: "2026-11-20T14:00:00Z",
        observer: { name: "Listener", publicKey: "O" },
        packet: {
            routeType: "FLOOD",
            pathHops: [...pathKey].map((prefix) => ({ prefix })),
            payload: { __typename: "AdvertPayload", signatureStatus: "VERIFIED", publicKey: "S" },
            ...packet,
        },
    },
});
const route = (prefixes, selected = prefixes) => ({
    pathKind: "FLOOD_HISTORY",
    status: "PARTIAL",
    hops: [...prefixes].map((prefix, position) => ({
        position,
        prefix,
        outcome: selected[position] === "?" ? "AMBIGUOUS" : "RESOLVED",
        selectedCandidate: { nodeId: selected[position] },
    })),
});

test("eleven receptions preserve four histories and count six distinct A → B supporters", () => {
    const rows = ["ABD", "ABD", "ABD", "ABD", "ACD", "ACD", "ACD", "AB", "AB", "", ""].map(
        (key, i) => edge(String(i), key),
    );
    const assessments = new Map(rows.map(({ node, pathKey }) => [node.id, route(pathKey)]));
    const { paths, segments, scene } = groupGeography(rows, assessments, anchors, "AB");
    assert.equal(paths.size, 4);
    const support = (id) => segments.find((segment) => segment.id === id)?.support;
    assert.deepEqual(
        support("A>B").map((item) => item.pathKey),
        ["ABD", "ABD", "ABD", "ABD", "AB", "AB"],
    );
    assert.equal(support("D>O").length, 7);
    assert.equal(support("S>A").length, 9);
    assert.equal(support("S>O"), undefined);
    assert.equal(scene.paths.find((line) => line.id === "A>C").confidence, "weak");
    assert.equal(scene.paths.find((line) => line.id === "A>B").confidence, "strong");
    const isolated = groupGeography(rows, assessments, anchors, "AB", true);
    assert.deepEqual(
        isolated.segments.map((item) => [item.id, item.support.length]),
        [
            ["S>A", 2],
            ["A>B", 2],
            ["B>O", 2],
        ],
    );
});

test("conflicts retain both resolutions; no bridging or repeated, direct, TRACE or unsupported edges", () => {
    const rows = [
        edge("first", "ABC"),
        edge("second", "ABC"),
        edge("ambiguous", "ABC"),
        edge("missing", "ABC"),
        edge("unlocated", "ABC"),
        edge("loop", "ABAB"),
        edge("trace", "ABC", { payload: { __typename: "TracePayload" } }),
        edge("direct", "ABC", { routeType: "DIRECT" }),
        edge("unsupported", "ABC"),
        edge("none", "ABC"),
    ];
    const assessments = new Map(rows.map(({ node, pathKey }) => [node.id, route(pathKey)]));
    assessments.set("second", route("ABC", "ADC"));
    assessments.set("ambiguous", route("ABC", "A?C"));
    assessments.get("missing").hops.splice(1, 1);
    assessments.set("unlocated", route("ABC", "AXC"));
    assessments.get("unsupported").status = "UNSUPPORTED_WIDTH";
    assessments.set("none", null);
    const { segments, paths } = groupGeography(rows, assessments, anchors);
    const supporters = (key) => segments.find((s) => s.id === key)?.support.map((item) => item.id);
    assert.deepEqual(supporters("A>B"), ["first", "loop"]);
    assert.deepEqual(supporters("A>D"), ["second"]);
    assert.deepEqual(supporters("B>A"), ["loop"]);
    assert.equal(supporters("A>C"), undefined);
    assert.match(paths.get("ABC").notes.join(" "), /Conflicting assessments at hop 2/);
    assert.deepEqual(supporters("C>O"), ["first", "second", "ambiguous", "missing", "unlocated"]);
});
