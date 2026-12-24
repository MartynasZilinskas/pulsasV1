import assert from "node:assert/strict";
import { test } from "node:test";
import { groupGeography } from "../src/routes/map/group-geography.ts";
import { branchColor, pathBranches } from "../src/receptions/path-branches.ts";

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
            pathPrefixWidth: "ONE_BYTE",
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
    const { paths, segments, scene } = groupGeography(rows, assessments, anchors, 1);
    assert.equal(paths.size, 4);
    const support = (id) => segments.find((segment) => segment.id === id)?.support;
    assert.deepEqual(
        support("A>B").map((item) => item.pathKey),
        ["ABD", "ABD", "ABD", "ABD", "AB", "AB"],
    );
    assert.equal(support("D>O").length, 7);
    assert.equal(support("S>A").length, 9);
    assert.equal(support("S>O"), undefined);
    assert.ok(scene.paths.every((line) => line.confidence === "strong"));
    const isolated = groupGeography(rows, assessments, anchors, 1, "AB");
    assert.deepEqual(
        isolated.segments.map((item) => [item.id, item.support.length]),
        [
            ["S>A", 2],
            ["A>B", 2],
            ["B>O", 2],
        ],
    );
});

test("selecting a branch keeps its color and hides other paths and their markers", () => {
    const rows = [edge("1", "ABD"), edge("2", "ACD"), edge("3", "ACD")];
    const assessments = new Map(rows.map(({ node, pathKey }) => [node.id, route(pathKey)]));
    const pending = groupGeography(rows, new Map([["2", route("ACD")]]), anchors, 1);
    const all = groupGeography(rows, assessments, anchors, 1);
    const left = all.paths.get("ABD").branch;
    const right = all.paths.get("ACD").branch;
    assert.ok(left >= 0 && right >= 0 && left !== right);
    assert.equal(pending.paths.get("ACD").branch, right);
    const refreshed = pathBranches(
        ["AB", "ACD", "ABD"],
        pathBranches(rows.map((row) => row.pathKey)),
    );
    assert.equal(refreshed.get("ABD"), left);
    assert.equal(refreshed.get("ACD"), right);
    assert.equal(new Set(refreshed.values()).size, 3);
    const branch = (map, id) => map.scene.paths.find((line) => line.id === id)?.branch;
    assert.equal(branch(all, "S>A"), -1);
    assert.equal(branch(all, "D>O"), -1);
    assert.equal(branch(all, "A>B"), left);
    assert.equal(branch(all, "B>D"), left);
    assert.equal(branch(all, "A>C"), right);
    assert.equal(branch(all, "C>D"), right);
    assert.equal(all.scene.markers.find((marker) => marker.id === "C").branch, right);
    assert.equal(all.scene.markers.find((marker) => marker.id === "A").branch, -1);
    for (const [selected, color] of [
        ["ABD", left],
        ["ACD", right],
    ]) {
        const focused = groupGeography(rows, assessments, anchors, 1, selected);
        assert.deepEqual(
            focused.mappedPaths,
            new Map([
                ["ABD", branchColor(left)],
                ["ACD", branchColor(right)],
            ]),
        );
        assert.equal(branch(focused, "S>A"), color);
        assert.equal(branch(focused, "D>O"), color);
        assert.deepEqual(
            focused.scene.paths.map((line) => line.id),
            ["S>A", `A>${selected[1]}`, `${selected[1]}>D`, "D>O"],
        );
        assert.ok(focused.scene.paths.every((line) => line.branch === color));
        assert.ok(focused.scene.markers.every((marker) => marker.branch === color));
        assert.deepEqual(
            new Set(focused.scene.markers.map((marker) => marker.id)),
            new Set(`S${selected}O`),
        );
    }
    assert.deepEqual(groupGeography(rows, assessments, anchors, 1, "unloaded").scene, {
        paths: [],
        markers: [],
    });
});

test("long paths use one color each, including after the first eight branches", () => {
    const keys = Array.from({ length: 64 }, (_, i) => `path-${i}`);
    const branches = pathBranches(keys);
    for (const [width, length] of [
        [1, 64],
        [2, 32],
    ]) {
        const key = keys[length - 1];
        const hops = Array.from({ length }, (_, position) => {
            const prefix = position.toString(16).padStart(2 * width, "0");
            return { position, prefix, outcome: "RESOLVED", selectedCandidate: { nodeId: prefix } };
        });
        const points = new Map(
            hops.map(({ prefix, position }) => [
                prefix,
                {
                    id: prefix,
                    publicKey: prefix,
                    name: prefix,
                    coordinates: [position, 52],
                },
            ]),
        );
        const rows = [
            edge("long", key, {
                pathHops: hops,
                pathPrefixWidth: width === 1 ? "ONE_BYTE" : "TWO_BYTES",
            }),
        ];
        const assessments = new Map([["long", { ...route(""), hops }]]);
        const { scene, mappedPaths } = groupGeography(
            rows,
            assessments,
            points,
            width,
            key,
            branches,
        );
        assert.equal(scene.paths.length, length - 1);
        assert.equal(scene.markers.length, length);
        assert.ok([...scene.paths, ...scene.markers].every((item) => item.branch === length - 1));
        assert.deepEqual(mappedPaths.get(key), branchColor(length - 1));
    }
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
    const { segments, paths } = groupGeography(rows, assessments, anchors, 1);
    const supporters = (key) => segments.find((s) => s.id === key)?.support.map((item) => item.id);
    assert.deepEqual(supporters("A>B"), ["first", "loop"]);
    assert.deepEqual(supporters("A>D"), ["second"]);
    assert.deepEqual(supporters("B>A"), ["loop"]);
    assert.equal(supporters("A>C"), undefined);
    assert.match(paths.get("ABC").notes.join(" "), /Conflicting assessments at hop 2/);
    assert.deepEqual(supporters("C>O"), ["first", "second", "ambiguous", "missing", "unlocated"]);
});

test("hop policy preserves the recorded route and full-key endpoints but not inferred relays", () => {
    const rows = [edge("old", "AB", { pathHops: [{ prefix: "aa" }, { prefix: "bb" }] })];
    const stored = route("AB");
    stored.hops[0].prefix = "aa";
    stored.hops[1].prefix = "bb";
    const assessments = new Map([["old", stored]]);
    const map = (minimum) => groupGeography(rows, assessments, anchors, minimum);
    assert.equal(map(1).segments.length, 3);
    assert.deepEqual(map(null).segments, []);
    function assertExcluded(minimum) {
        const { scene, paths, segments, mappedPaths } = map(minimum);
        assert.equal(paths.get("AB").label, "aa → bb");
        assert.match(paths.get("AB").notes.join(" "), /Excluded by policy/);
        assert.deepEqual(
            scene.markers.map((marker) => marker.id),
            ["S", "O"],
        );
        assert.deepEqual(scene.paths, []);
        assert.deepEqual(segments, []);
        assert.equal(mappedPaths.size, 0);
    }
    assertExcluded(2);
    stored.status = "POLICY_EXCLUDED";
    assertExcluded(1);
    stored.status = "PARTIAL";
    stored.hops[0].outcome = "POLICY_EXCLUDED";
    assertExcluded(1);
});
