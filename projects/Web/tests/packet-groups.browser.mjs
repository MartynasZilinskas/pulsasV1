import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";

const uuid = (n) => `fea00000-0000-4000-8000-${String(n).padStart(12, "0")}`;
const group = uuid(10),
    rx = uuid(1),
    other = uuid(2),
    standalone = uuid(3);
const at = (second) => `2026-11-20T14:00:0${second}Z`;
const sequenceTime = (n) => new Date(Date.parse(at(0)) + n * 2).toISOString();
const observer = { id: uuid(20), name: "Vilnius 1", publicKey: "abcd" };
const payload = {
    __typename: "AdvertPayload",
    type: 4,
    name: "Hilltop",
    role: "REPEATER",
    signatureStatus: "VERIFIED",
};
const hearing = (id) => ({
    __typename: "MeshPacketReception",
    id,
    sharedPayloadId: group,
    observer,
    region: { code: "VNO" },
    arrivedAt: at(id === rx ? 2 : 5),
    packet: {
        __typename: "MeshPacket",
        id: uuid(30),
        displayAlias: id === other ? "8WX2N7KM4P5" : "8WX2N7KM4P",
        shortHash: "wire",
        payload,
        routeType: "TRANSPORT_FLOOD",
        scopeName: "#lt",
        pathHops: [],
        pathPrefixWidth: "ONE_BYTE",
    },
    pathAssessment: null,
    rssi: -96,
    snr: 5.5,
    broker: null,
    heardAt: null,
});
const lateStandalone = {
    ...hearing(uuid(5001)),
    sharedPayloadId: null,
    packet: { __typename: "MeshPacketDecodeError", message: "Late decode failure" },
    arrivedAt: sequenceTime(956.5),
};
const summary = {
    firstReceptionId: rx,
    firstArrivedAt: at(2),
    lastArrivedAt: at(6),
    receptionCount: 7,
    pathCount: 3,
    unknownPathReceptionCount: 0,
    possibleRepeatCount: 1,
    regionCount: 2,
    firstRegionCodes: ["VNO", "KUN"],
    observerCount: 3,
    routeTypes: ["TRANSPORT_FLOOD"],
};
const path = (key, prefixes, count) => ({
    key,
    path: { kind: "FLOOD_HISTORY", prefixWidth: "ONE_BYTE", prefixes, progressLength: null },
    receptionCount: count,
    possibleRepeatCount: key === "long" ? 1 : 0,
});
const connection = (edges = [], cursor = null) => ({
    edges,
    pageInfo: {
        hasNextPage: !!cursor,
        endCursor: cursor,
        hasPreviousPage: false,
        startCursor: null,
    },
});
const nodes = (items, cursor) =>
    connection(
        items.map((node) => ({ node })),
        cursor,
    );

test("Groups use authoritative history, bounded evidence and shared reception selection", async (t) => {
    const vite = await createServer({
        cacheDir: "../../.tmp/vite-group-test",
        server: { port: 0, hmr: false, watch: null },
        define: { "import.meta.env.PULSAS_GRAPHQL_SOCKET_URL": '"ws://127.0.0.1:1/graphql/ws"' },
        logLevel: "silent",
    });
    t.after(() => vite.close());
    await vite.listen();
    const origin = `http://127.0.0.1:${vite.httpServer.address().port}`;
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
    t.after(() => browser.close());
    const page = await browser.newPage({
        viewport: { width: 1440, height: 900 },
        reducedMotion: "reduce",
        serviceWorkers: "block",
    });
    page.setDefaultTimeout(10000);
    await page.clock.setFixedTime(new Date("2026-11-20T14:01:03Z"));
    await page.addInitScript(() => {
        const interval = window.setInterval;
        const callbacks = new Map();
        const clear = window.clearInterval;
        window.setInterval = (callback, delay, ...args) => {
            const id = interval(delay === 30000 ? () => {} : callback, delay, ...args);
            if (delay === 30000) callbacks.set(id, callback);
            return id;
        };
        window.clearInterval = (id) => {
            callbacks.delete(id);
            clear(id);
        };
        window.reconcile = () => {
            for (const callback of callbacks.values()) callback();
        };
    });
    const requests = [],
        errors = [];
    page.on("pageerror", (error) => errors.push(error.message));
    let send,
        liveSocket,
        holdHistory,
        holdLookup,
        holdOverview,
        holdPath,
        holdMembership,
        displacePath = false,
        failPath = false,
        failOverview = false,
        failBatch = false,
        sequence,
        holdHistogram,
        scopeName = "#lt",
        updated = 0,
        offPage = false,
        failMembership = false,
        absentOverview = false,
        revoked = false,
        unmatched = false;
    await page.routeWebSocket("**/*", (socket) =>
        socket.onMessage((raw) => {
            const message = JSON.parse(raw);
            if (message.type === "connection_init") socket.send('{"type":"connection_ack"}');
            if (message.payload?.query?.includes("meshPacketReceptionProcessed")) {
                liveSocket = socket;
                send = (node) =>
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id: message.id,
                            payload: { data: { meshPacketReceptionProcessed: node } },
                        }),
                    );
            }
        }),
    );
    await page.route("**/*", async (route) => {
        const url = new URL(route.request().url());
        if (url.origin !== origin) return route.abort();
        if (route.request().isNavigationRequest()) {
            const response = await route.fetch();
            return route.fulfill({
                response,
                body: (await response.text()).replace(
                    /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                    'src="/tests/app-agent.mjs"',
                ),
            });
        }
        if (url.pathname !== "/graphql") return route.continue();
        const { operationName, variables: v = {} } = route.request().postDataJSON();
        requests.push({ operationName, ...v });
        if (operationName === "GroupOverview") {
            await holdOverview;
            if (failOverview)
                return route.fulfill({
                    json: { errors: [{ message: "Overview refresh unavailable" }] },
                });
        }
        if (operationName === "PacketGroupsByIds" && failBatch)
            return route.fulfill({ json: { errors: [{ message: "Batch unavailable" }] } });
        if (operationName === "GroupPaths" && v.key) {
            await holdPath;
            if (failPath)
                return route.fulfill({ json: { errors: [{ message: "Path unavailable" }] } });
        }
        if (operationName === "GroupReceptions" && v.reception) {
            await holdMembership;
            if (revoked)
                return route.fulfill({
                    json: {
                        data: {
                            meshPacketGroupById: { __typename: "MeshPacketGroupNotFoundError" },
                        },
                    },
                });
        }
        if (failMembership && operationName === "GroupReceptions" && v.reception)
            return route.fulfill({ json: { errors: [{ message: "Membership unavailable" }] } });
        if (operationName === "PacketHistory" || operationName === "PacketGroupHistory")
            await holdHistory;
        if (operationName.endsWith("Histogram")) await holdHistogram;
        const item = {
            __typename: "MeshPacketGroup",
            id: group,
            displayAlias: "G-7K3M9X2W",
            scopeName: updated ? null : scopeName,
            unresolvedScopeCode: updated ? "BEEF" : null,
            payload,
            payloadType: "ADVERT",
            payloadVersion: 0,
            summary:
                updated && !v.filter?.arrivedFrom
                    ? {
                          ...summary,
                          receptionCount: 7 + updated,
                          pathCount: 3 + updated,
                          firstArrivedAt: at(0),
                      }
                    : summary,
            full: { ...summary, receptionCount: 11 + updated, pathCount: 4 + updated },
        };
        const failure = {
            ...hearing(standalone),
            sharedPayloadId: null,
            arrivedAt: at(1),
            packet: { __typename: "MeshPacketDecodeError", message: "Decode error" },
        };
        const paths = [
            path("short", ["a1", "b2"], 2),
            path("long", ["a1", "b2", "d4"], 3),
            path("third", ["a1", "c3", "d4"], 2),
        ];
        if (v.scope === "FULL" || displacePath) paths.unshift(path("empty", [], 2));
        const edge = (id) => ({
            node: hearing(id),
            matchesWire: id === other,
            matchesSelection: !unmatched || id !== other,
            possibleRepeat: id === other,
            observerPathReceptionCount: 2,
            pathKey: "long",
        });
        const evidence = {
            paths: v.key
                ? nodes(paths.filter((p) => p.key === v.key))
                : nodes(v.after ? paths.slice(1) : paths.slice(0, 1), v.after ? null : "next-path"),
            regions: connection([
                {
                    node: { code: "VNO" },
                    receptionCount: 4,
                    firstArrivedAt: at(2),
                    firstReceptionId: rx,
                },
            ]),
            observers: connection([{ node: observer, receptionCount: 3, possibleRepeatCount: 1 }]),
            receptions: v.reception
                ? connection([edge(v.reception)])
                : connection([edge(v.after ? other : rx)], v.after ? null : "next-rx"),
        };
        let history = nodes(updated ? [failure, item] : [item, failure]);
        if (sequence) {
            const makeRow = (n) =>
                n === 956.5
                    ? lateStandalone
                    : {
                          ...item,
                          summary: { ...item.summary, firstArrivedAt: sequenceTime(n) },
                          id: uuid(n),
                          displayAlias: `G-${String(n).padStart(8, "0")}`,
                      };
            const start = v.after ? sequence.indexOf(Number(v.after)) + 1 : 0;
            history = nodes(
                sequence.slice(start, start + 32).map(makeRow),
                start + 32 < sequence.length ? String(sequence[start + 31]) : null,
            );
            if (operationName === "PacketGroupsByIds") {
                await holdLookup;
                return route.fulfill({
                    json: {
                        data: {
                            meshPacketGroupsByIds: v.ids
                                .map((id) => Number(id.slice(-12)))
                                .filter((n) => sequence.includes(n))
                                .map(makeRow),
                        },
                    },
                });
            }
        }
        if (offPage) {
            if (v.aroundReceptionId === rx) {
                history = nodes([item], "older");
                Object.assign(history.pageInfo, { startCursor: "newer", hasPreviousPage: true });
            } else if (v.after === "older") history = nodes([{ ...failure, id: uuid(999) }]);
            else history = nodes([failure]);
        }
        const data =
            {
                NodeRegistry: { meshNodes: connection() },
                InitialMapCenter: { initialMapCenter: null },
                GroupMapAssessments: {
                    first: { ...hearing(v.id), pathAssessment: null },
                    second: v.pair ? { ...hearing(v.second), pathAssessment: null } : undefined,
                },
                PacketFilterOptions: {
                    observers: nodes([observer]),
                    regions: nodes([{ code: "VNO" }, { code: "KUN" }]),
                },
                PacketGroupHistory: { meshPacketGroups: revoked ? nodes([]) : history },
                PacketGroupsByIds: {
                    meshPacketGroupsByIds: !revoked && v.ids?.includes(group) ? [item] : [],
                },
                GroupOverview: {
                    meshPacketGroupById:
                        revoked || absentOverview
                            ? { __typename: "MeshPacketGroupNotFoundError" }
                            : { ...item, evidence },
                },
                PacketGroup: {
                    meshPacketGroupById: revoked
                        ? { __typename: "MeshPacketGroupNotFoundError" }
                        : item,
                },
                PacketGroupHistogram: {
                    meshPacketGroupHistogram: {
                        ...emptyPacketHistogram,
                        sampledAt: at(0),
                        buckets: [
                            {
                                ...emptyPacketHistogram.buckets[0],
                                packetTypes: [{ packetType: "ADVERT", count: 2 }],
                            },
                        ],
                    },
                },
                PacketReceptionHistogram: { meshPacketReceptionHistogram: emptyPacketHistogram },
                PacketHistory: {
                    meshPacketReceptions: nodes([hearing(other), hearing(rx), failure]),
                },
                PacketReceptionOverview: {
                    meshPacketReceptionById: v.id === standalone ? failure : hearing(v.id),
                },
            }[operationName] ??
            (operationName.startsWith("Group")
                ? { meshPacketGroupById: { ...item, evidence } }
                : null);
        if (operationName === "PacketGroupsByIds") await holdLookup;
        if (!data) errors.push(operationName);
        return route.fulfill({ json: { data } });
    });
    const row = page.locator(`[data-reception-id="${group}"]`);
    const table = page.locator("[data-packet-table-scroll] table");
    const mode = page.locator('[aria-label="Packet view"]');
    const panel = page.locator("[data-overview-group]");
    const advanceReconciliation = () => page.evaluate(() => window.reconcile());
    const waitForLive = (id) =>
        page.waitForFunction(
            async (id) =>
                (await import("/src/receptions/live-receptions.ts")).liveReceptions.getState()
                    .receptions[0]?.id === id,
            id,
        );
    await t.test(
        "bounded history stays frozen while full totals and evidence refresh",
        async () => {
            await page.goto(
                `${origin}/packets?group=${group}&from=${at(0)}&to=${at(7)}&evidence=all`,
            );
            await panel.getByText("No recorded hops").waitFor();
            const beforeRange = requests.length;
            updated = 1;
            send({ ...hearing(uuid(5002)), arrivedAt: at(9) });
            await panel.getByText("All 12").waitFor();
            await panel.getByText("Matching 7").waitFor();
            assert.ok(
                requests
                    .slice(beforeRange)
                    .some((r) => r.operationName === "GroupOverview" && r.scope === "FULL"),
            );
            assert.ok(
                !requests.slice(beforeRange).some((r) => r.operationName === "PacketGroupHistory"),
            );
            await panel.getByText("Matching 7").click();
            await panel.getByText("a1 → b2", { exact: true }).waitFor();
            updated = 2;
            send({ ...hearing(uuid(5003)), arrivedAt: at(9) });
            await panel.getByText("All 13").waitFor();
            assert.ok(
                !requests.slice(beforeRange).some((r) => r.operationName === "PacketGroupHistory"),
            );
        },
    );
    updated = 0;
    const scroll = page.locator("[data-packet-table-scroll]");
    const bottom = () =>
        scroll.evaluate((el) => {
            el.scrollTop = el.scrollHeight;
        });
    const waitCount = (minimum) =>
        page.waitForFunction(
            (count) =>
                Number(
                    document
                        .querySelector("[data-packet-table-scroll] table")
                        ?.getAttribute("aria-rowcount"),
                ) > count,
            minimum,
        );
    const historyRequest = (request) =>
        request.url() === `${origin}/graphql` &&
        request.postDataJSON().operationName === "PacketGroupHistory";
    const triggerSearch = async (n, fields = {}) => {
        const request = page.waitForRequest(historyRequest);
        send({ ...hearing(uuid(n)), sharedPayloadId: uuid(n + 100), ...fields });
        await waitForLive(uuid(n));
        await advanceReconciliation();
        await request;
    };
    await t.test("pagination resumes after an unchanged background search refetch", async () => {
        sequence = Array.from({ length: 96 }, (_, index) => 1000 - index);
        await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
        await waitCount(32);
        const gate = Promise.withResolvers();
        holdHistory = gate.promise;
        await triggerSearch(7010);
        await bottom();
        const older = page.getByRole("button", { name: "Load older groups" });
        await older.waitFor();
        assert.ok(await older.isDisabled());
        gate.resolve();
        await waitCount(64);
        await older.evaluate((button) => button.click());
        await waitCount(96);
    });
    await t.test("mobile scrolling during refetch loads the next page once", async () => {
        await page.setViewportSize({ width: 390, height: 844 });
        const gate = Promise.withResolvers();
        try {
            await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
            const cards = page.locator("[data-packet-cards-scroll]");
            await cards.locator("[data-reception-id]").first().waitFor();
            const start = requests.length;
            holdHistory = gate.promise;
            await triggerSearch(7011);
            await cards.evaluate((el) => {
                el.scrollTop = el.scrollHeight;
            });
            const older = page.getByRole("button", { name: "Load older groups" });
            await older.waitFor();
            assert.ok(await older.isDisabled());
            gate.resolve();
            await cards.locator(`[data-reception-id="${uuid(937)}"]`).waitFor();
            assert.equal(requests.slice(start).filter((r) => r.after === "969").length, 1);
        } finally {
            gate.resolve();
            await page.setViewportSize({ width: 1440, height: 900 });
        }
    });
    await t.test(
        "a displaced search result stays selected and focused until excluded",
        async () => {
            sequence = Array.from({ length: 64 }, (_, index) => 64 - index);
            await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
            await waitCount(32);
            await bottom();
            await waitCount(64);
            await scroll.evaluate((el) => {
                el.scrollTop = 46 * 40;
            });
            await row.click();
            await panel.waitFor();
            await row.focus();
            const y = (await row.boundingBox()).y;
            const start = requests.length;
            sequence.unshift(...Array.from({ length: 24 }, (_, i) => 88 - i));
            const gate = Promise.withResolvers();
            holdOverview = gate.promise;
            const response = page.waitForResponse(
                (r) =>
                    historyRequest(r.request()) &&
                    r.request().postDataJSON().variables.after === "57",
            );
            await triggerSearch(7020);
            await response;
            try {
                await panel.getByText("Refreshing group…").waitFor({ timeout: 3000 });
                assert.ok(await row.evaluate((el) => el === document.activeElement));
                assert.equal((await row.boundingBox()).y, y);
            } finally {
                gate.resolve();
            }
            await panel.getByText("Refreshing group…").waitFor({ state: "hidden" });
            assert.equal(new URL(page.url()).searchParams.get("group"), group);
            assert.ok(!requests.slice(start).some((r) => r.aroundReceptionId));
            assert.ok(await row.evaluate((el) => el === document.activeElement));
            sequence = sequence.filter((n) => n !== 10);
            absentOverview = true;
            await triggerSearch(7021);
            await page.getByText("No group matches this selection.").waitFor();
            assert.equal(await row.count(), 0);
            absentOverview = false;
        },
    );
    const retryBatch = page.getByRole("button", { name: "Retry refreshing packet groups" });
    await t.test("failed search membership checks retain displaced rows until retry", async () => {
        sequence = Array.from({ length: 64 }, (_, index) => 64 - index);
        await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
        await waitCount(32);
        await bottom();
        await waitCount(64);
        await scroll.evaluate((el) => {
            el.scrollTop = 25 * 40;
        });
        const focused = page.locator(`[data-reception-id="${uuid(33)}"]`);
        await focused.focus();
        const readingOffset = () =>
            focused.evaluate(
                (el) =>
                    el.getBoundingClientRect().top -
                    el.closest("[data-packet-table-scroll]").getBoundingClientRect().top,
            );
        const offset = await readingOffset();
        sequence.unshift(...Array.from({ length: 40 }, (_, i) => 104 - i));
        failBatch = true;
        try {
            await triggerSearch(7022);
            await retryBatch.waitFor();
            assert.ok(await focused.evaluate((el) => el === document.activeElement));
            assert.equal(await readingOffset(), offset);
        } finally {
            failBatch = false;
        }
        sequence = sequence.filter((n) => n !== 33);
        await retryBatch.click();
        await retryBatch.waitFor({ state: "hidden" });
        await focused.waitFor({ state: "detached" });
        await page.locator(`[data-reception-id="${uuid(32)}"]`).waitFor();
    });
    await t.test(
        "a standalone arrival inside the second page retains focus and scroll",
        async () => {
            sequence = Array.from({ length: 96 }, (_, index) => 1000 - index);
            await page.goto(`${origin}/packets`);
            await waitCount(32);
            await bottom();
            await waitCount(64);
            await bottom();
            await waitCount(96);
            await scroll.evaluate((el) => {
                el.scrollTop = 46 * 40;
            });
            const readingRow = page.locator(`[data-reception-id="${uuid(950)}"]`);
            await readingRow.focus();
            const readingY = (await readingRow.boundingBox()).y;
            const beforeStandalone = requests.length;
            sequence.splice(sequence.indexOf(956), 0, 956.5);
            send(lateStandalone);
            await waitForLive(lateStandalone.id);
            await advanceReconciliation();
            const failureRow = page.locator(`[data-reception-id="${lateStandalone.id}"]`);
            await failureRow.waitFor();
            assert.equal(await failureRow.getAttribute("aria-rowindex"), "46");
            assert.equal(await readingRow.getAttribute("aria-rowindex"), "53");
            assert.ok(await readingRow.evaluate((el) => el === document.activeElement));
            assert.equal((await readingRow.boundingBox()).y, readingY);
            assert.ok(
                !requests
                    .slice(beforeStandalone)
                    .some((r) => r.operationName === "PacketGroupHistory"),
            );
        },
    );
    sequence = undefined;
    for (const state of ["pending", "failed", "cached"]) {
        await t.test(`confirmed group absence overrides ${state} membership`, async () => {
            const gate = Promise.withResolvers();
            const overview = Promise.withResolvers();
            holdOverview = overview.promise;
            holdMembership = state === "pending" ? gate.promise : undefined;
            failMembership = state === "failed";
            absentOverview = true;
            const membership = (request) =>
                request.url() === `${origin}/graphql` &&
                request.postDataJSON().operationName === "GroupReceptions" &&
                !!request.postDataJSON().variables.reception;
            const ready =
                state === "pending"
                    ? page.waitForRequest(membership)
                    : page.waitForResponse((response) => membership(response.request()));
            await page.goto(`${origin}/packets?group=${group}&reception=${rx}`);
            await ready;
            overview.resolve();
            await page.getByText("No group matches this selection.").waitFor();
            try {
                await mode.getByRole("radio", { name: "Receptions" }).click();
                await page.waitForURL(
                    (url) => url.searchParams.get("packetMode") === "receptions",
                    { timeout: 2000 },
                );
                assert.equal(new URL(page.url()).searchParams.has("reception"), false);
            } finally {
                gate.resolve();
                failMembership = absentOverview = false;
            }
        });
    }
    await t.test("excluded arrivals refresh selected evidence but not search history", async () => {
        const params = new URLSearchParams({
            group,
            packetSearch: "abcdefgh",
            observerIds: JSON.stringify([observer.id]),
            regionCodes: JSON.stringify(["VNO"]),
            packetTypes: JSON.stringify(["ADVERT"]),
        });
        await page.goto(`${origin}/packets?${params}`);
        await panel.waitFor();
        await row.waitFor();
        const start = requests.length;
        send({ ...hearing(uuid(7030)), observer: { id: uuid(42) }, sharedPayloadId: uuid(87) });
        send({
            ...hearing(uuid(7033)),
            packet: { ...hearing(rx).packet, payload: { __typename: "TracePayload", type: 9 } },
            sharedPayloadId: uuid(88),
        });
        send({ ...hearing(uuid(7031)), region: { code: "KUN" } });
        await waitForLive(uuid(7031));
        const inspector = page.waitForResponse(
            (r) =>
                r.url() === `${origin}/graphql` &&
                r.request().postDataJSON().operationName === "GroupOverview",
        );
        await advanceReconciliation();
        await inspector;
        await panel.getByText("Refreshing group…").waitFor({ state: "hidden" });
        assert.ok(!requests.slice(start).some((r) => r.operationName === "PacketGroupHistory"));
        await triggerSearch(7032, { packet: { ...hearing(rx).packet, payload: null } });
    });
    await t.test(
        "a typed group nonmatch permits switching without a selected reception",
        async () => {
            revoked = true;
            await page.goto(
                `${origin}/packets?group=${group}&reception=${rx}&packetSearch=excluded`,
            );
            await page.getByText("No group matches this selection.").waitFor();
            await mode.getByRole("radio", { name: "Receptions" }).click();
            await page.waitForURL(
                (url) =>
                    url.searchParams.get("packetMode") === "receptions" &&
                    !url.searchParams.has("reception"),
            );
            await page.locator(`[data-reception-id="${other}"]`).waitFor();
        },
    );
    revoked = false;
    const defaultStart = requests.length;
    await page.goto(`${origin}/packets?regionCodes=${encodeURIComponent('["VNO","KUN"]')}`);
    await row.getByText("3/4", { exact: true }).waitFor();
    assert.ok(!requests.slice(defaultStart).some((r) => r.operationName === "PacketHistory"));
    send({ ...lateStandalone, region: { code: "OUT" } });
    await waitForLive(lateStandalone.id);
    assert.equal(await page.locator(`[data-reception-id="${lateStandalone.id}"]`).count(), 0);
    const transportSize = () =>
        row.locator(".ks-route-badge code").evaluate((el) => {
            const cell = el.closest("td");
            return {
                width: cell.getBoundingClientRect().width,
                right: cell.getBoundingClientRect().right - el.getBoundingClientRect().right,
                fits: el.scrollWidth <= el.clientWidth,
            };
        });
    await page.evaluate(() => document.fonts.ready.then(() => true));
    const compact = await transportSize();
    assert.ok(compact.fits && compact.right < 18, JSON.stringify(compact));
    await page.locator("[data-histogram-bucket]").first().waitFor();
    scopeName = "#baltics";
    for (const [view, target, operation] of [
        ["Receptions", rx, "PacketHistory"],
        ["Groups", group, "PacketGroupHistory"],
    ]) {
        const gate = Promise.withResolvers();
        const chart = Promise.withResolvers();
        holdHistory = gate.promise;
        holdHistogram = chart.promise;
        const requested = page.waitForRequest(
            (request) =>
                request.url() === `${origin}/graphql` &&
                request.postDataJSON()?.operationName === operation,
        );
        await mode.getByRole("radio", { name: view, exact: true }).click();
        await requested;
        const outgoing = view === "Receptions" ? "Groups" : "Receptions";
        const paintedRows = await page.evaluate(async () => {
            await new Promise((resolve) =>
                requestAnimationFrame(() => requestAnimationFrame(resolve)),
            );
            return [
                ...document.querySelectorAll("[data-packet-table-scroll] tr[data-reception-id]"),
            ]
                .filter(
                    (el) =>
                        el.checkVisibility() &&
                        el.closest("[inert]") &&
                        el.closest('[aria-busy="true"]'),
                )
                .map((el) => el.dataset.receptionId);
        });
        gate.resolve();
        assert.ok(
            paintedRows.includes(view === "Receptions" ? group : rx),
            `Expected visible, inactive ${outgoing} rows while switching to ${view}`,
        );
        await table.locator(`[data-reception-id="${target}"]`).waitFor();
        const chartVisible = await page.locator("[data-histogram-bucket]").first().isVisible();
        const measure = await page.locator(".time-histogram figcaption").first().textContent();
        chart.resolve();
        assert.ok(chartVisible, `Blank histogram while switching to ${view}`);
        assert.ok(measure.startsWith(`${outgoing} over time`), measure);
        await page
            .locator("figcaption")
            .filter({ hasText: `${view} over time` })
            .waitFor({ state: "attached" });
    }
    const expanded = await transportSize();
    t.diagnostic(JSON.stringify({ compact, expanded }));
    assert.ok(!expanded.fits && expanded.width > compact.width);
    const checkColumns = async (stacked) => {
        const headers = [
            "Code",
            ...(stacked ? ["TypeTransport"] : ["Type", "Transport"]),
            "Summary",
            "Regions",
            "Obs",
            "Paths",
            "First heard",
        ];
        await table.locator(`thead th:nth-child(${headers.length}):last-child`).waitFor();
        assert.deepEqual(await table.locator("thead th").allTextContents(), headers);
        const cells = row.locator("td");
        assert.equal(await cells.count(), headers.length);
        const transport = row.locator(".ks-route-badge");
        assert.match(await transport.innerText(), /T·Flood/);
        const scope = transport.getByText(scopeName, { exact: true });
        assert.ok(
            await scope.evaluate((el) => {
                const box = el.getBoundingClientRect();
                const cell = el.closest("td").getBoundingClientRect();
                return (
                    box.width > 0 &&
                    box.right <= cell.right &&
                    box.bottom <= cell.bottom &&
                    el.scrollWidth > el.clientWidth &&
                    getComputedStyle(el).textOverflow === "ellipsis" &&
                    el.title === el.textContent
                );
            }),
        );
        assert.equal(await cells.nth(headers.indexOf("Regions")).innerText(), "VNO, KUN");
        const obs = headers.indexOf("Obs");
        assert.equal(await cells.nth(obs).innerText(), "3");
        assert.equal(
            await table.locator(`[data-reception-id="${standalone}"] td`).nth(obs).innerText(),
            "1",
        );
        assert.equal(await row.locator("time").count(), 1);
        assert.equal(await row.locator("time").getAttribute("datetime"), at(2));
        await page.evaluate(() => document.fonts.ready.then(() => true));
        const trailing = await table.locator("thead th:nth-last-child(-n+3)").evaluateAll((cells) =>
            cells.map((cell) => {
                const range = document.createRange();
                range.selectNodeContents(cell);
                const text = range.getBoundingClientRect();
                const css = getComputedStyle(cell);
                return {
                    heading: cell.innerText,
                    width: cell.getBoundingClientRect().width,
                    spare:
                        cell.clientWidth -
                        parseFloat(css.paddingLeft) -
                        parseFloat(css.paddingRight) -
                        text.width,
                    singleLine: text.height <= parseFloat(css.lineHeight) + 2,
                };
            }),
        );
        t.diagnostic(JSON.stringify({ stacked, trailing }));
        for (const column of trailing) {
            assert.ok(
                column.singleLine && column.spare >= -1 && column.spare < 12,
                JSON.stringify(column),
            );
        }
        const gaps = await row.locator(".packet-reception-code").evaluate((code) => {
            const cell = code.closest("td").getBoundingClientRect();
            const range = document.createRange();
            range.selectNodeContents(code);
            const text = range.getBoundingClientRect();
            return {
                left: text.left - cell.left,
                right: cell.right - text.right,
                fits: code.clientWidth >= code.scrollWidth,
            };
        });
        assert.ok(gaps.fits && Math.abs(gaps.left - gaps.right) <= 2, JSON.stringify(gaps));
    };
    await checkColumns(false);
    const labels = await page.evaluate(async () =>
        (await import("/tests/app-agent.mjs")).agent.snapshot().map((entry) => entry.label),
    );
    assert.ok(labels.includes("Packet view"), labels.join(","));
    const opening = requests.length;
    await row.press("Enter");
    await panel.getByText("a1 → b2", { exact: true }).waitFor();
    assert.deepEqual(
        requests
            .slice(opening)
            .filter((r) => r.operationName.startsWith("Group"))
            .map((r) => r.operationName),
        ["GroupOverview"],
    );
    await panel.locator(".ks-route-badge").getByText(scopeName, { exact: true }).waitFor();
    await row.press("ArrowDown");
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    await page.keyboard.press("ArrowUp");
    await panel.getByText("a1 → b2", { exact: true }).waitFor();
    assert.ok(!requests.slice(defaultStart).some((r) => r.operationName === "GroupReceptions"));
    const grip = page.getByRole("separator", { name: "Resize group overview" });
    const start = await grip.boundingBox();
    await grip.press("ArrowLeft");
    const moved = await grip.boundingBox();
    assert.ok(moved.x < start.x);
    await page.mouse.move(moved.x + moved.width / 2, moved.y + 20);
    await page.mouse.down();
    await page.mouse.move(moved.x + 45, moved.y + 20, { steps: 5 });
    await page.mouse.up();
    assert.ok((await grip.boundingBox()).x > moved.x);
    await page.setViewportSize({ width: 1100, height: 900 });
    await checkColumns(true);
    await page.setViewportSize({ width: 1440, height: 900 });
    await panel.getByRole("region", { name: "Observers" }).getByText(observer.name).waitFor();
    const firstHeard = row.locator("time");
    const age = await firstHeard.evaluate((time) => time.firstChild.textContent);
    assert.equal(
        age,
        new Intl.RelativeTimeFormat("en-US", { style: "narrow", numeric: "auto" }).format(
            -1,
            "minute",
        ),
    );
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await panel.getByText("All 11").click();
    await panel.getByText("No recorded hops").waitFor();
    await panel.getByText("Matching 7").click();
    await panel.getByText("Load more paths").click();
    await panel.getByText("a1 → b2 → d4").click();
    await panel.getByText("Load more receptions").click();
    await panel.getByText(/Possible repeat · 2 receptions/).waitFor();
    await panel.getByText("Matching wire packet").click();
    await page.locator(`[data-overview-reception="${other}"]`).waitFor();
    await page.getByText("View packet group").waitFor();
    await page.getByRole("button", { name: "Back to group overview" }).click();
    await panel.locator('[aria-current="true"]').waitFor();
    await panel.getByText("a1 → b2 → d4").click();
    await page.waitForURL(
        (url) => !url.searchParams.has("reception") && !url.searchParams.has("path"),
    );
    await panel.getByText("All 11").click();
    await panel.getByText("No recorded hops").click();
    const pathGate = Promise.withResolvers();
    holdOverview = pathGate.promise;
    failOverview = true;
    const pathRequest = page.waitForRequest(
        (r) =>
            r.url() === `${origin}/graphql` && r.postDataJSON().operationName === "GroupOverview",
    );
    await panel.getByText("Matching 7").click();
    await pathRequest;
    assert.equal(new URL(page.url()).searchParams.get("path"), "empty");
    pathGate.resolve();
    const retryPath = panel.getByRole("button", { name: "Retry refreshing group", exact: true });
    await retryPath.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("path"), "empty");
    failOverview = false;
    await retryPath.click();
    await page.waitForURL((url) => !url.searchParams.has("path"));
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.locator(`[data-reception-id="${other}"][data-selected]`).waitFor();
    const first = table.locator(`[data-reception-id="${rx}"]`);
    assert.equal(await first.locator("time").evaluate((time) => time.firstChild.textContent), age);
    for (const [id, code] of [
        [rx, "8WX2N7KM4P"],
        [other, "8WX2N7KM4P5"],
    ]) {
        const cell = table.locator(`[data-reception-id="${id}"] .packet-reception-code`);
        assert.equal(await cell.getAttribute("title"), code);
        assert.equal(
            await cell.evaluate((el) => el.scrollWidth > el.clientWidth),
            code.length > 10,
            code,
        );
        assert.equal(await cell.evaluate((el) => getComputedStyle(el).textOverflow), "ellipsis");
    }
    await page.getByRole("button", { name: "Full overview" }).click();
    const expectRetained = async (navigate) => {
        const gate = Promise.withResolvers();
        holdHistory = gate.promise;
        const request = page.waitForRequest(
            (r) =>
                r.url() === `${origin}/graphql` &&
                r.postDataJSON().operationName === "PacketGroupHistory",
        );
        await navigate();
        await request;
        try {
            await first.waitFor();
            assert.ok(await first.evaluate((el) => !!el.closest("[inert]")));
            assert.ok(await page.locator("[data-histogram-bucket]").first().isVisible());
        } finally {
            gate.resolve();
        }
        await row.waitFor();
    };
    await expectRetained(() => page.getByText("View packet group").click());
    await panel.locator('[aria-current="true"]').waitFor();
    await page.goBack();
    await first.waitFor();
    await expectRetained(() => page.goForward());
    await panel.locator('[aria-current="true"]').waitFor();
    await page.reload();
    await panel.locator('[aria-current="true"]').waitFor();
    assert.ok(requests.some((r) => r.operationName === "GroupPaths" && r.key === "long"));
    assert.ok(requests.some((r) => r.operationName === "GroupReceptions" && r.reception === other));
    const liveStart = requests.length;
    updated = 1;
    send(hearing(other));
    send(hearing(other));
    await row.getByText("4/5", { exact: true }).waitFor();
    await row.locator('.ks-route-badge [title="Unresolved MeshCore scope: BEEF"]').waitFor();
    await panel.getByText("Matching 8").waitFor();
    const refresh = requests.slice(liveStart);
    assert.equal(
        refresh.filter((r) => r.operationName === "GroupOverview" && r.id === group).length,
        1,
    );
    assert.equal(refresh.filter((r) => r.operationName === "PacketGroupHistory").length, 0);
    assert.equal(await firstHeard.getAttribute("datetime"), at(0));
    assert.equal(
        await page.locator("[data-reception-id]").first().getAttribute("data-reception-id"),
        group,
    );
    await page.locator("[data-histogram-bucket]").last().hover();
    await page.getByText("2 groups", { exact: true }).waitFor();
    updated = 2;
    await liveSocket.close({ code: 4000, reason: "Test reconnect" });
    await page.waitForFunction(
        async () =>
            (await import("/src/live-activity.ts")).liveActivityStore.getState().transportStatus ===
            "disconnected",
    );
    await page.evaluate(async () =>
        (await import("/src/nodes/node-registry-sync.ts")).reconnectNodeRegistry(),
    );
    await row.getByText("5/6", { exact: true }).waitFor();
    await panel.getByText("All 13").waitFor();
    assert.equal(await row.count(), 1);
    const pause = (value) =>
        page.evaluate(
            async (paused) =>
                (await import("/src/live-activity.ts")).liveActivityStore
                    .getState()
                    .setActivityPaused(paused),
            value,
        );
    await pause(true);
    offPage = true;
    updated = 3;
    await pause(false);
    await row.getByText("6/7", { exact: true }).waitFor();
    assert.equal(
        await page.locator("[data-reception-id]").first().getAttribute("data-reception-id"),
        group,
    );
    assert.ok(
        !requests
            .slice(defaultStart)
            .some((r) => r.operationName === "PacketGroupHistory" && r.aroundReceptionId),
    );
    await row.press("ArrowDown");
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    await row.getByText("6/7", { exact: true }).waitFor();
    updated = 4;
    send(hearing(uuid(61)));
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("061"),
    );
    await advanceReconciliation();
    await row.getByText("7/8", { exact: true }).waitFor();
    updated = 3;
    send(hearing(uuid(62)));
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("062"),
    );
    await advanceReconciliation();
    await row.getByText("6/7", { exact: true }).waitFor();
    offPage = false;
    await page.keyboard.press("ArrowUp");
    await panel.getByText("a1 → b2", { exact: true }).waitFor();
    await panel.getByText("Load more paths").click();
    await panel.getByText("a1 → b2 → d4").click();
    await panel.getByText("Load more receptions").click();
    await panel.getByText("Matching wire packet").click();
    await page.getByRole("button", { name: "Back to group overview" }).click();
    unmatched = true;
    await panel.getByText("All 14").click();
    await panel.getByText("Outside current filters or search").waitFor();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.locator(`[data-reception-id="${rx}"][data-selected]`).waitFor();
    await mode.getByRole("radio", { name: "Groups" }).click();
    await panel.locator('[aria-current="true"]').waitFor();
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    const term = "G-7K3M9X2W";
    const search = page.getByRole("searchbox", { name: /^Search packets/ });
    await search.fill(term);
    await search.press("Enter");
    await page.waitForURL((url) => url.searchParams.get("packetSearch") === term);
    await row.waitFor();
    assert.ok(
        requests.some((r) => r.operationName === "PacketGroupHistory" && r.search?.term === term),
    );
    assert.ok(
        requests
            .filter((r) => r.operationName.endsWith("Histogram"))
            .every((r) => !r.search && !r.refreshCursor),
    );
    revoked = true;
    await search.press("Enter");
    await page.getByText("No group matches this selection.").waitFor();
    assert.equal(await row.count(), 0);
    assert.equal(await panel.count(), 0);
    revoked = false;
    await search.press("Enter");
    await panel.locator('[aria-current="true"]').waitFor();
    const startUnrelated = requests.length;
    for (let i = 0; i < 40; i++)
        send({ ...hearing(uuid(6000 + i)), sharedPayloadId: uuid(7000 + i) });
    await waitForLive(uuid(6039));
    const refreshedInspector = page.waitForResponse(
        (r) =>
            r.url() === `${origin}/graphql` &&
            r.request().postDataJSON().operationName === "GroupOverview",
    );
    send(hearing(uuid(6040)));
    await refreshedInspector;
    await panel.getByText("Refreshing group…").waitFor({ state: "hidden" });
    assert.equal(
        requests.slice(startUnrelated).filter((r) => r.operationName === "PacketGroupHistory")
            .length,
        0,
    );
    const reconcileSearch = async () => {
        const checkedHistory = page.waitForResponse(
            (r) =>
                r.url() === `${origin}/graphql` &&
                r.request().postDataJSON().operationName === "PacketGroupHistory",
        );
        await advanceReconciliation();
        await checkedHistory;
    };
    await reconcileSearch();
    assert.equal(
        requests.slice(startUnrelated).filter((r) => r.operationName === "PacketGroupHistory")
            .length,
        1,
    );
    send({ ...hearing(uuid(66)), sharedPayloadId: uuid(701) });
    await waitForLive(uuid(66));
    await reconcileSearch();
    assert.equal(
        requests.slice(startUnrelated).filter((r) => r.operationName === "GroupOverview").length,
        1,
    );
    revoked = true;
    send({ ...hearing(uuid(67)), sharedPayloadId: uuid(700) });
    await waitForLive(uuid(67));
    await advanceReconciliation();
    await page.getByText("No group matches this selection.").waitFor();
    assert.equal(await row.count(), 0);
    assert.equal(await panel.count(), 0);
    revoked = false;
    await search.press("Enter");
    await panel.locator('[aria-current="true"]').waitFor();
    offPage = true;
    await page.reload();
    await row.waitFor();
    await page.locator(`[data-reception-id="${uuid(999)}"]`).waitFor();
    await page.locator(`[data-reception-id="${standalone}"]`).waitFor();
    assert.ok(
        requests.some(
            (r) =>
                r.aroundReceptionId === rx &&
                r.search?.term === term &&
                r.filter.regionCodes.length === 2,
        ),
    );
    assert.ok(requests.some((r) => r.before === "newer" && r.first === null && r.last === 32));
    assert.equal(await row.count(), 1);
    await panel.locator('[aria-current="true"]').click();
    await page.getByRole("button", { name: "Back to group overview" }).click();
    await panel.getByText("View on map").click();
    await page.getByRole("region", { name: "Map workspace" }).waitFor();
    const mapSearch = new URL(page.url()).searchParams;
    assert.equal(mapSearch.get("group"), group);
    assert.equal(mapSearch.get("path"), "long");
    assert.equal(mapSearch.get("reception"), rx);
    assert.equal(mapSearch.get("packetSearch"), term);
    await page.getByRole("link", { name: "Packets", exact: true }).click();
    await panel.locator('[aria-current="true"]').waitFor();
    await page.locator(`[data-reception-id="${standalone}"]`).waitFor();
    await page.locator(`[data-reception-id="${standalone}"]`).click();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.locator(`[data-reception-id="${standalone}"][data-selected]`).waitFor();
    await mode.getByRole("radio", { name: "Groups" }).click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    offPage = false;
    updated = 1234;
    await page.goto(`${origin}/packets`);
    const manyPaths = row.getByText("1237/1238", { exact: true });
    await manyPaths.waitFor();
    assert.ok(
        await manyPaths.evaluate(
            (el) => el.getBoundingClientRect().width <= el.closest("td").clientWidth,
        ),
    );
    updated = 3;
    const summaryGate = Promise.withResolvers();
    holdOverview = summaryGate.promise;
    failOverview = true;
    await page.goto(`${origin}/packets?group=${group}`);
    await panel.getByText("Matching 10").waitFor();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.getByText("Checking which reception to show…").waitFor({ state: "attached" });
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    summaryGate.resolve();
    const retrySummary = page.getByRole("button", { name: "Retry reception check" });
    await retrySummary.waitFor();
    await page.getByRole("button", { name: "Cancel reception check" }).click();
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await retrySummary.waitFor();
    failOverview = false;
    await retrySummary.click();
    await page.locator(`[data-reception-id="${rx}"][data-selected]`).waitFor();
    const authoritative = Promise.withResolvers();
    holdOverview = authoritative.promise;
    await page.goto(`${origin}/packets`);
    await row.getByText("6/7", { exact: true }).waitFor();
    await row.click();
    await panel.getByText("Matching 10").waitFor();
    updated = 4;
    authoritative.resolve();
    await panel.getByText("Matching 11").waitFor();
    await row.getByText("7/8", { exact: true }).waitFor();
    await panel.getByText("a1 → b2", { exact: true }).click();
    const pathButton = panel.locator("button.group-reception").first();
    await pathButton.focus();
    const failedRefresh = Promise.withResolvers();
    holdOverview = failedRefresh.promise;
    failOverview = true;
    const incoming = { ...hearing(uuid(82)), arrivedAt: at(8) };
    send(incoming);
    send(incoming);
    await panel.getByText("Matching 12").waitFor();
    await panel.getByText("Refreshing group…").waitFor();
    assert.ok(await pathButton.evaluate((el) => document.activeElement === el));
    failedRefresh.resolve();
    const retryOverview = panel.getByRole("button", {
        name: "Retry refreshing group",
        exact: true,
    });
    await retryOverview.waitFor();
    assert.ok(await pathButton.isVisible());
    failOverview = false;
    updated = 5;
    await retryOverview.click();
    await row.getByText("8/9", { exact: true }).waitFor();
    assert.ok(await pathButton.isVisible());
    const staleOverview = Promise.withResolvers();
    holdOverview = staleOverview.promise;
    send({ ...hearing(uuid(83)), arrivedAt: at(7) });
    await panel.getByText("Refreshing group…").waitFor();
    send({ ...hearing(uuid(84)), arrivedAt: at(9) });
    await panel.getByText("Matching 14").waitFor();
    staleOverview.resolve();
    await panel.getByText("Refreshing group…").waitFor({ state: "hidden" });
    assert.ok(await panel.getByText("Matching 14").isVisible());
    updated = 7;
    await row.getByText("10/11", { exact: true }).waitFor();
    const standaloneRow = page.locator(`[data-reception-id="${standalone}"]`);
    await standaloneRow.click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    const oldBatch = Promise.withResolvers();
    holdLookup = oldBatch.promise;
    const isBatch = (r) =>
        r.url() === `${origin}/graphql` && r.postDataJSON().operationName === "PacketGroupsByIds";
    const oldRequest = page.waitForRequest(isBatch);
    send(hearing(uuid(86)));
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("086"),
    );
    await advanceReconciliation();
    await oldRequest;
    updated = 8;
    await row.click();
    await row.getByText("11/12", { exact: true }).waitFor();
    await standaloneRow.click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    const oldResponse = page.waitForResponse((r) => isBatch(r.request()));
    oldBatch.resolve();
    await oldResponse;
    await page.evaluate(
        () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))),
    );
    assert.ok(await row.getByText("11/12", { exact: true }).isVisible());
    updated = 3;
    failMembership = true;
    await page.goto(`${origin}/packets?group=${group}&reception=${other}`);
    await panel.getByText("Couldn’t load paths.").waitFor();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    const retry = page.getByRole("button", { name: "Retry reception check" });
    await retry.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    failMembership = false;
    unmatched = false;
    await retry.click();
    await page.locator(`[data-reception-id="${other}"][data-selected]`).waitFor();
    await page.goto(`${origin}/packets?group=${group}&reception=${rx}`);
    await panel.locator('[aria-current="true"]').waitFor();
    await page.setViewportSize({ width: 390, height: 844 });
    await page.getByRole("dialog").locator("[data-overview-group]").waitFor();
    assert.ok(await panel.evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
    await page.getByRole("dialog").getByRole("button", { name: "Hide details" }).click();
    await row.locator('.ks-route-badge [title="Unresolved MeshCore scope: BEEF"]').waitFor();
    assert.equal(await row.locator("time").count(), 1);
    assert.doesNotMatch(await row.innerText(), /\bRx\b|Vilnius 1/);
    await page.locator(`[data-reception-id="${standalone}"]`).click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    assert.equal(await page.getByText("View packet group").count(), 0);
    await page.goto(`${origin}/packets`);
    await row.waitFor();
    const pending = Promise.withResolvers();
    holdHistory = pending.promise;
    const switching = page.waitForRequest(
        (request) =>
            request.url() === `${origin}/graphql` &&
            request.postDataJSON()?.operationName === "PacketHistory",
    );
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await switching;
    assert.ok(await row.isVisible());
    await mode.getByRole("radio", { name: "Groups" }).click();
    await page.waitForURL((url) => url.searchParams.get("packetMode") === "groups");
    pending.resolve();
    await row.click();
    await page.getByRole("dialog").locator("[data-overview-group]").waitFor();
    await page.setViewportSize({ width: 1440, height: 900 });
    sequence = Array.from({ length: 128 }, (_, index) => 1000 - index);
    await page.goto(`${origin}/packets`);
    await waitCount(32);
    const beforeTraffic = requests.length;
    for (let i = 0; i < 100; i++)
        send({
            ...hearing(uuid(3000 + i)),
            arrivedAt: `2026-11-20T14:00:07.${String(i).padStart(3, "0")}Z`,
            sharedPayloadId: uuid(1000 - (i % 32)),
        });
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("3099"),
    );
    assert.ok(
        !requests
            .slice(beforeTraffic)
            .some((r) =>
                ["PacketGroup", "PacketGroupsByIds", "GroupOverview"].includes(r.operationName),
            ),
    );
    failBatch = true;
    await advanceReconciliation();
    await retryBatch.waitFor();
    const batches = requests
        .slice(beforeTraffic)
        .filter((r) => r.operationName === "PacketGroupsByIds");
    assert.equal(batches.length, 1);
    assert.equal(new Set(batches[0].ids).size, 32);
    failBatch = false;
    await retryBatch.click();
    await retryBatch.waitFor({ state: "hidden" });
    await advanceReconciliation();
    await page.evaluate(
        () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))),
    );
    assert.equal(
        requests.slice(beforeTraffic).filter((r) => r.operationName === "PacketGroupsByIds").length,
        2,
    );
    const focused = page.locator(`[data-reception-id="${uuid(990)}"]`);
    await focused.focus();
    const gateLookup = Promise.withResolvers();
    holdLookup = gateLookup.promise;
    const lookup = page.waitForRequest(
        (request) =>
            request.url() === `${origin}/graphql` &&
            request.postDataJSON().operationName === "PacketGroupsByIds",
    );
    const liveUpdate = (id, n) => send({ ...hearing(uuid(n)), sharedPayloadId: uuid(id) });
    updated = 5;
    liveUpdate(990, 71);
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("071"),
    );
    await advanceReconciliation();
    await lookup;
    await bottom();
    await waitCount(64);
    updated = 6;
    liveUpdate(990, 72);
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("072"),
    );
    await advanceReconciliation();
    gateLookup.resolve();
    await focused.getByText("9/10", { exact: true }).waitFor();
    const beforeSplit = requests.length;
    updated = 7;
    for (let i = 0; i < 33; i++) liveUpdate(1000 - i, 4000 + i);
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("4032"),
    );
    await advanceReconciliation();
    await focused.getByText("10/11", { exact: true }).waitFor();
    const split = requests
        .slice(beforeSplit)
        .filter((r) => r.operationName === "PacketGroupsByIds");
    assert.deepEqual(
        split.map((r) => r.ids.length),
        [32, 1],
    );
    assert.equal(new Set(split.flatMap((r) => r.ids)).size, 33);
    await scroll.evaluate((el) => {
        el.scrollTop = 40 * 38;
    });
    const reading = page.locator(`[data-reception-id="${uuid(960)}"]`);
    const position = (await reading.boundingBox()).y;
    const beforeBurst = Number(await table.getAttribute("aria-rowcount"));
    sequence.unshift(...Array.from({ length: 72 }, (_, i) => 1072 - i));
    liveUpdate(1072, 73);
    await waitCount(beforeBurst);
    assert.ok(await focused.evaluate((el) => document.activeElement === el));
    assert.equal((await reading.boundingBox()).y, position);
    for (const cursor of ["1041", "1009", "977", "945", "913", "881"]) {
        if (requests.some((r) => r.after === cursor)) continue;
        const pageLoaded = page.waitForResponse(
            (response) =>
                response.url() === `${origin}/graphql` &&
                response.request().postDataJSON().variables.after === cursor,
        );
        await bottom();
        await pageLoaded;
        await page.evaluate(
            () =>
                new Promise((resolve) =>
                    requestAnimationFrame(() => requestAnimationFrame(resolve)),
                ),
        );
    }
    await waitCount(200);
    await bottom();
    await page.locator(`[data-reception-id="${uuid(873)}"]`).waitFor();
    assert.equal(await table.getAttribute("aria-rowcount"), "201");
    assert.equal(await focused.count(), 1);
    const late = uuid(950);
    sequence = sequence.filter((number) => number !== 950);
    await page.reload();
    await waitCount(32);
    for (let count = 64; count <= 128; count += 32) {
        await bottom();
        await waitCount(count);
    }
    sequence.splice(sequence.indexOf(949), 0, 950);
    const beforeLate = Number(await table.getAttribute("aria-rowcount"));
    liveUpdate(950, 94);
    await waitCount(beforeLate);
    await scroll.evaluate((el) => {
        el.scrollTop = 118 * 40;
    });
    const lateRow = page.locator(`[data-reception-id="${late}"]`);
    await lateRow.waitFor();
    assert.equal(await lateRow.getAttribute("aria-rowindex"), "124");
    sequence = undefined;
    updated = 0;
    await t.test("reopening hidden details refreshes the cached group exactly once", async () => {
        await page.goto(`${origin}/packets?group=${group}`);
        await panel.getByText("a1 → b2", { exact: true }).waitFor();
        await page.getByText("Hide details", { exact: true }).click();
        const reopen = Promise.withResolvers();
        holdOverview = reopen.promise;
        const beforeReopen = requests.length;
        await page.getByRole("button", { name: "Show details" }).click();
        await panel.getByText("Matching 7").waitFor();
        await panel.getByText("Refreshing group…").waitFor({ timeout: 2000 });
        scopeName = "#reopened";
        reopen.resolve();
        await panel.locator(".ks-route-badge").getByText(scopeName, { exact: true }).waitFor();
        assert.equal(
            requests.slice(beforeReopen).filter((r) => r.operationName === "GroupOverview").length,
            1,
        );
    });
    holdOverview = undefined;
    await t.test(
        "a displaced path stays expanded and focused during lookup and failure",
        async () => {
            await page.goto(`${origin}/packets?group=${group}`);
            await panel.getByText("a1 → b2", { exact: true }).click();
            const readingPath = panel.locator("button.group-reception").first();
            await readingPath.focus();
            const readingY = (await readingPath.boundingBox()).y;
            const displaced = Promise.withResolvers();
            holdPath = displaced.promise;
            displacePath = failPath = true;
            const lookupPath = page.waitForRequest(
                (r) =>
                    r.url() === `${origin}/graphql` && r.postDataJSON().variables.key === "short",
            );
            send(hearing(uuid(60)));
            await lookupPath;
            assert.ok(await readingPath.evaluate((el) => document.activeElement === el));
            assert.equal((await readingPath.boundingBox()).y, readingY);
            displaced.resolve();
            const retryLookup = panel.getByRole("button", { name: "Retry loading paths" });
            await retryLookup.waitFor();
            assert.ok(await readingPath.evaluate((el) => document.activeElement === el));
            assert.equal((await readingPath.boundingBox()).y, readingY);
            failPath = false;
            await retryLookup.click();
            await retryLookup.waitFor({ state: "hidden" });
            await readingPath.waitFor();
        },
    );
    displacePath = failPath = false;
    await t.test("automatic path cleanup preserves a pending mode switch", async () => {
        updated = 1;
        const membershipGate = Promise.withResolvers();
        holdMembership = membershipGate.promise;
        await page.goto(
            `${origin}/packets?group=${group}&reception=${other}&path=empty&evidence=all`,
        );
        await panel.getByText("No recorded hops").waitFor();
        await panel.getByText("No recorded hops").click();
        await panel.getByText("No recorded hops").click();
        const cleanupGate = Promise.withResolvers();
        holdPath = cleanupGate.promise;
        await panel.getByText("Matching 8").click();
        await mode.getByRole("radio", { name: "Receptions" }).click();
        await page.getByText("Checking which reception to show…").waitFor({ state: "attached" });
        cleanupGate.resolve();
        await page.waitForURL(
            (url) => !url.searchParams.has("path") && url.searchParams.get("group") === group,
        );
        await page.getByText("Checking which reception to show…").waitFor({ state: "attached" });
        membershipGate.resolve();
        await page.locator(`[data-reception-id="${other}"][data-selected]`).waitFor();
    });
    await t.test("choosing another row cancels a pending mode switch", async () => {
        const membershipGate = Promise.withResolvers();
        holdMembership = membershipGate.promise;
        await page.goto(`${origin}/packets?group=${group}&reception=${rx}`);
        await panel.getByText("Matching 8").waitFor();
        await mode.getByRole("radio", { name: "Receptions" }).click();
        const checking = page.getByText("Checking which reception to show…");
        await checking.waitFor({ state: "attached" });
        await standaloneRow.click();
        await checking.waitFor({ state: "detached" });
        membershipGate.resolve();
        await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
        assert.equal(new URL(page.url()).searchParams.get("packetMode"), "groups");
    });
    assert.deepEqual(errors, []);
});
