import assert from "node:assert/strict";
import { afterEach, test } from "node:test";
import { liveActivityStore } from "../src/live-activity.ts";
import {
    liveReceptions,
    packetFeed,
    retainLiveReception,
} from "../src/receptions/live-receptions.ts";
import {
    packetDisplayRows,
    packetTimeline,
    subscribeToLivePacketReceptions,
} from "../src/receptions/live-packet-receptions.ts";
import {
    matchesArrivalRange,
    matchesPacketFilters,
    receptionRow,
} from "../src/receptions/packet-data.ts";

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
    const { receptions, evicted } = packetFeed.getState();
    return packetDisplayRows(history, receptions, packetTimeline.getState(), evicted, matches);
}

afterEach(() => {
    liveActivityStore.setState(liveActivityStore.getInitialState());
    liveReceptions.setState(liveReceptions.getInitialState());
    packetFeed.setState(packetFeed.getInitialState());
    packetTimeline.setState(packetTimeline.getInitialState(), true);
});

test("packet pause keeps the raw feed running but never replays missed rows", (t) => {
    t.mock.timers.enable({ apis: ["Date"], now: new Date("2026-11-18T12:00:00Z") });
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const { setPacketLivePaused } = liveActivityStore.getState();
    socket.next("before");
    setPacketLivePaused(true);
    socket.next("missed");
    assert.equal(liveReceptions.getState().receptions[0].id, "missed");
    assert.equal(liveActivityStore.getState().activityPaused, false);
    assert.equal(socket.operations[0].disposed, false);
    assert.equal(packetTimeline.getState().get("before").resumedAt, undefined);
    t.mock.timers.tick(1000);
    setPacketLivePaused(false);
    const [resumed, paused] = display().rows;
    assert.equal(paused.status, "paused");
    assert.equal(paused.occurredAt, "2026-11-18T12:00:00.000Z");
    assert.equal(resumed.status, "resumed");
    assert.equal(resumed.occurredAt, "2026-11-18T12:00:01.000Z");
    assert.notEqual(resumed.id, paused.id);
    assert.equal(socket.operations.length, 1);
    t.mock.timers.tick(5000);
    socket.next("after");
    assert.deepEqual(display().rows[1], resumed);
    assert.deepEqual(
        display().rows.map(({ status, id }) => status ?? id),
        ["after", "resumed", "paused", "before", "live"],
    );
});

test("toggling keeps the first pause until a new packet enters the feed", (t) => {
    t.mock.timers.enable({ apis: ["Date"], now: new Date("2026-11-18T12:00:00Z") });
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const { setPacketLivePaused } = liveActivityStore.getState();
    socket.next("first");
    setPacketLivePaused(true);
    const [pause] = display().rows;
    socket.next("missed");
    setPacketLivePaused(false);
    socket.next("first");
    t.mock.timers.tick(1000);
    setPacketLivePaused(true);
    assert.deepEqual(display().rows[0], pause);
    setPacketLivePaused(false);
    assert.deepEqual(display().rows[1], pause);
    socket.next("second");
    t.mock.timers.tick(1000);
    setPacketLivePaused(true);
    const rows = display().rows;
    assert.deepEqual(
        rows.map(({ status, id }) => status ?? id),
        ["paused", "second", "resumed", "paused", "first", "live"],
    );
    assert.equal(rows[0].occurredAt, "2026-11-18T12:00:02.000Z");
    assert.deepEqual(rows[3], pause);
});

test("resuming offline waits for delivery, not a socket acknowledgment", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const { setPacketLivePaused } = liveActivityStore.getState();
    setPacketLivePaused(true);
    liveActivityStore.setState({ socketClient: undefined, transportStatus: "disconnected" });
    setPacketLivePaused(false);
    assert.equal(display().rows[0].status, "paused");
    const replacement = connection();
    replacement.install();
    assert.equal(display().rows[0].status, "paused");
    replacement.next("first");
    assert.deepEqual(
        display().rows.map(({ status, id }) => status ?? id),
        ["first", "resumed", "paused"],
    );
});

test("a socket replaced during a pause must deliver before resume is shown", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const { setPacketLivePaused } = liveActivityStore.getState();
    setPacketLivePaused(true);
    const replacement = connection();
    replacement.install();
    setPacketLivePaused(false);
    socket.next("stale");
    assert.equal(display().rows[0].status, "paused");
    assert.equal(replacement.operations.length, 1);
    replacement.next("first");
    assert.equal(display().rows[1].status, "resumed");
});

test("manual resume retries a terminated reception operation on a healthy socket", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const { setPacketLivePaused } = liveActivityStore.getState();
    socket.next("before");
    setPacketLivePaused(true);
    socket.operations[0].sink.complete();
    setPacketLivePaused(false);
    assert.equal(socket.operations.length, 2);
    assert.equal(display().rows[0].status, "paused");
    socket.next("after");
    assert.deepEqual(
        display().rows.map(({ status, id }) => status ?? id),
        ["after", "resumed", "paused", "before", "live"],
    );
});

test("prepending a live packet reuses retained rows but not a replacement with the same ID", () => {
    const first = reception(1);
    const rows = (...items) => packetDisplayRows([], items, new Map(), false, () => true).rows;
    const [original] = rows(first);
    assert.equal(rows(reception(2), first)[1], original);
    const [updated] = rows({ ...first, region: { code: "KUN" } });
    assert.equal(updated.region, "KUN");
    assert.equal(original.region, "VNO");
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

test("only valid current-operation events confirm delivery and resume at the interruption boundary", (t) => {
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
        ["second", "resumed", "paused", "first", "live"],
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

test("an unavailable group alias does not drop route evidence or stop the feed", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const event = { ...reception("heard"), pathAssessment: { status: "EMPTY", hops: [] } };
    event.packet.sharedPayload = null;
    socket.operations[0].sink.next({
        data: { meshPacketReceptionProcessed: event },
        errors: [
            { path: ["meshPacketReceptionProcessed", "packet", "sharedPayload", "displayAlias"] },
        ],
    });
    assert.deepEqual(packetFeed.getState().receptions, [event]);
    socket.next("next");
    assert.equal(packetFeed.getState().receptions[0].id, "next");
});

test("an assessment failure drops only the route, not the live reception or subscription", (t) => {
    const socket = connection();
    socket.install();
    t.after(subscribeToLivePacketReceptions());
    const event = reception("heard");
    socket.operations[0].sink.next({
        data: { meshPacketReceptionProcessed: event },
        errors: [{ path: ["meshPacketReceptionProcessed", "pathAssessment", "hops"] }],
    });
    assert.deepEqual(packetFeed.getState().receptions, [{ ...event, pathAssessment: null }]);
    socket.next("next");
    assert.equal(packetFeed.getState().receptions[0].id, "next");
    socket.operations[0].sink.next({
        data: { meshPacketReceptionProcessed: reception("invalid") },
        errors: [{ path: ["meshPacketReceptionProcessed", "packet"] }],
    });
    assert.equal(socket.operations[0].disposed, true);
    assert.equal(packetFeed.getState().receptions[0].id, "next");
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
        ["newer-visible", "resumed", "paused", "older-visible", "live"],
    );
    assert.equal(
        rows[1].occurredAt,
        packetTimeline.getState().get("newer-hidden-anchor").resumedAt,
    );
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
