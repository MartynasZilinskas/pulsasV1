import assert from "node:assert/strict";
import { afterEach, mock, test } from "node:test";
import { setImmediate } from "node:timers/promises";
import { getGraphQLSocket } from "../src/graphql/socket.ts";
import { liveActivityStore } from "../src/live-activity.ts";
import {
    applyRegistryPage,
    getMeshNode,
    lifecycleState,
    nodeRegistryStore,
    searchMeshNodes,
    upsertMeshNode,
} from "../src/nodes/node-registry.ts";
import { reconnectNodeRegistry, startNodeRegistrySync } from "../src/nodes/node-registry-sync.ts";
import { useLastReceivedByKey } from "../src/nodes/use-last-received.ts";
import { liveReceptions, retainLiveReception } from "../src/receptions/live-receptions.ts";
import { searchNodes } from "../src/routes/nodes/node-search.ts";

const sockets = [];
const requests = [];
const socketUrl = "ws://127.0.0.1:5100/graphql/ws";
const node = (id, name = id, publicKey = `${id}000`) => ({
    id,
    name,
    publicKey,
    role: null,
    sourceType: "ObservedAdvert",
    location: null,
});
const nextTurn = () => setImmediate();
let stop;
const originalWebSocket = globalThis.WebSocket;

class Socket {
    static CONNECTING = 0;
    static OPEN = 1;
    static CLOSING = 2;
    static CLOSED = 3;

    readyState = Socket.CONNECTING;
    sent = [];

    constructor(url, protocol) {
        assert.equal(url, socketUrl);
        assert.equal(protocol, "graphql-transport-ws");
        sockets.push(this);
    }

    send(message) {
        this.sent.push(JSON.parse(message));
    }
    receive(message) {
        this.onmessage?.({ data: JSON.stringify(message) });
    }
    close(code = 1000, reason = "") {
        this.readyState = Socket.CLOSED;
        this.onclose?.({ code, reason, wasClean: code === 1000 });
    }

    async acknowledge() {
        this.readyState = Socket.OPEN;
        await this.onopen();
        assert.deepEqual(this.sent, [{ type: "connection_init" }]);
        this.receive({ type: "connection_ack" });
        await nextTurn();
        const subscription = this.sent[1];
        assert.equal(subscription.type, "subscribe");
        assert.match(subscription.payload.query, /meshNodeChanged/);
        assert.match(subscription.payload.query, /\blastReceivedAt\b/);
        assert.match(subscription.payload.query, /\bregionCode\b/);
        this.operationId = subscription.id;
    }

    publish(node) {
        this.receive({
            type: "next",
            id: this.operationId,
            payload: { data: { meshNodeChanged: node } },
        });
    }
}

function begin() {
    globalThis.WebSocket = Socket;
    globalThis.location = { origin: "http://127.0.0.1:5173" };
    mock.method(globalThis, "fetch", (url, init) => {
        const { query, variables } = JSON.parse(init.body);
        assert.equal(url.href, "http://127.0.0.1:5173/graphql");
        assert.match(query, /meshNodes\(first: 100, after: \$after\)/);
        assert.match(query, /\blastReceivedAt\b/);
        assert.match(query, /\bregionCode\b/);
        assert.match(query, /\bminimumHopPrefixBytes\b/);
        return new Promise((resolve) =>
            requests.push({ ...variables, signal: init.signal, resolve }),
        );
    });
    stop = startNodeRegistrySync(socketUrl);
    return sockets[0];
}

async function page(index, nodes, endCursor = null, hasNextPage = endCursor !== null) {
    requests[index].resolve(
        Response.json({
            data: {
                minimumAdvertPrefixBytes: null,
                minimumHopPrefixBytes: 3,
                meshNodes: {
                    edges: nodes.map((node) => ({ node })),
                    pageInfo: { hasNextPage, endCursor },
                },
            },
        }),
    );
    await nextTurn();
}

afterEach(async () => {
    stop?.();
    await nextTurn();
    globalThis.WebSocket = originalWebSocket;
    delete globalThis.location;
    mock.restoreAll();
    nodeRegistryStore.setState(nodeRegistryStore.getInitialState(), true);
    useLastReceivedByKey.setState(new Map(), true);
    liveReceptions.setState(liveReceptions.getInitialState(), true);
    liveActivityStore.setState(liveActivityStore.getInitialState(), true);
    sockets.length = requests.length = 0;
});

test("lifecycle uses elapsed server time and reanchors on a live advert", () => {
    const instant = (ms) => new Date(ms).toISOString();
    const lifecycle = {
        state: "ACTIVE",
        asOf: instant(0),
        advertAt: instant(0),
        staleAt: instant(1000),
        pendingAt: instant(2000),
        deleteAt: instant(3000),
    };
    mock.method(performance, "now", () => 50);
    const relay = { ...node("relay"), lifecycle };
    applyRegistryPage([relay], null, 2);
    for (const [elapsed, state] of [
        [999, "ACTIVE"],
        [1000, "STALE"],
        [2000, "PENDING_DELETION"],
        [3000, "DELETION_DUE"],
    ]) {
        assert.equal(lifecycleState(getMeshNode("relay").lifecycle, 50 + elapsed), state);
    }
    mock.method(performance, "now", () => 4050);
    upsertMeshNode({
        ...relay,
        lifecycle: {
            ...lifecycle,
            advertAt: instant(4000),
            asOf: instant(4000),
            staleAt: instant(5000),
            pendingAt: instant(6000),
            deleteAt: instant(7000),
        },
    });
    assert.equal(lifecycleState(getMeshNode("relay").lifecycle), "ACTIVE");
    assert.equal(lifecycleState(getMeshNode("relay").lifecycle, 5050), "STALE");
});

test("Nodes folds accents and tolerates a single name typo, but not near-miss keys or IDs", () => {
    const relay = node("1234-5678", "Šiauliai Žalias", "abcdef12");
    const nodes = new Map([
        [relay.id, relay],
        ["other", node("other", null, "cd01")],
    ]);
    for (const term of [
        "s",
        "š",
        "SIAULIAI",
        "ZALIAS siauliai",
        "šialuiai",
        "siauliai žalias",
        "žaliass",
        "zalas",
        "žalias",
        "zalias",
        "žalios",
        "BCDE",
        "34-56",
    ]) {
        assert.deepEqual(searchNodes(nodes, term), [relay], term);
    }
    for (const term of ["sio", "sxxuliai", "abcdeg", "1234-5679"]) {
        assert.deepEqual(searchNodes(nodes, term), [], term);
    }
});

test("makes each page available and indexes repeated entries by node ID, not public key", async () => {
    const socket = begin();
    assert.equal(nodeRegistryStore.getState().loadStatus, "loading");
    assert.equal(liveActivityStore.getState().transportStatus, "connecting");
    assert.equal(requests[0].after, null);

    await page(0, [node("a", "Tentative", "abcd")], "next");
    assert.equal(getMeshNode("a").name, "Tentative");
    assert.equal(nodeRegistryStore.getState().minimumHopPrefixBytes, 3);
    assert.equal(nodeRegistryStore.getState().loadStatus, "loading");
    assert.equal(requests[1].after, "next");
    assert.equal(liveActivityStore.getState().transportStatus, "connecting");
    assert.equal(nodeRegistryStore.getState().syncStatus, "requested");
    await page(1, [node("a", "Updated name", "abcd"), node("b", null, "abcd")]);
    assert.equal(nodeRegistryStore.getState().loadStatus, "complete");
    await socket.acknowledge();

    const { nodesById, loadStatus, syncStatus } = nodeRegistryStore.getState();
    assert.equal(loadStatus, "complete");
    assert.equal(
        syncStatus,
        "requested",
        "a connection acknowledgment does not acknowledge the subscription",
    );
    assert.deepEqual(
        searchMeshNodes(nodesById, " NAME ").map((node) => node.id),
        ["a"],
    );
    assert.deepEqual(
        searchMeshNodes(nodesById, "ABCD").map((node) => node.id),
        ["a", "b"],
    );
    assert.equal(getMeshNode("a").name, "Updated name");
    assert.equal(getMeshNode("missing"), undefined);
});

test("repeated registry hints preserve the map index until a node changes", async () => {
    const socket = begin();
    await socket.acknowledge();
    const relay = { ...node("a"), location: { latitude: 55, longitude: 24 } };
    await page(0, [relay]);
    const before = nodeRegistryStore.getState().nodesById;
    socket.publish(relay);
    assert.equal(nodeRegistryStore.getState().nodesById, before);
    socket.publish({ ...relay, location: { latitude: 55, longitude: 25 } });
    assert.equal(getMeshNode("a").location.longitude, 25);
    assert.equal(before.get("a").location.longitude, 24);
});

test("registry and packet arrivals advance independently of node metadata across snapshots", async () => {
    const socket = begin();
    await socket.acknowledge();
    const key = "ab".repeat(32);
    const relay = node("a", "Relay", key);
    const first = "2026-11-18T12:00:00Z";
    const second = "2026-11-18T12:00:00.000001Z";
    const third = "2026-11-18T12:01:00Z";
    const last = () => useLastReceivedByKey.getState().get(key);
    const payload = { __typename: "AdvertPayload", signatureStatus: "VERIFIED", publicKey: key };
    const receive = (id, arrivedAt, fields) =>
        retainLiveReception({
            id,
            arrivedAt,
            packet: { __typename: "MeshPacket", payload: { ...payload, ...fields } },
        });
    liveActivityStore.getState().setPacketLivePaused(true);
    receive("early", second, { publicKey: key.toUpperCase() });
    assert.equal(getMeshNode("a"), undefined);
    await page(0, [{ ...relay, lastReceivedAt: first }]);
    assert.equal(last(), second);
    const index = nodeRegistryStore.getState().nodesById;
    receive("early", third);
    receive("late", first);
    receive("invalid", third, { signatureStatus: "INVALID" });
    receive("anonymous", third, { __typename: "AnonymousRequestPayload" });
    receive("partial", third, { publicKey: "ab" });
    assert.deepEqual([...useLastReceivedByKey.getState()], [[key, second]]);
    socket.publish({ ...relay, lastReceivedAt: third });
    assert.equal(last(), third);
    assert.equal(nodeRegistryStore.getState().nodesById, index);
    reconnectNodeRegistry();
    await sockets[1].acknowledge();
    sockets[1].publish({ ...relay, name: "Moved", lastReceivedAt: null });
    assert.equal(last(), third);
    const latest = "2026-11-18T12:03:00Z";
    await page(1, [{ ...relay, lastReceivedAt: latest }]);
    assert.equal(last(), latest);
    assert.equal(getMeshNode("a").name, "Moved");
    reconnectNodeRegistry();
    await page(2, [], "more");
    assert.equal(last(), latest);
    await page(3, []);
    assert.equal(last(), undefined);
});

test("subscription additions and updates win over in-flight pages and ignore live activity pause", async () => {
    const socket = begin();
    await socket.acknowledge();
    socket.publish(node("a", "live"));
    socket.publish(node("c", "live only"));
    await page(0, [node("a", "old page")], "next");
    assert.equal(getMeshNode("a").name, "live");

    liveActivityStore.getState().setActivityPaused(true);
    socket.publish(node("a", "newer live"));
    await page(1, [node("a", "older page"), node("b")]);
    socket.publish(node("d"));
    assert.equal(getMeshNode("a").name, "newer live");
    assert.deepEqual([...nodeRegistryStore.getState().nodesById.keys()], ["a", "c", "b", "d"]);
    assert.equal(nodeRegistryStore.getState().syncStatus, "receiving");
    assert.equal(liveActivityStore.getState().transportStatus, "connected");
    assert.equal(liveActivityStore.getState().activityPaused, true);
    assert.equal(sockets.length, 1);
});

test("retains data on normal close without resubscribing, and explicit reconnect reloads from the first cursor", async () => {
    const first = begin();
    await first.acknowledge();
    await page(0, [node("a"), node("old")]);
    first.close();
    await nextTurn();
    assert.equal(sockets.length, 1);
    assert.equal(liveActivityStore.getState().transportStatus, "disconnected");
    assert.equal(nodeRegistryStore.getState().syncStatus, "stale");
    assert.equal(getGraphQLSocket(), undefined);
    assert.ok(getMeshNode("old"));

    reconnectNodeRegistry();
    assert.equal(sockets.length, 2);
    await sockets[1].acknowledge();
    assert.equal(requests[1].after, null);
    assert.ok(getMeshNode("old"));
    await page(1, [node("a", "reloaded")], "next");
    assert.ok(getMeshNode("old"));
    sockets[1].publish(node("live-only"));
    await page(2, [node("b")]);
    assert.equal(getMeshNode("old"), undefined);
    assert.ok(getMeshNode("live-only"));
    assert.equal(getMeshNode("a").name, "reloaded");
    assert.equal(nodeRegistryStore.getState().loadStatus, "complete");
    assert.equal(nodeRegistryStore.getState().syncStatus, "receiving");
});

test("disconnect before acknowledgment does not restart loading; operation completion preserves a sibling", async () => {
    const socket = begin();
    assert.equal(requests.length, 1);
    socket.close(1006);
    assert.equal(requests.length, 1);
    await page(0, [node("snapshot")]);
    assert.equal(nodeRegistryStore.getState().syncStatus, "stale");
    assert.equal(nodeRegistryStore.getState().loadStatus, "complete");
    assert.equal(nodeRegistryStore.getState().loadGeneration, 1);

    reconnectNodeRegistry();
    assert.equal(nodeRegistryStore.getState().loadGeneration, 2);
    const shared = getGraphQLSocket();
    const active = sockets[1];
    await active.acknowledge();
    const disposeSibling = shared.subscribe(
        { query: "subscription { futureActivity }" },
        {
            next() {},
            complete() {},
            error: assert.fail,
        },
    );
    await nextTurn();
    active.receive({ type: "complete", id: active.operationId });
    await nextTurn();
    assert.equal(nodeRegistryStore.getState().syncStatus, "stale");
    assert.equal(liveActivityStore.getState().transportStatus, "connected");
    assert.equal(getGraphQLSocket(), shared);
    assert.equal(sockets.length, 2);
    assert.equal(active.sent.filter((message) => message.type === "subscribe").length, 2);
    disposeSibling();
});

test("a subscription result error stops only the registry operation and does not interrupt pagination", async () => {
    const socket = begin();
    await socket.acknowledge();
    const shared = getGraphQLSocket();
    const disposeSibling = shared.subscribe(
        { query: "subscription { futureActivity }" },
        {
            next() {},
            complete() {},
            error: assert.fail,
        },
    );
    await nextTurn();

    const errors = [{ message: "Registry subscription unavailable" }];
    socket.receive({ type: "next", id: socket.operationId, payload: { errors } });
    assert.deepEqual(socket.sent.at(-1), { type: "complete", id: socket.operationId });
    assert.deepEqual(nodeRegistryStore.getState().syncError, errors);
    assert.equal(nodeRegistryStore.getState().syncStatus, "stale");
    assert.equal(liveActivityStore.getState().transportStatus, "connected");
    assert.equal(getGraphQLSocket(), shared);
    assert.equal(requests[0].signal.aborted, false);
    await page(0, [node("still loaded")]);
    assert.ok(getMeshNode("still loaded"));
    disposeSibling();
});

test("a complete reload reconciles obsolete records even after the socket goes stale", async () => {
    await begin().acknowledge();
    await page(0, [node("known")]);
    reconnectNodeRegistry();
    await sockets[1].acknowledge();
    sockets[1].publish(node("live-only"));
    sockets[1].close(1006);
    assert.ok(getMeshNode("known"), "disconnect itself does not prune");
    await page(1, [node("from page")]);
    assert.equal(getMeshNode("known"), undefined);
    assert.ok(getMeshNode("live-only"));
    assert.ok(getMeshNode("from page"));
    assert.equal(nodeRegistryStore.getState().loadStatus, "complete");
    assert.equal(nodeRegistryStore.getState().syncStatus, "stale");
});

test("reconnect and teardown abort outstanding pages, ignore late responses, and dispose the socket", async () => {
    const first = begin();
    await first.acknowledge();
    await page(0, [node("known")], "remaining");
    reconnectNodeRegistry();
    assert.equal(requests[1].signal.aborted, true);
    assert.equal(first.sent.at(-1).type, "complete");
    await sockets[1].acknowledge();
    first.publish(node("stale-live"));
    await page(1, [node("stale")]);
    assert.equal(getMeshNode("stale"), undefined);
    assert.equal(getMeshNode("stale-live"), undefined);

    stop();
    assert.equal(requests[2].signal.aborted, true);
    assert.equal(sockets[1].sent.at(-1).type, "complete");
    await page(2, [node("cancelled")]);
    assert.equal(sockets[1].readyState, Socket.CLOSED);
    assert.equal(getMeshNode("cancelled"), undefined);
    assert.ok(getMeshNode("known"));
    assert.equal(nodeRegistryStore.getState().loadStatus, "interrupted");
    assert.equal(nodeRegistryStore.getState().syncStatus, "idle");
    assert.equal(liveActivityStore.getState().transportStatus, "idle");
    reconnectNodeRegistry();
    assert.equal(sockets.length, 2);
});

test("cleanup before acknowledgment closes the pending socket and aborts in-flight pagination", async () => {
    const socket = begin();
    stop();
    assert.equal(socket.readyState, Socket.CLOSED);
    await nextTurn();
    assert.equal(requests.length, 1);
    assert.equal(requests[0].signal.aborted, true);
});

test("setup, cleanup, and remount leave only the new run able to update the registry", async () => {
    const first = begin();
    assert.equal(
        startNodeRegistrySync(socketUrl),
        undefined,
        "cannot start a second concurrent run",
    );
    stop();
    assert.equal(first.readyState, Socket.CLOSED);
    assert.equal(requests[0].signal.aborted, true);
    assert.equal(nodeRegistryStore.getState().loadGeneration, 1);

    stop = startNodeRegistrySync(socketUrl);
    assert.equal(nodeRegistryStore.getState().loadGeneration, 2);
    await sockets[1].acknowledge();
    await page(0, [node("discarded")]);
    await page(1, [node("current")]);
    assert.equal(getMeshNode("discarded"), undefined);
    assert.ok(getMeshNode("current"));
    assert.equal(liveActivityStore.getState().transportStatus, "connected");
});

test("reports malformed pagination without losing available nodes or looping", async () => {
    await begin().acknowledge();
    await page(0, [node("known")]);
    reconnectNodeRegistry();
    await page(1, [node("first")], "next");
    await page(2, [node("second")], "next");
    assert.equal(requests.length, 3);
    assert.equal(nodeRegistryStore.getState().loadStatus, "error");
    assert.match(nodeRegistryStore.getState().loadError.message, /cursor did not advance/);
    assert.ok(getMeshNode("first"));
    assert.ok(getMeshNode("second"));
    assert.ok(getMeshNode("known"));
    await sockets[1].acknowledge();
    sockets[1].publish(node("live-after-error"));
    assert.ok(getMeshNode("live-after-error"));
});

test("an HTTP error on a later page keeps old records and previously loaded pages", async () => {
    begin();
    await page(0, [node("known")]);
    reconnectNodeRegistry();
    await page(1, [node("first")], "next");
    requests[2].resolve(
        Response.json({ errors: [{ message: "Page unavailable" }] }, { status: 503 }),
    );
    await nextTurn();

    assert.equal(nodeRegistryStore.getState().loadStatus, "error");
    assert.ok(getMeshNode("known"));
    assert.ok(getMeshNode("first"));
});
