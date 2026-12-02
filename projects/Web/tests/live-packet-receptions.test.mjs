import assert from "node:assert/strict";
import { afterEach, test } from "node:test";
import { liveActivityStore } from "../src/live-activity.ts";
import { liveReceptions, retainLiveReception } from "../src/receptions/live-receptions.ts";
import {
    packetDisplayRows,
    packetTimeline,
    subscribeToLivePacketReceptions,
} from "../src/routes/packets/live-packet-receptions.ts";
import {
    matchesArrivalRange,
    matchesPacketFilters,
    receptionRow,
} from "../src/routes/packets/packet-data.ts";

const reception = (id, arrivedAt = "2026-11-18T12:00:00Z") => ({
    id: String(id),
    arrivedAt,
    observer: { id: "observer" },
    region: { code: "VNO" },
    packet: {
        __typename: "MeshPacket",
        shortHash: "same-packet",
        routeType: "FLOOD",
        payload: { type: 4 },
    },
});

function connection() {
    const operations = [];
    const client = {
        subscribe(_payload, sink) {
            const operation = { sink, disposed: false };
            operations.push(operation);
            return () => {
                operation.disposed = true;
                sink.complete();
            };
        },
    };
    return {
        operations,
        install: (transportStatus = "connected") =>
            liveActivityStore.setState({ socketClient: client, transportStatus }),
        next: (id, arrivedAt) =>
            operations
                .at(-1)
                .sink.next({ data: { meshPacketReceptionProcessed: reception(id, arrivedAt) } }),
    };
}

function display(history = [], matches = () => true) {
    const { receptions, evicted } = liveReceptions.getState();
    return packetDisplayRows(history, receptions, packetTimeline.getState(), evicted, matches);
}

afterEach(() => {
    liveActivityStore.setState(liveActivityStore.getInitialState());
    liveReceptions.setState(liveReceptions.getInitialState());
    packetTimeline.setState(packetTimeline.getInitialState(), true);
});

test("keeps 500 newest unique raw receptions and discards evicted marker anchors", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    socket.next(0);
    liveActivityStore.getState().setActivityPaused(true);
    liveActivityStore.getState().setActivityPaused(false);
    socket.next(0);
    for (let id = 1; id < 500; id++) socket.next(id);
    assert.ok(packetTimeline.getState().get("0")?.resumedAt);
    assert.ok(packetTimeline.getState().has(null));
    socket.next(499);
    socket.next(500, "2026-11-17T12:00:00Z");
    const { receptions, evicted } = liveReceptions.getState();
    assert.equal(receptions.length, 500);
    assert.equal(new Set(receptions.map(({ id }) => id)).size, 500);
    assert.deepEqual(
        receptions.slice(0, 3).map(({ id }) => id),
        ["500", "499", "498"],
    );
    assert.equal(receptions.at(-1).id, "1");
    assert.equal(evicted, true);
    assert.equal(packetTimeline.getState().size, 0);

    const history = [
        receptionRow(reception(499)),
        receptionRow(reception(0)),
        receptionRow(reception(0)),
    ];
    const displayed = display(history);
    assert.equal(displayed.loadedReceptions, 501);
    assert.equal(displayed.rows.filter(({ id }) => id === "499").length, 1);
    assert.equal(displayed.rows.at(-2).status, "history-gap");
    assert.equal(displayed.rows.at(-1).id, "0");
    assert.equal(history.length, 3);
    assert.deepEqual(
        display([], () => false),
        { loadedReceptions: 0, rows: [] },
    );
    assert.equal(liveReceptions.getState().receptions, receptions);
});

test("only valid current-operation events confirm delivery and interrupt/resume is one anchored marker", (t) => {
    const socket = connection();
    const cleanup = subscribeToLivePacketReceptions();
    t.after(cleanup);
    socket.install("idle");
    assert.equal(socket.operations.length, 1);
    liveActivityStore.setState({ transportStatus: "connected" });
    socket.operations[0].sink.next({ data: { meshPacketReceptionProcessed: null } });
    assert.equal(packetTimeline.getState().size, 0);
    socket.next("first");
    assert.deepEqual(
        display().rows.map(({ status, id }) => status ?? id),
        ["first", "live"],
    );

    liveActivityStore.getState().setActivityPaused(true);
    assert.equal(socket.operations[0].disposed, true);
    const paused = packetTimeline.getState().get("first");
    assert.equal(paused.status, "paused");
    liveActivityStore.getState().setActivityPaused(false);
    socket.operations[0].sink.next({ data: { meshPacketReceptionProcessed: reception("stale") } });
    assert.equal(packetTimeline.getState().get("first"), paused);
    assert.equal(liveReceptions.getState().receptions.length, 1);
    socket.next("first");
    const resumed = packetTimeline.getState().get("first");
    assert.deepEqual(resumed, { ...paused, resumedAt: resumed.resumedAt });
    assert.ok(resumed.resumedAt);
    socket.next("second");
    assert.deepEqual(
        display().rows.map(({ status, id }) => status ?? id),
        ["second", "paused", "first", "live"],
    );

    socket.operations[1].sink.complete();
    assert.equal(socket.operations[1].disposed, false);
    assert.equal(packetTimeline.getState().get("second").status, "lost-connection");
    assert.equal(liveActivityStore.getState().transportStatus, "connected");
    socket.next("late");
    assert.equal(liveReceptions.getState().receptions.length, 2);
    liveActivityStore.setState({ transportStatus: "connected" });
    assert.equal(socket.operations.length, 2, "no restart on the failed client");

    const replacement = connection();
    replacement.install("connecting");
    replacement.next("third");
    assert.ok(packetTimeline.getState().get("second").resumedAt);
    cleanup();
    assert.equal(replacement.operations[0].disposed, true);
    assert.equal(liveActivityStore.getState().transportStatus, "connecting");
});

test("disconnect after duplicate-confirmed resume replaces the pause at the same boundary", (t) => {
    t.mock.timers.enable({ apis: ["Date"], now: new Date("2026-11-18T12:00:00Z") });
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    socket.next("first");
    t.mock.timers.tick(1000);
    const { setActivityPaused } = liveActivityStore.getState();
    setActivityPaused(true);
    const paused = packetTimeline.getState().get("first");
    assert.equal(paused.status, "paused");
    assert.equal(paused.occurredAt, "2026-11-18T12:00:01.000Z");

    setActivityPaused(false);
    t.mock.timers.tick(1000);
    socket.next("first");
    assert.equal(packetTimeline.getState().get("first").resumedAt, "2026-11-18T12:00:02.000Z");
    assert.equal(liveReceptions.getState().receptions.length, 1);

    t.mock.timers.tick(1000);
    liveActivityStore.setState({
        socketClient: undefined,
        transportStatus: "disconnected",
        disconnectedAt: Date.now(),
    });
    assert.deepEqual(packetTimeline.getState().get("first"), {
        id: paused.id,
        status: "lost-connection",
        occurredAt: "2026-11-18T12:00:03.000Z",
    });
    assert.deepEqual(
        display().rows.map(({ status, id }) => status ?? id),
        ["lost-connection", "first", "live"],
    );
});

test("a failed operation before delivery never claims a start or retries on socket acknowledgment", (t) => {
    const socket = connection();
    t.after(subscribeToLivePacketReceptions());
    socket.install("connecting");
    socket.operations[0].sink.error(new Error("operation rejected"));
    liveActivityStore.setState({ transportStatus: "connected" });
    socket.next("late");
    assert.equal(socket.operations.length, 1);
    assert.deepEqual(
        display().rows.map(({ status }) => status),
        ["lost-connection"],
    );
    assert.equal(liveActivityStore.getState().transportStatus, "connected");
});

test("filtering out marker anchors preserves one interruption between visible live segments", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const { setActivityPaused } = liveActivityStore.getState();
    socket.next("older-visible");
    socket.next("older-hidden-anchor");
    setActivityPaused(true);
    setActivityPaused(false);
    socket.next("newer-hidden-anchor");
    setActivityPaused(true);
    setActivityPaused(false);
    socket.next("newer-visible");

    const visible = ({ id }) => id.endsWith("-visible");
    const rows = display([], visible).rows;
    assert.deepEqual(
        rows.map(({ status, id }) => status ?? id),
        ["newer-visible", "paused", "older-visible", "live"],
    );
    assert.equal(rows[1], packetTimeline.getState().get("newer-hidden-anchor"));
    assert.ok(rows[1].resumedAt);
    assert.deepEqual(
        display([], ({ id }) => id === "newer-visible").rows.map(({ status, id }) => status ?? id),
        ["newer-visible", "live"],
    );
    assert.equal(packetTimeline.getState().size, 3, "filtering does not change retained markers");
});

test("history keeps server type matches whose payload projection is unavailable to the live filter", () => {
    const pending = reception("pending");
    pending.packet.payload = null;
    retainLiveReception(pending);
    const typed = ({ packetType }) => packetType === "0x04";
    assert.deepEqual(display([], typed).rows, []);
    assert.deepEqual(
        display([receptionRow(pending)], typed).rows.map(({ id }) => id),
        ["pending"],
    );
    assert.deepEqual(
        display().rows.map(({ id }) => id),
        ["pending"],
    );
});

test("matches any value within a filter and every selected filter, with inclusive/exclusive time boundaries", () => {
    const row = receptionRow(reception("one"));
    assert.ok(
        matchesPacketFilters(row, {
            observerIds: ["other", "observer"],
            regionCodes: ["VNO"],
            packetTypes: ["ADVERT", "ACK"],
        }),
    );
    assert.ok(
        !matchesPacketFilters(row, {
            observerIds: ["other"],
            regionCodes: ["VNO"],
            packetTypes: ["ADVERT"],
        }),
    );
    assert.ok(!matchesPacketFilters(row, { regionCodes: ["vno"] }));
    assert.ok(!matchesPacketFilters(row, { packetTypes: ["ACK"] }));
    assert.ok(
        !matchesPacketFilters({ ...row, packetType: undefined }, { packetTypes: ["ADVERT"] }),
    );
    const from = "2026-11-18T12:00:00.000Z";
    const to = "2026-11-18T13:00:00.000Z";
    assert.ok(matchesArrivalRange("2026-11-18T12:00:00Z", from, to));
    assert.ok(matchesArrivalRange("2026-11-18T12:59:59.999999Z", from, to));
    assert.ok(!matchesArrivalRange("2026-11-18T13:00:00Z", from, to));
});
