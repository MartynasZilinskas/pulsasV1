import assert from "node:assert/strict";
import { test } from "node:test";
import { readSimulatedObservers } from "../src/routes/observers/simulated-status.ts";

const observer = {
    publicKey: "ab".repeat(32),
    name: "Generator A",
    region: "KUN",
    model: "Test radio",
    firmwareVersion: "1.2.3",
    timestamp: "2026-12-01T10:00:00Z",
    state: "stale",
};

test("simulated observer snapshots use only the local status route and preserve generator states", async (t) => {
    const { signal } = new AbortController();
    let rows = [];
    t.mock.method(globalThis, "fetch", async (url, options) => {
        assert.equal(url, "/traffic/observers");
        assert.equal(options.signal, signal);
        assert.equal(options.cache, "no-store");
        return Response.json(rows);
    });
    assert.deepEqual(await readSimulatedObservers(signal), []);
    for (const state of ["online", "offline", "stale", "online"]) {
        rows = [{ ...observer, state }];
        assert.deepEqual(await readSimulatedObservers(signal), rows);
    }
});

test("unavailable or malformed status is not interpreted as offline or an empty list", async (t) => {
    let response = new Response(null, { status: 502 });
    t.mock.method(globalThis, "fetch", async () => response);
    const { signal } = new AbortController();
    await assert.rejects(readSimulatedObservers(signal), /502/);
    for (const invalid of [null, { state: "live" }, { timestamp: "invalid" }, { model: 4 }]) {
        response = Response.json([invalid && { ...observer, ...invalid }]);
        await assert.rejects(readSimulatedObservers(signal), /Invalid simulated observer status/);
    }
});
