import assert from "node:assert/strict";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { createServer } from "vite";

async function setup(t) {
    const vite = await createServer({
        root: fileURLToPath(new URL("../", import.meta.url)),
        configFile: false,
        server: { middlewareMode: true, hmr: false, ws: false, watch: null },
        optimizeDeps: { noDiscovery: true },
    });
    t.after(() => vite.close());
    const flow = await vite.ssrLoadModule("/src/components/map/map-preview-flow.ts");
    let now = 0;
    let tick;
    t.mock.method(performance, "now", () => now);
    globalThis.requestAnimationFrame = (callback) => {
        tick = callback;
        return 1;
    };
    globalThis.cancelAnimationFrame = () => {
        tick = undefined;
    };
    globalThis.window = globalThis;
    t.after(() => {
        delete globalThis.requestAnimationFrame;
        delete globalThis.cancelAnimationFrame;
        delete globalThis.window;
    });
    return {
        ...flow,
        advance(time) {
            now = time;
            tick?.(time);
        },
        animating: () => !!tick,
    };
}

test("a moving packet trail updates on each available display frame", async (t) => {
    const { playPreviewFlow, advance, animating } = await setup(t);
    const trailEnds = [];
    const stop = playPreviewFlow(
        {
            async setData({ features }) {
                const trail = features.find(({ properties }) => properties.kind === "trail");
                if (trail) trailEnds.push(trail.geometry.coordinates.at(-1)[0]);
            },
        },
        [
            {
                id: "route",
                stops: [
                    { id: "a", coordinates: [23, 54] },
                    { id: "b", coordinates: [24, 54] },
                ],
            },
        ],
        { mode: "once", hopMs: 1400, reduced: false },
        () => assert.fail("Playback ended early"),
        assert.fail,
    );
    try {
        for (let frame = 1; frame <= 60; frame++) {
            advance((frame * 1000) / 60);
        }
        assert.equal(trailEnds.length, 60);
        assert.ok(trailEnds.every((value, index) => index === 0 || value > trailEnds[index - 1]));
        assert.equal(trailEnds.at(-1), 23 + 1000 / 1400);
    } finally {
        stop();
    }
    assert.equal(animating(), false);
});

test("live traffic bursts let moving packets arrive before reusing a slot", async (t) => {
    const { playLiveFlows, maxActiveRoutes, advance } = await setup(t);
    globalThis.matchMedia = () => Object.assign(new EventTarget(), { matches: false });
    t.after(() => {
        delete globalThis.matchMedia;
    });
    let send, frame;
    const stop = playLiveFlows(
        (data) => {
            frame = data.features;
        },
        (accept) => {
            send = (id) =>
                accept([
                    {
                        id,
                        stops: [
                            { id: "a", coordinates: [23, 54] },
                            { id: "b", coordinates: [24, 54] },
                            { id: "c", coordinates: [25, 54] },
                        ],
                    },
                ]);
            return () => {};
        },
    );
    try {
        send("first");
        for (let i = 1; i <= 25; i++) {
            advance(i * 40);
            send(`burst-${i}`);
        }
        advance(1950);
        assert.ok(
            frame.some(
                ({ properties, geometry }) =>
                    properties.route === "first" &&
                    properties.kind === "arrival" &&
                    geometry.coordinates[0] === 25,
            ),
        );
        assert.equal(
            new Set(frame.map(({ properties }) => properties.route)).size,
            maxActiveRoutes,
        );
        advance(4100);
        assert.deepEqual(frame, []);
        send("fresh");
        // A 240 Hz display gets a new head position on every tick, not a 60 Hz cap.
        let longitude = 23;
        for (let i = 1; i <= 24; i++) {
            advance(4100 + (i * 1000) / 240);
            const head = frame.find(({ properties }) => properties.kind === "head");
            assert.ok(head.geometry.coordinates[0] > longitude);
            longitude = head.geometry.coordinates[0];
        }
        assert.equal(longitude, 23 + 100 / 950);
        assert.deepEqual([...new Set(frame.map(({ properties }) => properties.route))], ["fresh"]);
    } finally {
        stop();
    }
});
