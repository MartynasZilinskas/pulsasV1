import assert from "node:assert/strict";
import test from "node:test";
import { interpretPath, pathCandidateName } from "../src/components/packets/path-investigation.ts";

const source = { name: "Source", coordinates: [0, 0] };
const observer = { name: "Observer", coordinates: [0, 3] };
const first = { publicKey: "ab01", coordinates: [0, 1] };
const second = { publicKey: "ab02", coordinates: [0, 2] };
const unlocated = { publicKey: "ab03" };
const hop = {
    id: "0",
    prefix: "ab",
    candidates: [second, first, unlocated],
    preferredPublicKey: first.publicKey,
};

test("the picker never uses the reception's public-key fallback as a node name", () => {
    assert.equal(pathCandidateName({ ...first, name: " AB01 " }), "Unnamed node");
    assert.equal(pathCandidateName({ ...first, name: " " }), "Unnamed node");
    assert.equal(pathCandidateName({ ...first, name: "North relay" }), "North relay");
});

test("the backend preference wins over list order, independently at each repeated prefix", () => {
    const path = { source, hops: [hop, { ...hop, id: "1" }], observer };
    const choices = new Map([["1", second.publicKey]]);
    const route = interpretPath(path, choices);
    assert.deepEqual(
        route.steps.map(({ active, manual }) => [active, manual]),
        [
            [first, false],
            [second, true],
        ],
    );
    assert.equal(route.minimum, false);
    assert.ok(Math.abs(route.totalKm - 333.585) < 0.001);
    for (const leg of [...route.steps.map((step) => step.legKm), route.observerLegKm])
        assert.ok(Math.abs(leg - 111.195) < 0.001);

    const reset = interpretPath(path, new Map());
    assert.equal(reset.steps[1].active, first);
    assert.equal(reset.steps[1].legKm, 0);
});

test("consecutive gaps count once towards the minimum, never as individual legs", () => {
    const path = {
        source,
        hops: [hop, { id: "1", prefix: "cd", candidates: [] }, { ...hop, id: "2" }],
        observer,
    };
    const route = interpretPath(path, new Map([["0", unlocated.publicKey]]));
    assert.equal(route.steps[0].active, unlocated);
    assert.equal(route.minimum, true);
    assert.deepEqual(
        route.steps.map((step) => step.legKm),
        [undefined, undefined, undefined],
    );
    assert.ok(Math.abs(route.observerLegKm - 222.39) < 0.001);
    assert.ok(Math.abs(route.totalKm - 333.585) < 0.001);
});

test("switching to a detour changes both neighboring legs without changing the preference", () => {
    const path = { source, hops: [hop], observer: { coordinates: [0, 1] } };
    const detour = interpretPath(path, new Map([[hop.id, second.publicKey]]));
    assert.ok(Math.abs(detour.steps[0].legKm - 222.39) < 0.001);
    assert.ok(Math.abs(detour.observerLegKm - 111.195) < 0.001);
    assert.ok(Math.abs(detour.totalKm - 333.585) < 0.001);
    const automatic = interpretPath(path, new Map());
    assert.ok(Math.abs(automatic.totalKm - 111.195) < 0.001);
    assert.equal(automatic.observerLegKm, 0);
});

test("a missing endpoint limits the estimate; a single point cannot give a distance", () => {
    const path = { hops: [hop], observer };
    const route = interpretPath(path, new Map([[hop.id, "no-longer-available"]]));
    assert.equal(route.steps[0].manual, false);
    assert.equal(route.minimum, true);
    assert.ok(Math.abs(route.totalKm - 222.39) < 0.001);
    assert.equal(interpretPath({ hops: [hop] }, new Map()).totalKm, undefined);
    const absent = interpretPath(
        { ...path, hops: [{ ...hop, preferredPublicKey: undefined }] },
        new Map(),
    );
    assert.equal(absent.steps[0].active, undefined);
    assert.equal(absent.totalKm, undefined);
});

test("uses the short arc across the antimeridian and accounts for latitude", () => {
    const path = {
        source: { coordinates: [179, 60] },
        hops: [],
        observer: { coordinates: [-179, 60] },
    };
    assert.ok(Math.abs(interpretPath(path, new Map()).totalKm - 111.191) < 0.001);
});
