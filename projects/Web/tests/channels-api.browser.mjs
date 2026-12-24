import assert from "node:assert/strict";
import { mkdir, readFile } from "node:fs/promises";
import { after, before, test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { buildSchema, parse, validate } from "graphql";
import { chromium } from "playwright";
import { createServer } from "vite";

const socketUrl = "ws://127.0.0.1:5100/graphql/ws";
let origin;
let vite;
let browser;
before(async () => {
    vite = await createServer({
        envFile: false,
        define: { "import.meta.env.PULSAS_GRAPHQL_SOCKET_URL": JSON.stringify(socketUrl) },
        cacheDir: "../../.tmp/vite-channels-api-test",
        server: { port: 0, hmr: false, ws: false, watch: null },
        logLevel: "silent",
    });
    await vite.listen();
    origin = `http://127.0.0.1:${vite.httpServer.address().port}`;
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
});
after(async () => {
    await browser?.close();
    await vite?.close();
});

const instant = (index) => new Date(Date.UTC(2026, 10, 20, 10, index)).toISOString();
const packet = (id = "packet-a", routeType = "FLOOD") => ({
    __typename: "MeshPacket",
    id,
    shortHash: id === "packet-a" ? "A47048" : "A47049",
    routeType,
    payload: { type: 5 },
    pathPrefixWidth: "ONE_BYTE",
    pathHops: [{ prefix: "4A" }, { prefix: "B7" }],
});
const channel = (id = "public", name = "Public") => ({
    __typename: "MeshChannel",
    id,
    name,
    kind: id === "field-test" ? "UNKNOWN" : "STANDARD_PUBLIC",
    latestMessage: { firstArrivedAt: instant(48) },
});
const diagnosticMessage = "Packet text stays text: <img src=x onerror=alert(1)>";
const messageId = (index) => `feb10000-0000-4000-8000-${String(index).padStart(12, "0")}`;
const groupId = messageId(1000);
const message = (index) => ({
    id: messageId(index),
    text: index === 47 ? diagnosticMessage : `Arrival message ${index}`,
    claimedSenderName: index === 44 ? null : "Claimed sender",
    sentAt: instant(48 - index),
    firstArrivedAt: index === 47 ? "2026-11-20T10:47:00.123Z" : instant(index),
    lastArrivedAt: instant(index + 1),
    firstPacket: packet(),
    receptionCount: index === 47 ? 6 : index === 46 ? 1 : 0,
});
const reception = (index) => ({
    __typename: "MeshPacketReception",
    id: messageId(2000 + index),
    sharedPayloadId: groupId,
    region: { code: "KUN" },
    broker: { name: "Test broker" },
    pathAssessment: null,
    arrivedAt: instant(5 - index),
    heardAt: index === 0 ? null : instant(4 - index),
    rssi: index === 0 ? null : -83,
    snr: index === 0 ? null : 8.5,
    observer:
        index === 0
            ? null
            : {
                  id: `observer-${index % 2}`,
                  name: `Observer ${index % 2}`,
                  publicKey: "A".repeat(64),
                  matchingNode: {
                      id: messageId(999),
                      publicKey: "A".repeat(64),
                      name: "Roof antenna",
                      role: "RESERVED5",
                  },
              },
    packet:
        index === 0
            ? { __typename: "MeshPacketDecodeError", message: "Packet decoding failed" }
            : packet(
                  index % 3 === 0 ? "packet-b" : "packet-a",
                  index % 3 === 0 ? "DIRECT" : "FLOOD",
              ),
});
const connection = (items, hasNextPage, cursor) => ({
    edges: items.map((node, index) => ({ node, cursor: `${cursor}-${index}` })),
    pageInfo: { hasNextPage, endCursor: hasNextPage ? cursor : null },
});

function packetEvidence(operation, variables, scenario) {
    const items = [5, 4, 3, 2, 1, 0].map(reception);
    scenario.evidenceItems?.(items);
    if (operation === "PacketReceptionOverview")
        return { meshPacketReceptionById: items.find((item) => item.id === variables.id) };
    assert.equal(variables.id, groupId);
    assert.equal(variables.scope, "FULL");
    const summary = {
        firstReceptionId: items[0].id,
        firstArrivedAt: items[0].arrivedAt,
        lastArrivedAt: items.at(-1).arrivedAt,
        receptionCount: 6,
        pathCount: 1,
        possibleRepeatCount: 0,
        unknownPathReceptionCount: 0,
        regionCount: 1,
        firstRegionCodes: ["KUN"],
        observerCount: 2,
        routeTypes: ["FLOOD", "DIRECT"],
    };
    const page = variables.reception
        ? items.filter((item) => item.id === variables.reception)
        : variables.after
          ? items.slice(3)
          : items.slice(0, 3);
    if (scenario.duplicates && variables.after) page.unshift(items[2]);
    return {
        meshPacketGroupById: {
            __typename: "MeshPacketGroup",
            id: groupId,
            displayAlias: "G-000048",
            payloadType: "GROUP_TEXT",
            payloadVersion: 0,
            payload: {
                __typename: "GroupTextPayload",
                type: 5,
                channelHash: "12",
                chatMessage: null,
            },
            scopeName: items[0].packet.scopeName,
            summary,
            full: summary,
            evidence: {
                regions: {
                    edges: [
                        {
                            node: { code: "KUN" },
                            receptionCount: 6,
                            firstReceptionId: items[0].id,
                            firstArrivedAt: items[0].arrivedAt,
                        },
                    ],
                    pageInfo: { hasNextPage: false },
                },
                paths: connection(
                    [
                        {
                            key: "relays",
                            receptionCount: 6,
                            possibleRepeatCount: 0,
                            path: {
                                kind: "FLOOD_HISTORY",
                                prefixWidth: "ONE_BYTE",
                                prefixes: ["4A", "B7"],
                            },
                        },
                    ],
                    false,
                ),
                receptions: {
                    edges: page.map((node) => ({
                        node,
                        pathKey: "relays",
                        matchesSelection: true,
                        matchesWire: false,
                        possibleRepeat: false,
                    })),
                    pageInfo: {
                        hasNextPage: !variables.after && !variables.reception,
                        endCursor: "receptions-next",
                    },
                },
            },
        },
    };
}

async function withChannels(options, verify, search = "", scenario = {}) {
    const page = await browser.newPage({
        viewport: { width: 1440, height: 900 },
        reducedMotion: "reduce",
        serviceWorkers: "block",
        ...options,
    });
    const errors = [];
    page.setDefaultTimeout(10000);
    const blocked = [];
    const calls = [];
    const failures = new Set();
    const operations = [];
    const pongs = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.routeWebSocket("**/*", (socket) => {
        const url = new URL(socket.url());
        if (url.href !== socketUrl) {
            const viteProbe =
                url.pathname === "/" &&
                url.searchParams.has("token") &&
                (url.origin === origin.replace("http:", "ws:") ||
                    url.origin === "ws://127.0.0.1:0");
            if (!viteProbe) blocked.push(`${url.origin}${url.pathname}`);
            return socket.close();
        }
        if (!scenario.live) return socket.close();
        socket.onMessage((raw) => {
            const frame = JSON.parse(raw);
            if (frame.type === "connection_init")
                socket.send(JSON.stringify({ type: "connection_ack" }));
            if (frame.type === "pong") pongs.push(frame.payload);
            if (frame.type === "subscribe") operations.push({ socket, ...frame });
            if (frame.type === "complete") {
                const operation = operations.find(({ id }) => frame.id === id);
                if (operation) operation.cancelled = true;
            }
        });
        socket.onClose(() => {
            for (const operation of operations) {
                if (operation.socket === socket) operation.closed = true;
            }
        });
    });
    await page.route("**/*", async (route) => {
        const request = route.request();
        const target = new URL(request.url());
        if (target.origin !== origin) {
            blocked.push(target.href);
            return route.abort();
        }
        if (target.pathname === "/geography/areas.geojson") return route.fulfill({ status: 404 });
        if (target.pathname === "/graphql") {
            const body = request.postDataJSON();
            const query = body.query;
            if (body.operationName === "NodeObservers") {
                return route.fulfill({
                    json: { data: { observers: connection([], false, null) } },
                });
            }
            if (query.startsWith("query NodeRegistry(")) {
                return route.fulfill({
                    json: { data: { meshNodes: connection([], false, null) } },
                });
            }
            calls.push(body);
            const variables = body.variables ?? {};
            if (
                [
                    "GroupOverview",
                    "GroupPaths",
                    "GroupReceptions",
                    "PacketReceptionOverview",
                ].includes(body.operationName)
            ) {
                if (variables.after && scenario.fail === "receptions-true")
                    return route.fulfill({ json: { errors: [{ message: "Page unavailable" }] } });
                return route.fulfill({
                    json: { data: packetEvidence(body.operationName, variables, scenario) },
                });
            }
            assert.match(query, /^query (Channels|ChannelMessages|LinkedMessage|MessageGroup)\(/);
            if (!query.startsWith("query MessageGroup("))
                assert.doesNotMatch(query, /packetPayload/);
            if (query.startsWith("query LinkedMessage(")) {
                const schema = buildSchema(
                    await readFile(new URL("../graphql/gateway.graphql", import.meta.url), "utf8"),
                );
                assert.deepEqual(validate(schema, parse(query)), []);
                return route.fulfill({
                    json: { data: { meshChannelMessageById: scenario.linked } },
                });
            }
            const kind = query.includes("meshChannelMessageById")
                ? "receptions"
                : query.includes("meshChannelById")
                  ? "messages"
                  : "directory";
            const after = variables.after ?? null;
            const failHistory =
                kind === "messages" &&
                (await scenario.beforeHistory?.(variables.id ?? variables.channelId, after));
            const failure = `${kind}-${Boolean(after)}`;
            if (
                failHistory ||
                scenario.fail === failure ||
                (scenario.failOnce === failure && !failures.has(failure))
            ) {
                failures.add(failure);
                return route.fulfill({
                    json: { errors: [{ message: "Test connection failure" }] },
                });
            }
            if (scenario.delay) await new Promise((resolve) => setTimeout(resolve, scenario.delay));
            let data;
            if (kind === "directory") {
                const items =
                    scenario.completeDirectory ??
                    (after
                        ? [channel("quiet", "#off-grid")]
                        : [channel(), channel("field-test", "Field test")]);
                data = {
                    meshChannels: connection(
                        items,
                        !scenario.completeDirectory && !after,
                        "directory-next",
                    ),
                };
            } else if (kind === "messages") {
                const id = variables.id ?? variables.channelId;
                const items =
                    id === "quiet"
                        ? []
                        : id === "field-test"
                          ? [message(47), message(46)]
                          : Array.from({ length: after === "history-2" ? 8 : 20 }, (_, index) =>
                                message((after === "history-2" ? 7 : after ? 27 : 47) - index),
                            );
                if (scenario.messageText !== undefined && items[0]?.id === messageId(47))
                    items[0].text = scenario.messageText;
                scenario.historyItems?.(items, after);
                if (scenario.duplicates && after) items.unshift(message(28));
                data = {
                    meshChannelById:
                        id === "missing"
                            ? { __typename: "MeshChannelNotFoundError", message: "Not found" }
                            : {
                                  ...channel(
                                      id,
                                      id === "quiet"
                                          ? "#off-grid"
                                          : id === "field-test"
                                            ? "Field test"
                                            : "Public",
                                  ),
                                  messages: connection(
                                      items,
                                      id === "public" && after !== "history-2",
                                      after ? "history-2" : "history-1",
                                  ),
                              },
                };
            } else {
                assert.match(query, /packetPayload\s*\{\s*id\s*\}/);
                data = {
                    meshChannelMessageById: scenario.emptyEvidence
                        ? null
                        : {
                              __typename: "MeshChannelMessage",
                              id: scenario.returnedMessage ?? variables.id,
                              channel: {
                                  id:
                                      scenario.channel ??
                                      new URL(page.url()).searchParams.get("channel"),
                              },
                              packetPayload: { id: groupId },
                          },
                };
            }
            return route.fulfill({ json: { data } });
        }
        if (
            /^\/(api|graphql)(\/|$)/.test(target.pathname) ||
            (["fetch", "xhr"].includes(request.resourceType()) &&
                !target.pathname.startsWith("/src/"))
        ) {
            blocked.push(target.href);
            return route.abort();
        }
        if (scenario.agent && request.isNavigationRequest()) {
            const response = await route.fetch();
            const html = await response.text();
            const body = html.replace(
                /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                'src="/tests/app-agent.mjs"',
            );
            assert.notEqual(body, html);
            return route.fulfill({ response, body });
        }
        return route.continue();
    });
    try {
        assert.equal((await page.goto(`${origin}/channels${search}`)).status(), 200);
        await page.getByRole("region", { name: "Channels workspace", exact: true }).waitFor();
        await verify(page, calls, operations, pongs);
        assert.deepEqual(errors, []);
        assert.deepEqual(blocked, []);
    } finally {
        await page.close();
    }
}

const timeline = (page) => page.getByLabel("Message timeline", { exact: true });
const evidence = (page) => page.locator("#channel-message-evidence");
const rows = (page) => page.locator("[data-message-id]");
const browseChannel = (page, name) =>
    page.getByRole("button", {
        name: new RegExp(`^Browse ${RegExp.escape(name)} (?:Arrived |No messages$)`),
    });
const settled = (page) =>
    page.evaluate(
        () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))),
    );
async function noOverflow(page) {
    assert.ok(
        await page.evaluate(
            () =>
                document.documentElement.scrollWidth <= innerWidth &&
                document.documentElement.scrollHeight <= innerHeight,
        ),
        "Only workspace panes scroll",
    );
}
async function waitRows(page, count) {
    await page.waitForFunction(
        (count) => document.querySelectorAll("[data-message-id]").length === count,
        count,
    );
}

const channelOperations = (operations) =>
    operations.filter(({ payload }) => payload.query.includes("meshChannelMessageUpserted"));
const sendFrame = (operation, type, payload) =>
    operation.socket.send(JSON.stringify({ id: operation.id, type, payload }));
const addMessage = (operation, id, firstArrivedAt, fields = {}) =>
    sendFrame(operation, "next", {
        data: { meshChannelMessageUpserted: { ...message(47), id, firstArrivedAt, ...fields } },
    });
const messageRow = (page, id) => page.locator(`[data-message-id="${id}"]`);

async function eventually(check) {
    const deadline = Date.now() + 5000;
    for (;;) {
        try {
            return check();
        } catch (error) {
            if (Date.now() >= deadline) throw error;
            await delay(20);
        }
    }
}

function timelinePosition(page) {
    return timeline(page).evaluate((element) => {
        const top = element.getBoundingClientRect().top;
        const row = [...element.querySelectorAll("[data-message-id]")].find(
            (item) => item.getBoundingClientRect().bottom > top,
        );
        return { id: row.dataset.messageId, offset: row.getBoundingClientRect().top - top };
    });
}

test("a linked older message opens the exact evidence without draining channel history", async () => {
    const id = "fea00000-0000-4000-8000-000000000091";
    const linked = {
        ...message(1),
        id,
        __typename: "MeshChannelMessage",
        channel: { id: "public" },
    };
    await withChannels(
        {},
        async (page, calls) => {
            const panel = evidence(page);
            await panel.getByText(linked.text, { exact: true }).waitFor();
            await eventually(() =>
                assert.equal(
                    calls.find((call) => call.query.startsWith("query MessageGroup("))?.variables
                        .id,
                    id,
                ),
            );
            const schema = buildSchema(
                await readFile(new URL("../graphql/gateway.graphql", import.meta.url), "utf8"),
            );
            assert.deepEqual(
                validate(
                    schema,
                    parse(calls.find((call) => call.query.startsWith("query MessageGroup(")).query),
                ),
                [],
            );
            await panel.getByText("This message is outside the loaded history.").waitFor();
            assert.ok(
                !calls.some(
                    (call) =>
                        call.query.startsWith("query ChannelMessages(") && call.variables.after,
                ),
            );
            await panel.getByRole("button", { name: "Close group overview" }).click();
            await page.waitForURL(
                (url) =>
                    !url.searchParams.has("message") &&
                    url.searchParams.get("channel") === "public",
            );
            await panel.waitFor({ state: "hidden" });
        },
        `?channel=public&message=${id}`,
        { linked },
    );
});

test("a linked message from another channel never opens evidence", async () => {
    const id = "fea00000-0000-4000-8000-000000000092";
    const linked = {
        ...message(1),
        id,
        __typename: "MeshChannelMessage",
        channel: { id: "field-test" },
    };
    await withChannels(
        {},
        async (page, calls) => {
            await evidence(page).getByText("Linked message unavailable").waitFor();
            assert.equal(await page.locator('[data-message-id] [aria-expanded="true"]').count(), 0);
            assert.ok(!calls.some((call) => call.query.startsWith("query MessageGroup(")));
        },
        `?channel=public&message=${id}`,
        { linked },
    );
});

test("Channels verifies the selected message, channel and reception before showing evidence", async () => {
    const link = `?channel=public&message=${messageId(47)}&group=${messageId(888)}&inspect=reception&reception=${messageId(999)}`;
    for (const mismatch of [{ channel: "field-test" }, { returnedMessage: messageId(46) }]) {
        await withChannels(
            {},
            async (page, calls) => {
                await evidence(page)
                    .getByText("No packet group is available for this message.")
                    .waitFor();
                assert.ok(!calls.some((call) => call.operationName === "GroupOverview"));
            },
            link,
            mismatch,
        );
    }
    await withChannels(
        {},
        async (page, calls) => {
            const panel = evidence(page);
            await panel.getByText("Reception unavailable", { exact: true }).waitFor();
            assert.ok(!calls.some((call) => call.operationName === "PacketReceptionOverview"));
            assert.equal(
                calls.find((call) => call.operationName === "GroupOverview").variables.id,
                groupId,
            );
            await panel.getByRole("button", { name: "Back to group overview" }).click();
            await panel
                .and(page.getByRole("region", { name: "Packet group overview", exact: true }))
                .getByRole("button", { name: /Open first reception in KUN/ })
                .click();
            await panel.locator(`[data-overview-reception="${reception(5).id}"]`).waitFor();
            assert.ok(
                await panel
                    .and(page.getByRole("region", { name: "Reception details", exact: true }))
                    .isVisible(),
            );
            await page.evaluate(() =>
                Object.defineProperty(navigator, "clipboard", {
                    value: {
                        writeText: async (text) => {
                            window.copied = text;
                        },
                    },
                }),
            );
            await panel.getByRole("button", { name: "Copy link" }).click();
            assert.equal(await page.evaluate(() => window.copied), page.url());
            assert.equal(new URL(page.url()).searchParams.has("group"), false);
            await page.reload();
            await panel.locator(`[data-overview-reception="${reception(5).id}"]`).waitFor();
            await messageRow(page, messageId(46)).getByRole("button").click();
            await panel.getByText(message(46).text, { exact: true }).waitFor();
            await page.waitForURL((url) => url.searchParams.get("message") === messageId(46));
            assert.deepEqual(Object.fromEntries(new URL(page.url()).searchParams), {
                channel: "public",
                message: messageId(46),
            });
        },
        link,
    );
});

test("live canonical messages merge with delayed history and preserve the reader's anchor", async () => {
    const initial = Promise.withResolvers();
    const older = Promise.withResolvers();
    try {
        await withChannels(
            {},
            async (page, calls, operations, pongs) => {
                const op = await eventually(() => {
                    const active = channelOperations(operations);
                    assert.equal(active.length, 1);
                    return active[0];
                });
                assert.deepEqual(op.payload.variables, { channelId: "public" });
                const schema = buildSchema(
                    await readFile(new URL("../graphql/gateway.graphql", import.meta.url), "utf8"),
                );
                assert.deepEqual(validate(schema, parse(op.payload.query)), []);
                assert.doesNotMatch(op.payload.query, /packetPayload/);
                assert.equal(await rows(page).count(), 0, "history is still held");
                addMessage(op, "live-0", "2026-11-20T10:47:00.123002Z");
                addMessage(op, "live-b", "2026-11-20T10:47:00.123001Z");
                addMessage(op, messageId(47), "2026-11-20T10:47:00.123Z", {
                    text: "Canonical overlap from live",
                    receptionCount: 7,
                });
                addMessage(op, "live-a", "2026-11-20T10:47:00.123001Z");
                op.socket.send(
                    JSON.stringify({ type: "ping", payload: { phase: "before-history" } }),
                );
                await eventually(() => assert.deepEqual(pongs, [{ phase: "before-history" }]));
                initial.resolve();

                await waitRows(page, 23);
                const ids = await rows(page).evaluateAll((items) =>
                    items.map((item) => item.dataset.messageId),
                );
                assert.deepEqual(ids.slice(-4), [messageId(47), "live-a", "live-b", "live-0"]);
                assert.match(
                    await messageRow(page, messageId(47)).innerText(),
                    /Canonical overlap/,
                );
                const updated = messageRow(page, messageId(47));
                assert.match(await updated.innerText(), /7 receptions/);
                addMessage(op, messageId(46), instant(46), { receptionCount: 0 });
                addMessage(op, messageId(47), instant(23), { receptionCount: 8 });
                await updated.getByText("8 receptions", { exact: true }).waitFor();
                assert.equal(await updated.count(), 1);
                assert.ok(
                    await messageRow(page, messageId(46))
                        .getByText("1 reception", { exact: true })
                        .isVisible(),
                );
                assert.deepEqual(
                    await rows(page).evaluateAll((items) =>
                        items.map((item) => item.dataset.messageId),
                    ),
                    ids,
                );
                assert.ok(
                    await timeline(page).evaluate(
                        (node) => node.scrollHeight - node.clientHeight - node.scrollTop < 2,
                    ),
                );

                await timeline(page).focus();
                await timeline(page).evaluate((node) => {
                    node.scrollTop = 80;
                });
                await eventually(() =>
                    assert.ok(calls.some(({ variables }) => variables.after === "history-1")),
                );
                const before = await timelinePosition(page);
                addMessage(op, "live-before-anchor", instant(28));
                await messageRow(page, "live-before-anchor").waitFor({ state: "attached" });
                assert.deepEqual(await timelinePosition(page), before);

                older.resolve();
                await waitRows(page, 44);
                assert.deepEqual(await timelinePosition(page), before);
                assert.ok(await timeline(page).evaluate((node) => node === document.activeElement));
                assert.deepEqual(
                    calls
                        .filter(({ variables }) => variables.after)
                        .map(({ variables }) => variables.after),
                    ["history-1"],
                );

                await page.getByRole("button", { name: "Latest messages", exact: true }).click();
                addMessage(op, "live-newest", instant(49));
                await messageRow(page, "live-newest").waitFor();
                assert.ok(
                    await timeline(page).evaluate(
                        (node) => node.scrollHeight - node.clientHeight - node.scrollTop < 2,
                    ),
                );
            },
            "?channel=public",
            { live: true, beforeHistory: (_, after) => (after ? older.promise : initial.promise) },
        );
    } finally {
        initial.resolve();
        older.resolve();
    }
});

test("scope badges describe the first packet and each exact evidence packet", async () => {
    await withChannels(
        {},
        async (page) => {
            const row = messageRow(page, messageId(47));
            await row.locator('[data-tone="green"]').getByText("#lt", { exact: true }).waitFor();
            await row.getByRole("button").click();
            const inspector = evidence(page);
            await inspector.locator('.group-scope[data-tone="green"]').getByText("#lt").waitFor();
            await inspector.getByRole("button", { name: /Open first reception in KUN/ }).click();
            await inspector
                .locator('[data-overview-reception] .group-scope[data-tone="green"]')
                .getByText("#lt")
                .waitFor();
            await inspector.getByRole("button", { name: "Next", exact: true }).click();
            await inspector.locator('.group-scope[data-tone="amber"]').getByText("A123").waitFor();
            await inspector.getByRole("button", { name: "Next", exact: true }).click();
            await inspector.getByText("No scope", { exact: true }).waitFor();
        },
        "?channel=public",
        {
            historyItems(items) {
                items[0].firstPacket.scopeName = "#lt";
            },
            evidenceItems(items) {
                items[0].packet = { ...packet("packet-a"), scopeName: "#lt" };
                items[1].packet = { ...packet("packet-b"), unresolvedScopeCode: "A123" };
                items[2].packet = packet("packet-c");
            },
        },
    );
});

test("live rows stay usable while initial history loads, fails and retries", async () => {
    const initial = Promise.withResolvers();
    const retry = Promise.withResolvers();
    let initialRequested = false;
    let retrying = false;
    let retryRequests = 0;
    try {
        await withChannels(
            {},
            async (page, calls, operations) => {
                const op = await eventually(() => {
                    assert.ok(initialRequested);
                    const active = channelOperations(operations);
                    assert.equal(active.length, 1);
                    return active[0];
                });
                for (let index = 47; index < 67; index++) {
                    addMessage(op, messageId(index), instant(index), {
                        text: `Live message ${index}`,
                    });
                }
                await messageRow(page, messageId(47))
                    .getByRole("button", { name: /^Inspect message from / })
                    .waitFor({ timeout: 5000 });
                await page.getByText("Loading message history…", { exact: true }).waitFor();
                await waitRows(page, 20);
                const scroller = timeline(page);
                const originalScroller = await scroller.elementHandle();
                const timelineHasFocus = () =>
                    originalScroller.evaluate((node) => node === document.activeElement);
                const atLatest = () =>
                    scroller.evaluate(
                        (node) => node.scrollHeight - node.clientHeight - node.scrollTop < 2,
                    );
                assert.ok(await atLatest());

                await scroller.focus();
                await scroller.evaluate((node) => {
                    node.scrollTop = 160;
                });
                const latest = page.getByRole("button", { name: "Latest messages", exact: true });
                await latest.waitFor();
                const reading = await timelinePosition(page);
                initial.resolve();

                await page
                    .getByRole("alert")
                    .filter({ hasText: "History couldn’t load" })
                    .waitFor();
                assert.equal(
                    await page.getByText("Unavailable channel", { exact: true }).count(),
                    0,
                );
                assert.deepEqual(await timelinePosition(page), reading);
                assert.ok(await timelineHasFocus());

                const row = messageRow(page, reading.id).getByRole("button", {
                    name: /^Inspect message from /,
                });
                await row.press("Enter");
                await evidence(page).waitFor();
                await evidence(page).getByRole("button", { name: "Close group overview" }).click();
                assert.ok(await row.evaluate((node) => node === document.activeElement));

                await latest.click();
                addMessage(op, "live-after-failure", instant(67));
                await messageRow(page, "live-after-failure").waitFor();
                assert.ok(await atLatest());
                await scroller.evaluate((node) => {
                    node.scrollTop = 160;
                });
                await latest.waitFor();

                const retryButton = page.getByRole("button", {
                    name: "Retry history",
                    exact: true,
                });
                await retryButton.evaluate((node) => node.focus({ preventScroll: true }));
                const beforeRetry = await timelinePosition(page);
                retrying = true;
                await page.keyboard.press("Enter");
                await eventually(() => assert.equal(retryRequests, 1));
                await page.getByText("Loading message history…", { exact: true }).waitFor();
                assert.equal(await rows(page).count(), 21);
                assert.deepEqual(await timelinePosition(page), beforeRetry);
                assert.ok(await timelineHasFocus());

                retry.resolve();
                await waitRows(page, 40);
                assert.equal(await messageRow(page, messageId(47)).count(), 1);
                assert.match(await messageRow(page, messageId(47)).innerText(), /Live message 47/);
                assert.deepEqual(await timelinePosition(page), beforeRetry);
                assert.ok(await timelineHasFocus());
                assert.equal(retryRequests, 1);
                assert.ok(!calls.some(({ variables }) => variables.after), "no older page drain");
            },
            "?channel=public",
            {
                live: true,
                beforeHistory: async (_id, after) => {
                    if (after) return;
                    if (retrying) {
                        retryRequests++;
                        await retry.promise;
                    } else {
                        initialRequested = true;
                        await initial.promise;
                        return true;
                    }
                },
            },
        );
    } finally {
        initial.resolve();
        retry.resolve();
    }
});

test("only the current channel operation delivers across switching, pause and termination", async () => {
    await withChannels(
        {},
        async (page, _calls, operations) => {
            const waitForOperation = (count, channelId) =>
                eventually(() => {
                    const channels = channelOperations(operations);
                    assert.equal(channels.length, count);
                    assert.equal(channels.at(-1).payload.variables.channelId, channelId);
                    return channels.at(-1);
                });
            const pause = (paused) =>
                page.evaluate(async (value) => {
                    const { liveActivityStore } = await import("/src/live-activity.ts");
                    liveActivityStore.getState().setActivityPaused(value);
                }, paused);

            const node = await eventually(() => {
                assert.equal(operations.length, 1, "no channel operation without a selection");
                assert.match(operations[0].payload.query, /meshNodeChanged/);
                return operations[0];
            });
            await browseChannel(page, "Public").click();
            const first = await waitForOperation(1, "public");
            await browseChannel(page, "Field test").click();
            const field = await waitForOperation(2, "field-test");
            await browseChannel(page, "Public").click();
            const current = await waitForOperation(3, "public");
            assert.ok(first.cancelled && field.cancelled);
            assert.equal(current.socket, node.socket);
            addMessage(first, "stale-first", instant(48));
            addMessage(field, "stale-field", instant(48));
            addMessage(current, "current-public", instant(49));
            await messageRow(page, "current-public").waitFor();
            assert.equal(await page.locator('[data-message-id^="stale-"]').count(), 0);

            await pause(true);
            await eventually(() => assert.ok(current.cancelled));
            assert.ok(!node.cancelled && !node.closed);
            await messageRow(page, "current-public").waitFor();
            await pause(false);
            const resumed = await waitForOperation(4, "public");
            addMessage(resumed, "resumed-public", instant(50));
            await messageRow(page, "resumed-public").waitFor();
            sendFrame(resumed, "complete");
            addMessage(resumed, "stale-complete", instant(51));
            await settled(page);
            await waitRows(page, 22);
            assert.equal(
                channelOperations(operations).length,
                4,
                "no retry on operation completion",
            );

            await page.evaluate(async () => {
                const { reconnectNodeRegistry } = await import("/src/nodes/node-registry-sync.ts");
                reconnectNodeRegistry();
            });
            const replacement = await waitForOperation(5, "public");
            assert.notEqual(replacement.socket, node.socket);
            await messageRow(page, "resumed-public").waitFor();
            sendFrame(replacement, "error", [{ message: "Operation ended" }]);
            await settled(page);
            await waitRows(page, 22);
            assert.equal(channelOperations(operations).length, 5, "no retry on operation error");

            await browseChannel(page, "Field test").click();
            const leaving = await waitForOperation(6, "field-test");
            await page.getByRole("link", { name: "Nodes", exact: true }).click();
            await eventually(() => assert.ok(leaving.cancelled));
            assert.ok(!leaving.closed, "leaving Channels does not close the registry socket");
        },
        "",
        { live: true },
    );
});

test("production channel directory uses read-only API data, URL selection and reachable paging", async () => {
    await withChannels({}, async (page, calls) => {
        await page
            .getByRole("button", { name: "Browse Public Arrived 10:48 UTC", exact: true })
            .waitFor();
        assert.ok(await page.getByText("Select a channel", { exact: true }).isVisible());
        assert.equal(await page.getByText("Fixture", { exact: true }).count(), 0);
        const more = page.getByRole("button", { name: "More channels", exact: true });
        await more.press("Enter");
        await browseChannel(page, "#off-grid").waitFor();
        const complete = page.getByText("All channels shown.", { exact: true });
        await complete.waitFor();
        assert.equal(await more.count(), 0);
        await browseChannel(page, "#off-grid")
            .and(page.locator(":focus"))
            .waitFor({ timeout: 2000 });
        assert.ok(
            await complete.evaluate((status) => {
                const text = document.createRange();
                text.selectNodeContents(status);
                const label = text.getBoundingClientRect();
                const directory = status.closest("nav").getBoundingClientRect();
                const center = (box) => box.x + box.width / 2;
                return Math.abs(center(label) - center(directory)) < 1;
            }),
            "center the end of the channel directory",
        );
        await browseChannel(page, "Public").click();
        await waitRows(page, 20);
        assert.equal(new URL(page.url()).searchParams.get("channel"), "public");
        assert.equal(
            await rows(page).first().getAttribute("data-message-id"),
            messageId(28),
            "First-arrival pages are reversed to chronological order, not sender time",
        );
        assert.equal(await rows(page).last().getAttribute("data-message-id"), messageId(47));
        const latest = rows(page)
            .last()
            .getByRole("button", {
                name: /^Inspect message from Claimed sender .+ Packet text stays text: <img /,
            });
        await latest.waitFor();
        assert.equal(
            await latest.getAttribute("aria-description"),
            "First arrived 2026-11-20T10:47:00.123Z · 6 receptions",
        );
        assert.equal(
            await page.locator(".channel-message-counts").count(),
            0,
            "No inferred variant or observer totals",
        );
        assert.equal(await page.getByRole("textbox").count(), 0);
        assert.equal(await page.getByRole("button", { name: /^(send|send message)$/i }).count(), 0);
        assert.ok(calls.every((call) => !/\b(mutation|subscription)\b/.test(call.query)));
        assert.ok(
            await timeline(page).evaluate(
                (node) => node.scrollHeight - node.scrollTop - node.clientHeight < 2,
            ),
        );
        await noOverflow(page);
    });
});

test("channel and evidence headings show focus outlines only for keyboard navigation", async () => {
    await withChannels({}, async (page) => {
        const focusState = (locator) =>
            locator.evaluate((node) => ({
                focused: node === document.activeElement,
                focusVisible: node.matches(":focus-visible"),
                outlined:
                    getComputedStyle(node).outlineStyle !== "none" &&
                    parseFloat(getComputedStyle(node).outlineWidth) > 0,
            }));
        const channelHeading = page.getByRole("heading", { name: "Field test", exact: true });
        const evidenceHeading = evidence(page).getByRole("heading", {
            name: "Packet group overview",
            exact: true,
        });

        await browseChannel(page, "Field test").click();
        await waitRows(page, 2);
        assert.deepEqual(
            await focusState(channelHeading),
            { focused: true, focusVisible: false, outlined: false },
            "Pointer channel selection moves focus without a heading outline",
        );
        await rows(page).last().getByRole("button").click();
        await evidenceHeading.and(page.locator(":focus")).waitFor();
        assert.deepEqual(
            await focusState(evidenceHeading),
            { focused: true, focusVisible: false, outlined: false },
            "Pointer message inspection moves focus without a heading outline",
        );
        await page.getByRole("button", { name: "Close group overview", exact: true }).click();

        const publicChannel = browseChannel(page, "Public");
        await publicChannel.focus();
        await page.keyboard.press("Enter");
        await waitRows(page, 20);
        assert.deepEqual(
            await focusState(page.getByRole("heading", { name: "Public", exact: true })),
            { focused: true, focusVisible: true, outlined: true },
            "Keyboard channel selection keeps a visible heading focus indicator",
        );
        await rows(page).last().getByRole("button").press("Enter");
        await evidenceHeading.and(page.locator(":focus")).waitFor();
        assert.deepEqual(
            await focusState(evidenceHeading),
            { focused: true, focusVisible: true, outlined: true },
            "Keyboard message inspection keeps a visible heading focus indicator",
        );
        await page.keyboard.press("Escape");
        await evidence(page).waitFor({ state: "hidden" });
    });
});

for (const viewport of [
    { width: 1440, height: 900 },
    { width: 900, height: 900 },
]) {
    test(`arrow keys browse the active message at ${viewport.width}px`, async () => {
        await withChannels({ viewport }, async (page, calls) => {
            await browseChannel(page, "Public").click();
            await waitRows(page, 20);
            const newest = rows(page).last().getByRole("button");
            const previous = rows(page).nth(18).getByRole("button");
            const panel = evidence(page);
            const expectActive = async (button) => {
                await button.and(page.locator('[aria-expanded="true"]')).waitFor();
                const id = await button.evaluate((node) => node.closest("li").dataset.messageId);
                await eventually(() => {
                    const inspections = calls.filter(({ query }) =>
                        query.includes("query MessageGroup"),
                    );
                    assert.equal(inspections.at(-1)?.variables.id, id);
                });
            };

            await newest.press("ArrowUp");
            assert.equal(await panel.count(), 0, "Arrows do not open evidence by themselves");
            await newest.press("Enter");
            await panel.waitFor();
            await expectActive(newest);
            await page.keyboard.press("ArrowDown");
            await expectActive(newest);
            await page.keyboard.press("ArrowUp");
            await expectActive(previous);
            await page.keyboard.press("ArrowDown");
            await newest.and(page.locator('[aria-expanded="true"]')).waitFor();
            await page.keyboard.press("ArrowUp");
            await previous.and(page.locator('[aria-expanded="true"]')).waitFor();
            await page.keyboard.press("Escape");
            await panel.waitFor({ state: "hidden" });
            await previous.and(page.locator(":focus")).waitFor();
        });
    });

    test(`ArrowUp preloads older messages with evidence open at ${viewport.width}px`, async () => {
        const older = Promise.withResolvers();
        try {
            await withChannels(
                { viewport },
                async (page, calls) => {
                    await waitRows(page, 20);
                    await rows(page).last().getByRole("button").click();
                    const panel = evidence(page);
                    await panel.waitFor();
                    const active = (id) =>
                        messageRow(page, messageId(id)).getByRole("button", { expanded: true });
                    const historyRequests = () =>
                        calls.filter(({ variables }) => variables.after === "history-1").length;
                    assert.equal(historyRequests(), 0, "Opening evidence does not load history");

                    for (let id = 46; id >= 29; id--) {
                        await page.keyboard.press("ArrowUp");
                        await active(id).waitFor({ timeout: 5000 });
                    }
                    await eventually(() => assert.equal(historyRequests(), 1));
                    await page.keyboard.press("ArrowUp");
                    await active(28).waitFor({ timeout: 5000 });
                    const before = await timelinePosition(page);
                    await page.keyboard.press("ArrowUp");
                    assert.equal(await active(28).count(), 1);
                    assert.equal(historyRequests(), 1, "A pending cursor is not requested twice");

                    older.resolve();
                    await waitRows(page, 40);
                    await settled(page);
                    assert.deepEqual(await timelinePosition(page), before);
                    assert.equal(await active(28).count(), 1);
                    assert.ok(!calls.some(({ variables }) => variables.after === "history-2"));
                    await page.keyboard.press("ArrowUp");
                    await active(27).waitFor({ timeout: 5000 });
                    await panel.waitFor();
                },
                "?channel=public",
                { beforeHistory: (_, after) => (after === "history-1" ? older.promise : false) },
            );
        } finally {
            older.resolve();
        }
    });
}

test("Tab follows the focused message while inline evidence is open", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 2);
            const first = messageRow(page, messageId(46)).getByRole("button");
            const second = messageRow(page, messageId(47)).getByRole("button");
            const panel = evidence(page);
            await timeline(page).focus();
            await page.keyboard.press("Tab");
            await first.and(page.locator(":focus")).waitFor();
            assert.equal(await panel.count(), 0, "Tab alone does not open evidence");
            await page.keyboard.press("Enter");
            await panel.waitFor();

            await first.press("Tab");
            await second.and(page.locator(":focus")).waitFor();
            assert.equal(await second.getAttribute("aria-expanded"), "true");
            await eventually(() => {
                const inspections = calls.filter(({ query }) =>
                    query.includes("query MessageGroup"),
                );
                assert.equal(inspections.at(-1)?.variables.id, messageId(47));
            });
            await page.keyboard.press("Shift+Tab");
            await first.and(page.locator(":focus")).waitFor();
            assert.equal(await first.getAttribute("aria-expanded"), "true");
            await page.keyboard.press("Escape");
            await panel.waitFor({ state: "hidden" });
            assert.equal(await first.and(page.locator(":focus")).count(), 1);
        },
        "?channel=field-test",
    );
});

test("asynchronous history preserves anchor and keyboard focus without initial drain", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 20);
            await settled(page);
            assert.equal(
                calls.filter(
                    (call) => call.query.includes("meshChannelById") && call.variables.after,
                ).length,
                0,
            );
            await timeline(page).focus();
            const anchor = await timeline(page).evaluate((node) => {
                node.scrollTop = 80;
                const row = [...node.querySelectorAll("[data-message-id]")].find(
                    (row) => row.getBoundingClientRect().bottom > node.getBoundingClientRect().top,
                );
                const result = {
                    id: row.dataset.messageId,
                    offset: row.getBoundingClientRect().top - node.getBoundingClientRect().top,
                };
                node.dispatchEvent(new Event("scroll"));
                return result;
            });
            await waitRows(page, 40);
            await settled(page);
            const offset = await page
                .locator(`[data-message-id="${anchor.id}"]`)
                .evaluate(
                    (node) =>
                        node.getBoundingClientRect().top -
                        node.closest(".channels-message-scroll").getBoundingClientRect().top,
                );
            assert.ok(Math.abs(offset - anchor.offset) < 1);
            assert.ok(await timeline(page).evaluate((node) => node === document.activeElement));
            await page.getByRole("button", { name: "Latest messages", exact: true }).click();
            assert.ok(
                await timeline(page).evaluate(
                    (node) =>
                        node.scrollHeight - node.scrollTop - node.clientHeight < 2 &&
                        node === document.activeElement,
                ),
            );
            await page.keyboard.press("Home");
            await waitRows(page, 48);
            await page.getByText("Beginning of history", { exact: true }).waitFor();
            assert.equal(await page.getByRole("button", { name: /load older/i }).count(), 0);
            await noOverflow(page);
        },
        "?channel=public",
        { delay: 100, duplicates: true },
    );
});

test("wheel, native scrolling, resize and evidence do not drain history", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            await page.setViewportSize({ width: 1400, height: 920 });
            await rows(page).last().getByRole("button").click();
            await evidence(page).waitFor();
            await page.getByRole("button", { name: "Close group overview", exact: true }).click();
            assert.equal(await rows(page).count(), 20);
            await timeline(page).evaluate((node) => {
                node.scrollTop = 130;
            });
            await timeline(page).hover();
            await page.mouse.wheel(0, -40);
            await waitRows(page, 40);
            await settled(page);
            assert.equal(await rows(page).count(), 40);
            await page.setViewportSize({ width: 1440, height: 900 });
            await settled(page);
            assert.equal(await rows(page).count(), 40);
        },
        "?channel=public",
        { delay: 60 },
    );
});

test("a message reveals Show packet beneath its timestamp on hover and keyboard focus", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            await settled(page);
            const row = rows(page).last().getByRole("button");
            const action = row.getByText("Show packet →", { exact: true });
            const isRevealed = () =>
                action.evaluate((node) =>
                    node.checkVisibility({ opacityProperty: true, visibilityProperty: true }),
                );
            const original = await row.boundingBox();
            assert.equal(await isRevealed(), false);
            await row.hover();
            assert.equal(await isRevealed(), true);
            const [time, cue] = await Promise.all([
                row.locator("time").boundingBox(),
                action.boundingBox(),
            ]);
            assert.ok(cue.y >= time.y + time.height - 1, "The action is below relative time");
            assert.ok(
                Math.abs(cue.x + cue.width - time.x - time.width) <= 1,
                "The action and time share a right edge",
            );
            assert.deepEqual(
                await row.boundingBox(),
                original,
                "Revealing the action does not shift the row",
            );
            await page.mouse.move(0, 0);
            await page.keyboard.press("Tab");
            await row.focus();
            assert.equal(await isRevealed(), true);
            await row.press("Enter");
            await evidence(page).waitFor();
        },
        "?channel=public",
    );
});

test("sender metadata uses the total reception count before loading any evidence", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 20);
            for (const [id, label] of [
                [47, "6 receptions"],
                [46, "1 reception"],
                [45, "0 receptions"],
            ]) {
                const row = messageRow(page, messageId(id)).getByRole("button");
                assert.ok(await row.getByText(label, { exact: true }).isVisible());
            }
            const history = calls.filter((call) => call.query.startsWith("query ChannelMessages"));
            assert.ok(history.length > 0);
            assert.ok(history.every((call) => /\breceptionCount\b/.test(call.query)));
            assert.ok(calls.every((call) => !call.query.startsWith("query MessageGroup")));
            await rows(page).last().getByRole("button").press("Enter");
            await evidence(page)
                .getByRole("button", { name: /Open first reception in KUN, 6 receptions/ })
                .waitFor();
            assert.ok(
                await rows(page).last().getByText("6 receptions", { exact: true }).isVisible(),
            );
        },
        "?channel=public",
    );
});

test("message line breaks and blank lines render in the timeline and packet evidence", async () => {
    const lines = ["First line", "Second line", "After a blank line"];
    const messageText = `${lines[0]}\r\n${lines[1]}\n\n${lines[2]}`;
    const assertLines = async (text) => {
        const { content, lineHeight, tops } = await text.evaluate((element, lines) => {
            const content = element.textContent;
            const range = document.createRange();
            const tops = lines.map((line) => {
                const start = content.indexOf(line);
                range.setStart(element.firstChild, start);
                range.setEnd(element.firstChild, start + 1);
                return range.getBoundingClientRect().top;
            });
            return { content, lineHeight: parseFloat(getComputedStyle(element).lineHeight), tops };
        }, lines);
        assert.equal(content, messageText);
        assert.ok(Math.abs(tops[1] - tops[0] - lineHeight) <= 1, "CRLF starts a new line");
        assert.ok(
            Math.abs(tops[2] - tops[1] - 2 * lineHeight) <= 1,
            "A blank line keeps its vertical space",
        );
    };
    for (const width of [1440, 390]) {
        await withChannels(
            { viewport: { width, height: 900 }, hasTouch: width === 390 },
            async (page) => {
                await waitRows(page, 20);
                const row = rows(page).last().getByRole("button");
                await assertLines(row.locator(".channel-message-text"));
                if (width === 390) await row.tap();
                else await row.press("Enter");
                const text = evidence(page).locator(".group-message-text");
                await text.waitFor();
                await assertLines(text);
                await noOverflow(page);
            },
            "?channel=public",
            { messageText },
        );
    }
});

test("desktop message evidence is an in-flow inspector with a keyboard and pointer resize grip", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            const opener = rows(page).last().getByRole("button");
            await opener.press("Enter");
            const panel = evidence(page);
            await panel.waitFor();
            const grip = page.getByRole("separator", {
                name: /resize.*(evidence|overview|details|inspector)/i,
            });
            await grip.waitFor();
            const [initial, thread, handle] = await Promise.all([
                panel.boundingBox(),
                timeline(page).boundingBox(),
                grip.boundingBox(),
            ]);
            assert.ok(
                handle.width > 0 &&
                    thread.x + thread.width <= handle.x + 1 &&
                    handle.x + handle.width <= initial.x + 1,
            );
            await grip.press("ArrowLeft");
            assert.ok(
                (await panel.boundingBox()).width > initial.width,
                "Keyboard can widen evidence",
            );
            const resized = await panel.boundingBox();
            const target = await grip.boundingBox();
            await page.mouse.move(target.x + target.width / 2, target.y + target.height / 2);
            await page.mouse.down();
            await page.mouse.move(target.x + target.width / 2 + 20, target.y + target.height / 2, {
                steps: 4,
            });
            await page.mouse.up();
            const finalWidth = (await panel.boundingBox()).width;
            assert.ok(finalWidth < resized.width, "Dragging can narrow evidence");
            assert.equal(
                (await grip.boundingBox()).width,
                handle.width,
                "The grip reserves the same space throughout resize",
            );
            await panel.getByRole("button", { name: "Close group overview", exact: true }).click();
            await panel.waitFor({ state: "hidden" });
            assert.ok(await opener.evaluate((node) => node === document.activeElement));
            assert.equal(await grip.count(), 0);
            await opener.press("Enter");
            await panel.waitFor();
            assert.ok(
                Math.abs((await panel.boundingBox()).width - finalWidth) < 1,
                "Evidence keeps its preferred width when reopened",
            );
            await noOverflow(page);
        },
        "?channel=public",
    );
});

test("an open message keeps its evidence and conversation when crossing the packet breakpoint", async () => {
    await withChannels(
        { viewport: { width: 1024, height: 844 } },
        async (page, calls) => {
            await waitRows(page, 20);
            const scroller = page.locator(".channels-message-scroll");
            const original = await scroller.elementHandle();
            const opener = rows(page).last().getByRole("button");
            const inspector = evidence(page).and(page.getByRole("region"));
            const drawer = page.getByRole("dialog", { name: "Packet group overview", exact: true });
            await opener.press("Enter");
            await inspector.getByText(diagnosticMessage, { exact: true }).waitFor();
            await inspector.getByRole("table", { name: "First receptions by region" }).waitFor();
            await page.setViewportSize({ width: 1023, height: 844 });
            await drawer.getByText(diagnosticMessage, { exact: true }).waitFor();
            assert.ok(await original.evaluate((node) => node.isConnected && node.clientHeight > 0));
            await page.setViewportSize({ width: 1024, height: 844 });
            await inspector.getByRole("table", { name: "First receptions by region" }).waitFor();
            assert.ok(await original.evaluate((node) => node.isConnected && node.clientHeight > 0));
            assert.equal(
                calls.filter((call) => call.query.includes("meshChannelMessageById")).length,
                1,
            );
            await inspector
                .getByRole("button", { name: "Close group overview", exact: true })
                .click();
            await inspector.waitFor({ state: "hidden" });
            assert.ok(await opener.evaluate((node) => node === document.activeElement));
            await noOverflow(page);
        },
        "?channel=public",
    );
});

test("direct receptions retain exact packet identity, observer clocks and honest partial totals", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            const trigger = rows(page).last().getByRole("button");
            await trigger.press("Enter");
            const panel = evidence(page);
            const path = panel.getByRole("button", { name: /^2H 4A B7/i });
            await path.click();
            assert.equal(await panel.locator(".group-path-dot").count(), 0);
            const hearings = panel.locator(".group-reception");
            await hearings.nth(2).waitFor();
            assert.equal(await hearings.count(), 3);
            await hearings.first().getByText("Observer 1", { exact: true }).waitFor();
            assert.match(await hearings.first().locator(".ks-role-badge").innerText(), /Unknown/);
            assert.ok(
                await evidence(page)
                    .getByText("Claimed sender · not a verified node identity", { exact: true })
                    .isVisible(),
            );
            for (const label of ["Sent", "First heard", "Last heard"])
                assert.ok(await evidence(page).getByText(label, { exact: true }).isVisible());
            for (const [label, arrival] of [
                ["First heard", instant(0)],
                ["Last heard", instant(5)],
            ]) {
                const time = panel.locator(`dt:text-is("${label}") + dd time`);
                assert.equal(await time.getAttribute("datetime"), arrival);
                assert.doesNotMatch(await time.innerText(), /Unknown/);
            }
            await panel.getByRole("button", { name: /Load more receptions/ }).press("Enter");
            await hearings.nth(5).waitFor();
            assert.equal(await hearings.count(), 6);
            await hearings.first().click();
            await panel.getByText("A47048", { exact: true }).waitFor();
            await panel.getByText("Heard by observer", { exact: true }).waitFor();
            await panel.getByText("-83 dBm", { exact: true }).waitFor();
            await panel
                .locator(`a[href="/nodes/${messageId(999)}"]`)
                .getByText("Observer 1")
                .waitFor();
            await panel.getByRole("button", { name: "Back to group overview" }).click();
            await hearings.nth(2).click();
            await panel.getByText("A47049", { exact: true }).waitFor();
            await panel.getByRole("button", { name: "Back to group overview" }).click();
            await hearings.nth(5).click();
            await panel.getByText("Packet decoding failed", { exact: true }).waitFor();
            await panel.getByRole("button", { name: "Back to group overview" }).click();
            await page.keyboard.press("Escape");
            await evidence(page).waitFor({ state: "hidden" });
            assert.ok(await trigger.evaluate((node) => node === document.activeElement));
            assert.equal(await page.locator(".channels-workspace img").count(), 0);
            await noOverflow(page);
        },
        "?channel=public",
        { duplicates: true },
    );
});

test("failed history keeps loaded messages and retries only on explicit action", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 20);
            await timeline(page).focus();
            await page.keyboard.press("Home");
            await page.getByRole("button", { name: "Retry history", exact: true }).waitFor();
            assert.equal(await rows(page).count(), 20);
            const failedCount = calls.length;
            await page.keyboard.press("Home");
            await page.setViewportSize({ width: 1400, height: 900 });
            await settled(page);
            assert.equal(calls.length, failedCount);
            await page.getByRole("button", { name: "Retry history", exact: true }).click();
            await waitRows(page, 40);
        },
        "?channel=public",
        { failOnce: "messages-true" },
    );
});

test("directory, message and evidence failures have bounded recovery", async () => {
    for (const kind of ["directory", "messages", "receptions"]) {
        const scenario = { fail: `${kind}-false` };
        await withChannels(
            {},
            async (page) => {
                if (kind === "receptions") {
                    await waitRows(page, 20);
                    await rows(page).last().getByRole("button").click();
                }
                const label =
                    kind === "directory"
                        ? "Retry channels"
                        : kind === "messages"
                          ? "Retry messages"
                          : "Retry packet group";
                await page.getByRole("button", { name: label, exact: true }).waitFor();
                scenario.fail = null;
                await page.getByRole("button", { name: label, exact: true }).press("Enter");
                if (kind === "directory") await browseChannel(page, "Public").waitFor();
                else if (kind === "messages") await waitRows(page, 20);
                else
                    await evidence(page)
                        .getByRole("table", { name: "First receptions by region" })
                        .waitFor();
                await noOverflow(page);
            },
            kind === "directory" ? "" : "?channel=public",
            scenario,
        );
    }
});

test("a complete channel directory has no disabled paging button", async () => {
    await withChannels(
        {
            viewport: { width: 390, height: 844 },
            colorScheme: "dark",
            isMobile: true,
            hasTouch: true,
        },
        async (page) => {
            await browseChannel(page, "#test").waitFor();
            await page.getByText("All channels shown.", { exact: true }).waitFor();
            assert.equal(await page.getByRole("button", { name: "More channels" }).count(), 0);
        },
        "",
        { completeDirectory: [channel("test", "#test")] },
    );
});

test("empty channels, empty evidence and missing URL channel remain distinct", async () => {
    await withChannels(
        {},
        async (page) => {
            await page.getByText("Channel unavailable", { exact: true }).waitFor();
            await page.getByRole("button", { name: "Back to channels", exact: true }).click();
            await page
                .getByRole("button", { name: "More channels", exact: true })
                .click({ position: { x: 4, y: 12 } });
            await browseChannel(page, "#off-grid").click();
            await page.getByText("No messages in this channel", { exact: true }).waitFor();
            await browseChannel(page, "Field test").click();
            await waitRows(page, 2);
            await rows(page).last().getByRole("button").click();
            await page.getByText("No packet group is available for this message.").waitFor();
        },
        "?channel=missing",
        { emptyEvidence: true },
    );
    await withChannels(
        {},
        async (page) => {
            await page.getByText("No public channels available", { exact: true }).waitFor();
            assert.equal(await page.getByText("All channels shown.").count(), 0);
        },
        "",
        { completeDirectory: [] },
    );
});

test("mobile evidence opens as a drawer over an unchanged conversation", async () => {
    for (const width of [320, 390])
        for (const hasTouch of [false, true]) {
            await withChannels({ viewport: { width, height: 844 }, hasTouch }, async (page) => {
                const directory = page.getByRole("region", { name: "Channels", exact: true });
                const thread = page.getByRole("region", { name: "Public", exact: true });
                const channel = browseChannel(page, "Public");
                const activate = (control) => (hasTouch ? control.tap() : control.press("Enter"));
                await channel.waitFor();
                const bounds = await directory.boundingBox();
                const checkPane = async (pane) => {
                    await pane.waitFor();
                    assert.deepEqual(await pane.boundingBox(), bounds);
                    assert.equal((await pane.locator("header").boundingBox()).height, 56);
                };
                await checkPane(directory);
                await activate(channel);
                await checkPane(thread);
                const back = thread.getByRole("button", { name: "Back to channels", exact: true });
                const backBox = await back.boundingBox();
                assert.equal(backBox.width, 44);
                assert.equal(backBox.height, backBox.width);
                const opener = rows(page).last().getByRole("button");
                const messageTimeline = page.locator(".channels-message-scroll");
                const originalTimeline = await messageTimeline.elementHandle();
                const previousScroll = await messageTimeline.evaluate((node) => node.scrollTop);
                await activate(opener);
                const drawer = page.getByRole("dialog", {
                    name: "Packet group overview",
                    exact: true,
                });
                await drawer.waitFor();
                await drawer.evaluate((node) =>
                    Promise.allSettled(node.getAnimations().map((animation) => animation.finished)),
                );
                assert.equal(await drawer.getAttribute("data-side"), "right");
                assert.equal(await drawer.getAttribute("aria-modal"), "true");
                const drawerBox = await drawer.boundingBox();
                assert.ok(Math.abs(drawerBox.x) <= 1 && Math.abs(drawerBox.y) <= 1);
                assert.ok(
                    Math.abs(drawerBox.width - width) <= 1 && Math.abs(drawerBox.height - 844) <= 1,
                );
                assert.ok(
                    await originalTimeline.evaluate(
                        (node) => node.isConnected && node.clientHeight > 0,
                    ),
                );
                const close = drawer.getByRole("button", {
                    name: "Close group overview",
                    exact: true,
                });
                const closeBox = await close.boundingBox();
                assert.ok(closeBox.height >= 44 && closeBox.width >= 44);
                await close.focus();
                await page.keyboard.press("Shift+Tab");
                assert.ok(
                    await drawer.evaluate((node) => node.contains(document.activeElement)),
                    "Keyboard focus stays in the modal",
                );
                if (hasTouch) await close.tap();
                else {
                    const copyHint = page.getByRole("tooltip", { name: "Copy link" });
                    await copyHint.waitFor();
                    await page.keyboard.press("Escape");
                    await copyHint.waitFor({ state: "hidden" });
                    assert.ok(await drawer.isVisible());
                    await page.keyboard.press("Escape");
                }
                await drawer.waitFor({ state: "hidden" });
                await opener.and(page.locator(":focus")).waitFor();
                assert.equal(
                    await messageTimeline.evaluate((node) => node.scrollTop),
                    previousScroll,
                );
                assert.notEqual(await opener.getAttribute("aria-expanded"), "true");
                assert.equal(
                    await page
                        .getByRole("button", { name: /show (details|packet evidence)/i })
                        .count(),
                    0,
                );
                await checkPane(thread);
                await activate(back);
                await checkPane(directory);
                assert.ok(await channel.evaluate((node) => node === document.activeElement));
                await noOverflow(page);
            });
        }
});

test("mobile drill-down, focus recovery, enlarged text and both themes", async () => {
    for (const width of [320, 390, 900, 1440]) {
        for (const colorScheme of ["light", "dark"]) {
            await withChannels(
                {
                    viewport: { width, height: 900 },
                    colorScheme,
                    isMobile: width < 1024,
                    hasTouch: width < 1024,
                },
                async (page) => {
                    await page.evaluate(() => {
                        document.documentElement.style.fontSize = "20px";
                    });
                    const directory = page.getByRole("region", { name: "Channels", exact: true });
                    assert.equal(
                        await directory
                            .locator("header")
                            .getByText("Public", { exact: true })
                            .count(),
                        0,
                    );
                    const more = directory.getByRole("button", {
                        name: "More channels",
                        exact: true,
                    });
                    await more.waitFor();
                    const [navBox, moreBox] = await Promise.all([
                        directory.getByRole("navigation").boundingBox(),
                        more.boundingBox(),
                    ]);
                    const leftInset = moreBox.x - navBox.x;
                    const rightInset = navBox.x + navBox.width - moreBox.x - moreBox.width;
                    assert.ok(
                        Math.abs(leftInset) <= 1 && Math.abs(rightInset) <= 1,
                        "Paging spans the full directory row",
                    );
                    assert.equal(
                        await more.evaluate((button) => getComputedStyle(button).borderWidth),
                        "0px",
                    );
                    assert.ok(
                        moreBox.height >= 44 && moreBox.height < 55,
                        "Paging is more compact but remains touch-friendly with enlarged text",
                    );
                    await browseChannel(page, "Public").click();
                    await waitRows(page, 20);
                    const trigger = rows(page).last().getByRole("button");
                    await trigger.click();
                    await evidence(page).waitFor();
                    assert.equal(
                        await page
                            .getByRole("dialog", { name: "Packet group overview", exact: true })
                            .isVisible(),
                        width < 1024,
                    );
                    assert.ok(
                        await page.locator(".channels-message-scroll").isVisible(),
                        "The conversation stays in layout behind evidence",
                    );
                    await noOverflow(page);
                    await page
                        .getByRole("button", { name: "Close group overview", exact: true })
                        .click();
                    await evidence(page).waitFor({ state: "hidden" });
                    assert.ok(await trigger.evaluate((node) => node === document.activeElement));
                    if (width < 768) {
                        const back = page.getByRole("button", {
                            name: "Back to channels",
                            exact: true,
                        });
                        assert.equal((await back.innerText()).trim(), "←");
                        await back.press("Enter");
                        assert.equal(new URL(page.url()).searchParams.has("channel"), false);
                        assert.ok(
                            await browseChannel(page, "Public").evaluate(
                                (node) => node === document.activeElement,
                            ),
                        );
                        assert.ok(
                            await page
                                .getByRole("navigation", { name: "Channel directory" })
                                .isVisible(),
                        );
                    }
                    await noOverflow(page);
                },
            );
        }
    }
});

test("SDK agent discovers and operates real channel browser controls", async () => {
    await withChannels(
        {},
        async (page) => {
            await browseChannel(page, "Public").waitFor();
            const snapshot = await page.evaluate(async () =>
                (await import("/tests/app-agent.mjs")).agent.snapshot(),
            );
            const controls = snapshot.filter(
                (entry) => !entry.offPage && entry.component !== "more",
            );
            console.log(
                JSON.stringify(
                    controls.map(({ component, label, actions }) => ({
                        component,
                        label,
                        actions,
                    })),
                ),
            );
            assert.ok(
                controls.every((entry) => entry.label),
                JSON.stringify(controls.filter((entry) => !entry.label)),
            );
            assert.ok(
                controls.some((entry) => entry.label === "Browse Public Arrived 10:48 UTC"),
                "The Public channel must be discoverable",
            );
            assert.ok(
                controls.some((entry) => entry.label === "More channels"),
                "Directory paging must be discoverable",
            );
            const act = (steps) =>
                page.evaluate(
                    async (steps) => (await import("/tests/app-agent.mjs")).agent.act({ steps }),
                    steps,
                );
            assert.equal((await act([{ ref: "Browse Public", action: "press" }])).ok, true);
            await waitRows(page, 20);
            const messages = await page.evaluate(async () =>
                (await import("/tests/app-agent.mjs")).agent.snapshot(),
            );
            const matched = messages.filter(
                (entry) =>
                    !entry.offPage &&
                    entry.label?.startsWith("Inspect message from Claimed sender ") &&
                    entry.label.endsWith(diagnosticMessage),
            );
            assert.equal(
                matched.length,
                1,
                "The diagnostic message must have one discoverable control",
            );
            assert.equal((await act([{ ref: matched[0].ref, action: "press" }])).ok, true);
            await evidence(page).getByText(diagnosticMessage, { exact: true }).waitFor();
            assert.equal(
                await page
                    .locator(`[data-message-id="${messageId(47)}"]`)
                    .getByRole("button")
                    .getAttribute("aria-expanded"),
                "true",
            );
            await evidence(page)
                .getByRole("button", { name: /Open first reception in KUN/ })
                .waitFor();
            assert.equal(
                (await act([{ ref: "Open first reception in KUN", action: "press" }])).ok,
                true,
            );
            await evidence(page).getByText("Heard by observer").waitFor();
            assert.equal(
                (await act([{ ref: "Close reception details", action: "press" }])).ok,
                true,
            );
            await evidence(page).waitFor({ state: "hidden" });
            assert.equal((await act([{ ref: "More channels", action: "press" }])).ok, true);
            await browseChannel(page, "#off-grid").waitFor();
            assert.equal((await act([{ ref: "Browse #off-grid", action: "press" }])).ok, true);
            await page.getByText("No messages in this channel", { exact: true }).waitFor();
        },
        "",
        { agent: true },
    );

    await withChannels(
        { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            await waitRows(page, 20);
            const opened = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const row = agent
                    .snapshot()
                    .find(
                        (entry) =>
                            !entry.offPage && entry.label?.includes("Packet text stays text:"),
                    );
                return row && agent.act({ steps: [{ ref: row.ref, action: "press" }] });
            });
            assert.ok(opened?.ok, opened?.error?.message);
            const drawer = page.getByRole("dialog", { name: "Packet group overview", exact: true });
            await drawer.waitFor();
            const closed = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const drawer = agent
                    .snapshot()
                    .find(
                        (entry) =>
                            !entry.offPage &&
                            entry.component === "drawer" &&
                            entry.label === "Packet group overview",
                    );
                return (
                    drawer &&
                    agent.act({
                        steps: [
                            { ref: drawer.ref, action: "press", args: ["Close group overview"] },
                        ],
                    })
                );
            });
            assert.ok(
                closed?.ok,
                closed?.error?.message ?? "Packet evidence drawer must be discoverable",
            );
            await drawer.waitFor({ state: "hidden" });
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                if (
                    !agent
                        .snapshot()
                        .some((entry) => !entry.offPage && entry.label === "Back to channels")
                ) {
                    throw new Error("The icon-only back button must be discoverable");
                }
                return agent.act({ steps: [{ ref: "Back to channels", action: "press" }] });
            });
            assert.equal(result.ok, true, result.error?.message);
            await browseChannel(page, "Public").waitFor();
        },
        "?channel=public",
        { agent: true },
    );
});

test("native touch scrolling loads one older page without moving focus", async () => {
    await withChannels(
        { viewport: { width: 390, height: 900 }, isMobile: true, hasTouch: true },
        async (page) => {
            await waitRows(page, 20);
            await timeline(page).evaluate((node) => {
                node.scrollTop = 160;
            });
            await page.waitForFunction(
                () => document.querySelector(".channels-message-scroll").scrollTop === 160,
            );
            const focused = await page.evaluate(() => document.activeElement?.id);
            const session = await page.context().newCDPSession(page);
            await session.send("Input.dispatchTouchEvent", {
                type: "touchStart",
                touchPoints: [{ x: 190, y: 230 }],
            });
            for (const y of [250, 275, 300, 330, 370, 410])
                await session.send("Input.dispatchTouchEvent", {
                    type: "touchMove",
                    touchPoints: [{ x: 190, y }],
                });
            await session.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
            await waitRows(page, 40);
            assert.equal(await page.evaluate(() => document.activeElement?.id), focused);
            await settled(page);
            assert.equal(await rows(page).count(), 40);
            await session.detach();
            await noOverflow(page);
        },
        "?channel=public",
        { delay: 80 },
    );
});

test("partial directory and reception errors preserve loaded evidence and retry explicitly", async () => {
    for (const kind of ["directory", "receptions"]) {
        const scenario = { fail: `${kind}-true` };
        await withChannels(
            {},
            async (page, calls) => {
                if (kind === "receptions") {
                    await waitRows(page, 20);
                    await rows(page).last().getByRole("button").click();
                    await evidence(page)
                        .getByRole("button", { name: /^2H 4A B7/i })
                        .click();
                }
                await page
                    .getByRole("button", {
                        name: kind === "directory" ? "More channels" : /Load more receptions/,
                        exact: true,
                    })
                    .click();
                const retry = page.getByRole("button", {
                    name: kind === "directory" ? "Retry channels" : "Retry loading receptions",
                    exact: true,
                });
                await retry.waitFor();
                if (kind === "directory")
                    assert.ok(await browseChannel(page, "Public").isVisible());
                else assert.equal(await page.locator(".group-reception").count(), 3);
                const failedCount = calls.length;
                await page.setViewportSize({ width: 1400, height: 920 });
                await settled(page);
                assert.equal(calls.length, failedCount);
                scenario.fail = null;
                await retry.press("Enter");
                if (kind === "directory") await browseChannel(page, "#off-grid").waitFor();
                else
                    await page.waitForFunction(
                        () => document.querySelectorAll(".group-reception").length === 6,
                    );
                await noOverflow(page);
            },
            kind === "directory" ? "" : "?channel=public",
            scenario,
        );
    }
});

test("unknown channel kind stays distinct and final responsive evidence captures", async () => {
    await mkdir(new URL("../../../.tmp/channels-ui/", import.meta.url), { recursive: true });
    for (const [width, colorScheme] of [
        [1440, "light"],
        [390, "dark"],
    ]) {
        await withChannels(
            {
                viewport: { width, height: 900 },
                colorScheme,
                isMobile: width < 768,
                hasTouch: width < 768,
            },
            async (page) => {
                const fieldTest = browseChannel(page, "Field test");
                await fieldTest.waitFor();
                assert.equal(
                    await fieldTest.locator('[data-glyph="circle-question-mark"]').count(),
                    1,
                );
                await browseChannel(page, "Public").click();
                await waitRows(page, 20);
                await rows(page).last().getByRole("button").click();
                const panel = evidence(page);
                await panel.getByRole("table", { name: "First receptions by region" }).waitFor();
                if (width < 1024) {
                    await page.waitForFunction(() => {
                        const drawer = document.getElementById("channel-message-evidence");
                        if (!drawer || drawer.hasAttribute("data-starting-style")) return false;
                        for (let element = drawer; element; element = element.parentElement) {
                            if (Number(getComputedStyle(element).opacity) < 1) return false;
                        }
                        return Math.abs(drawer.getBoundingClientRect().x) <= 1;
                    });
                    assert.ok(
                        await panel.evaluate((drawer) => {
                            const pixel = document.createElement("canvas").getContext("2d");
                            pixel.fillStyle = "transparent";
                            pixel.fillStyle = getComputedStyle(drawer).backgroundColor;
                            pixel.fillRect(0, 0, 1, 1);
                            return (
                                pixel.getImageData(0, 0, 1, 1).data[3] === 255 &&
                                drawer.contains(document.elementFromPoint(20, 20))
                            );
                        }),
                        "The open drawer is opaque and sits above the application header",
                    );
                }
                await noOverflow(page);
                if (width === 1440) {
                    assert.ok(
                        await page.getByRole("region", { name: "Public", exact: true }).isVisible(),
                    );
                    assert.ok(await panel.and(page.getByRole("region")).isVisible());
                }
                await page.screenshot({
                    path: new URL(
                        `../../../.tmp/channels-ui/${width}-${colorScheme}.png`,
                        import.meta.url,
                    ).pathname,
                });
            },
        );
    }
});
