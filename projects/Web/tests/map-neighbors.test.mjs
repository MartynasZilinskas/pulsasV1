import assert from "node:assert/strict";
import { test } from "node:test";
import { neighborLines } from "../src/routes/map/map-neighbors.ts";

const anchors = new Map([..."ABCDEF"].map((id, i) => [id, { coordinates: [i, 54] }]));
const links = ["AB", "BA", "AB", "CA", "AD", "EA", "EF", "AX", "AA"].map(([fromId, toId]) => ({
    fromId,
    toId,
}));

test("On draws one line per located pair, preserving direction and excluding self links", () => {
    const lines = neighborLines(links, anchors, "on", "A");
    assert.deepEqual(
        lines.map((line) => line.id),
        ["A>B", "C>A", "A>D", "E>A", "E>F"],
    );
    assert.deepEqual(
        lines.map((line) => line.bidirectional),
        [true, false, false, false, false],
    );
    assert.deepEqual(lines[1].coordinates, [
        [2, 54],
        [0, 54],
    ]);
});

test("Selected follows either endpoint beyond the three detail cards; Off always clears", () => {
    const selected = (id) => neighborLines(links, anchors, "selected", id).map((line) => line.id);
    assert.deepEqual(selected("A"), ["A>B", "C>A", "A>D", "E>A"]);
    assert.deepEqual(selected("F"), ["E>F"]);
    assert.deepEqual(selected(), []);
    assert.deepEqual(neighborLines(links, anchors, "off", "A"), []);
});
