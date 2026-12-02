import assert from "node:assert/strict";
import { test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { chromium } from "playwright";
import { createServer } from "vite";

const gateway = "http://127.0.0.1:5100";
async function assertEventually(check) {
    const deadline = Date.now() + 5000;
    for (;;) {
        try {
            await check();
            return;
        } catch (error) {
            if (Date.now() >= deadline) throw error;
            await delay(20);
        }
    }
}
const pageInfo = (endCursor = null) => ({ hasNextPage: endCursor !== null, endCursor });
const connection = (nodes, cursor) => ({
    edges: nodes.map((node) => ({ node })),
    pageInfo: pageInfo(cursor),
});
const testIds = new Map();
const uuid = (label) => {
    if (!testIds.has(label))
        testIds.set(label, `fea00000-0000-4000-8000-${String(testIds.size + 1).padStart(12, "0")}`);
    return testIds.get(label);
};
const reception = (id, type = 4, arrivedAt = "2026-11-20T14:00:00Z") => ({
    id: uuid(id),
    arrivedAt,
    observer: { id: uuid("observer"), name: "Kaunas observer", publicKey: "ca00" },
    region: { code: "KUN" },
    packet: {
        __typename: "MeshPacket",
        id: "exact-packet",
        shortHash: "WirePacketCode",
        routeType: "FLOOD",
        payload:
            type === 4
                ? {
                      __typename: "AdvertPayload",
                      type,
                      name: "Hilltop",
                      role: "REPEATER",
                      signatureStatus: "VERIFIED",
                  }
                : { __typename: "AckPayload", type, checksumHex: "01234567" },
    },
});

test(
    "the packet route pages history and controls its operation on the shared socket",
    { timeout: 60_000 },
    async (t) => {
        const savedGateway = process.env.PULSAS_GATEWAY_URL;
        process.env.PULSAS_GATEWAY_URL = gateway;
        t.after(() => {
            if (savedGateway === undefined) delete process.env.PULSAS_GATEWAY_URL;
            else process.env.PULSAS_GATEWAY_URL = savedGateway;
        });
        const vite = await createServer({
            cacheDir: "../../.tmp/vite-packet-data-test",
            server: { port: 0, hmr: false, watch: null },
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
        page.setDefaultTimeout(5000);
        const requests = [];
        const operations = [];
        const errors = [];
        const pending = reception("pending-history-type", 3);
        pending.packet.payload = null;
        let catalogScenario = "failed";
        let releaseCatalog, releaseOverview;
        const catalogHold = new Promise((resolve) => {
            releaseCatalog = resolve;
        });
        const overviewHold = new Promise((resolve) => {
            releaseOverview = resolve;
        });
        let releasePartialOverview, releaseFullOverview;
        const partialOverviewHold = new Promise((resolve) => {
            releasePartialOverview = resolve;
        });
        const fullOverviewHold = new Promise((resolve) => {
            releaseFullOverview = resolve;
        });
        let releaseOlder;
        const olderHold = new Promise((resolve) => {
            releaseOlder = resolve;
        });
        let releaseRelated;
        const relatedHold = new Promise((resolve) => {
            releaseRelated = resolve;
        });
        page.on("pageerror", (error) => errors.push(error.message));
        const initial = Array.from({ length: 32 }, (_, index) => reception(`history-${index}`));
        const older = Array.from({ length: 32 }, (_, index) => reception(`older-${index}`));
        const registryNode = {
            id: "candidate",
            name: "Known repeater",
            publicKey: "abcd",
            role: "REPEATER",
            sourceType: "ObservedAdvert",
            location: null,
        };
        await page.route("**/*", async (route) => {
            const url = new URL(route.request().url());
            if (url.origin !== origin) return route.abort();
            if (url.pathname !== "/graphql") return route.continue();
            const { operationName, variables, query } = route.request().postDataJSON();
            requests.push({ operationName, variables, query });
            let data;
            switch (operationName) {
                case "NodeRegistry":
                    data = { meshNodes: connection([registryNode]) };
                    break;
                case "PacketFilterOptions":
                    if (catalogScenario === "failed") {
                        await catalogHold;
                        return route.fulfill({ json: { errors: [{ message: "Catalog failed" }] } });
                    }
                    if (catalogScenario === "empty")
                        return route.fulfill({
                            json: { data: { observers: connection([]), regions: connection([]) } },
                        });
                    data = {
                        ...(variables.readObservers && {
                            observers: variables.observersAfter
                                ? connection([
                                      {
                                          id: uuid("other"),
                                          name: "Other observer",
                                          publicKey: "ab00",
                                      },
                                  ])
                                : connection([initial[0].observer], "observer-next"),
                        }),
                        ...(variables.readRegions && { regions: connection([initial[0].region]) }),
                    };
                    break;
                case "PacketHistory": {
                    const { filter, after } = variables;
                    if (after === "duplicates-next") await olderHold;
                    const nodes = filter.arrivedFrom
                        ? [reception("bounded-history")]
                        : filter.packetTypes?.length
                          ? [pending]
                          : after === "duplicates-next"
                            ? older
                            : initial;
                    data = {
                        meshPacketReceptions: connection(
                            nodes,
                            nodes === initial ? (after ? "duplicates-next" : "history-next") : null,
                        ),
                    };
                    break;
                }
                case "PacketReceptionOverview": {
                    const id = [...testIds].find(([, wireId]) => wireId === variables.id)?.[0];
                    assert.ok(id, "Expected a known reception UUID");
                    if (id === "history-10") {
                        await overviewHold;
                        return route.fulfill({
                            json: { errors: [{ message: "Overview unavailable" }] },
                        });
                    }
                    if (id === "history-11") await partialOverviewHold;
                    if (id === "history-12") await fullOverviewHold;
                    data = {
                        meshPacketReceptionById: {
                            ...reception(id),
                            __typename: "MeshPacketReception",
                            broker: { name: "broker" },
                            heardAt: null,
                            rssi: -91,
                            snr: 2,
                            packet: {
                                ...reception(id).packet,
                                pathPrefixWidth: "ONE_BYTE",
                                pathHops: [{ prefix: "ab" }],
                                id: id === "other-hearing" ? "different-packet" : "exact-packet",
                            },
                            pathAssessment: ["other-hearing", "history-11"].includes(id)
                                ? null
                                : {
                                      assessedAt: "2026-11-20T14:00:00Z",
                                      pathKind: "FLOOD_HISTORY",
                                      status: "RESOLVED",
                                      hops: [
                                          {
                                              position: 0,
                                              width: 1,
                                              prefix: "ab",
                                              outcome: "RESOLVED",
                                          },
                                      ],
                                  },
                        },
                    };
                    if (id === "history-11")
                        return route.fulfill({
                            json: {
                                data,
                                errors: [
                                    {
                                        message: "Assessment unavailable",
                                        path: ["meshPacketReceptionById", "pathAssessment"],
                                    },
                                ],
                            },
                        });
                    break;
                }
                case "PacketPathCandidates":
                    await relatedHold;
                    data = {
                        meshPacketReceptionById: {
                            __typename: "MeshPacketReception",
                            pathAssessment: {
                                hops: [
                                    {
                                        position: 0,
                                        candidates: {
                                            hasMore: variables.candidateOffset === 0,
                                            items: [
                                                {
                                                    nodeId:
                                                        variables.candidateOffset === 0
                                                            ? "candidate"
                                                            : "second-candidate",
                                                    publicKey:
                                                        variables.candidateOffset === 0
                                                            ? "abcd"
                                                            : "ef01",
                                                    confidence: "STRONG",
                                                    selected: variables.candidateOffset === 0,
                                                    reasons: ["PREFIX_MATCH"],
                                                    supportCount: 0,
                                                },
                                            ],
                                        },
                                    },
                                ],
                            },
                        },
                    };
                    break;
                case "PacketHearingPayload":
                    await relatedHold;
                    if (variables.id === "different-packet")
                        return route.fulfill({
                            json: { errors: [{ message: "Related lookup failed" }] },
                        });
                    data = {
                        meshPacketById: {
                            __typename: "MeshPacket",
                            sharedPayload: { id: "shared-payload" },
                        },
                    };
                    break;
                case "PacketOtherHearings":
                    data = {
                        meshPacketPayloadById: {
                            __typename: "MeshPacketPayload",
                            receptions: connection([
                                { ...reception("history-12"), packetId: "exact-packet" },
                                { ...reception("other-hearing"), packetId: "different-packet" },
                            ]),
                        },
                    };
                    break;
                default:
                    throw new Error(`Unexpected operation ${operationName}`);
            }
            return route.fulfill({ json: { data } });
        });
        await page.routeWebSocket("**/*", (socket) => {
            if (socket.url() !== "ws://127.0.0.1:5100/graphql/ws") return socket.close();
            socket.onMessage((raw) => {
                const message = JSON.parse(raw);
                if (message.type === "connection_init")
                    socket.send(JSON.stringify({ type: "connection_ack" }));
                if (message.type === "subscribe") operations.push({ socket, ...message });
                if (message.type === "complete") {
                    const operation = operations.find(({ id }) => id === message.id);
                    if (operation) operation.completed = true;
                }
            });
            socket.onClose(() => {
                for (const operation of operations) {
                    if (operation.socket === socket) operation.ended = true;
                }
            });
        });
        const liveOperations = () =>
            operations.filter(({ payload }) =>
                payload.query.includes("meshPacketReceptionProcessed"),
            );
        const activeLive = () =>
            liveOperations().filter(({ completed, ended }) => !completed && !ended);
        const sentHistory = () =>
            requests.filter(({ operationName }) => operationName === "PacketHistory");
        const status = (name) => page.locator(`[data-feed-status="${name}"]`);
        const row = (id) => page.locator(`[data-reception-id="${uuid(id)}"]`);
        const addLive = (node) => {
            const [operation] = activeLive();
            operation.socket.send(
                JSON.stringify({
                    type: "next",
                    id: operation.id,
                    payload: { data: { meshPacketReceptionProcessed: node } },
                }),
            );
        };
        const waitForOperation = async (count) => {
            await assertEventually(() => assert.equal(liveOperations().length, count));
            assert.equal(activeLive().length, 1);
            assert.doesNotMatch(activeLive()[0].payload.query, /meshPacketReceptionProcessed\s*\(/);
        };
        const position = (id) => row(id).evaluate((element) => element.getBoundingClientRect().top);
        const setPaused = (paused) =>
            page.evaluate(async (value) => {
                const { liveActivityStore } = await import("/src/live-activity.ts");
                liveActivityStore.getState().setActivityPaused(value);
            }, paused);

        await page.goto(`${origin}/packets`);
        await row("history-0").waitFor();
        await waitForOperation(1);
        const catalogEmpty = page.getByText("No options available.", { exact: true });
        await assertEventually(() =>
            assert.ok(requests.some((r) => r.operationName === "PacketFilterOptions")),
        );
        assert.equal(await catalogEmpty.count(), 0, "pending catalogs are not empty");
        const failedCatalog = page.waitForResponse(
            (response) =>
                response.request().postDataJSON()?.operationName === "PacketFilterOptions",
        );
        releaseCatalog();
        await (await failedCatalog).finished();
        // Let the browser consume the response and settle the query before checking the UI.
        await page.evaluate(
            () =>
                new Promise((resolve) =>
                    requestAnimationFrame(() => requestAnimationFrame(resolve)),
                ),
        );
        assert.equal(await catalogEmpty.count(), 0, "failed catalogs are not empty");

        catalogScenario = "empty";
        await page.reload();
        await waitForOperation(2);
        await assertEventually(async () => assert.equal(await catalogEmpty.count(), 2));

        catalogScenario = "populated";
        operations.length = 0;
        requests.length = 0;
        await page.reload();
        await row("history-0").waitFor();
        await waitForOperation(1);
        assert.equal(await status("live").count(), 0, "acknowledgment is not delivery");
        assert.equal(
            await page.getByRole("button", { name: /Pause|Resume|Reconnect live updates/ }).count(),
            0,
        );
        assert.ok(
            await page.getByRole("searchbox", { name: /Search by packet code/ }).isDisabled(),
        );
        assert.ok(
            await page.getByRole("checkbox", { name: "Unavailable", exact: true }).isDisabled(),
        );
        await page.getByRole("checkbox", { name: "Other observer", exact: true }).waitFor();
        await page.getByRole("checkbox", { name: "KUN", exact: true }).waitFor();
        const filter = sentHistory().find(({ variables }) => variables.after === null).variables
            .filter;
        assert.ok(Number.isFinite(Date.parse(filter.arrivedTo)));
        assert.ok(
            requests
                .filter(({ operationName }) => operationName === "PacketHistory")
                .every(({ query }) => !/pathAssessment|sharedPayload|pathHops/.test(query)),
        );
        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = 200;
        });
        await row("history-12").waitFor();
        await row("history-12").click();
        await row("history-12").focus();
        assert.ok((await row("history-12").getAttribute("data-selected")) !== null);
        const announcement = page.getByRole("status", { name: "Selected reception" });
        const beforeAnnouncement = await announcement.textContent();
        assert.match(beforeAnnouncement, /^Reception \d+ of /);
        const resultsAnnouncement = page.getByRole("status", { name: "Reception results" });
        const beforeResults = await resultsAnnouncement.textContent();
        const viewportTop = await position("history-12");
        const originalIndex = await row("history-12").getAttribute("data-row-index");
        addLive(reception("live-one", 3, "2026-11-20T13:00:00Z"));
        addLive(reception("live-one", 3));
        addLive(initial[0]);
        await row("live-one").waitFor({ state: "attached" });
        await assertEventually(async () =>
            assert.notEqual(await row("history-12").getAttribute("data-row-index"), originalIndex),
        );
        await page.waitForFunction(
            ({ y, id }) =>
                Math.abs(
                    document.querySelector(`[data-reception-id="${id}"]`)?.getBoundingClientRect()
                        .top - y,
                ) < 1,
            { y: viewportTop, id: uuid("history-12") },
        );
        assert.ok((await row("history-12").getAttribute("data-selected")) !== null);
        assert.ok(
            await row("history-12").evaluate((element) => element === document.activeElement),
        );
        assert.equal(await announcement.textContent(), beforeAnnouncement);
        assert.equal(await resultsAnnouncement.textContent(), beforeResults);
        await page.getByRole("button", { name: "Next", exact: true }).click();
        assert.notEqual(await announcement.textContent(), beforeAnnouncement);

        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = scroller.scrollHeight;
        });
        releaseOlder();
        await page
            .locator(".packets-results-count")
            .filter({ hasText: /^65 receptions loaded$/ })
            .waitFor();
        await assertEventually(async () =>
            assert.equal(await resultsAnnouncement.textContent(), "65 receptions loaded"),
        );
        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = 32 * 40;
        });
        await row("older-0").waitFor();
        const next = sentHistory().filter(({ variables }) => variables.after !== null);
        assert.deepEqual(
            next.map(({ variables }) => variables.after),
            ["history-next", "duplicates-next"],
        );
        for (const { variables } of next) assert.deepEqual(variables.filter, filter);

        await page.getByRole("checkbox", { name: "Ack", exact: true }).click();
        await row("live-one").waitFor();
        await row("pending-history-type").waitFor();
        await assertEventually(async () =>
            assert.equal(await resultsAnnouncement.textContent(), "2 receptions loaded"),
        );
        await assertEventually(async () =>
            assert.equal(await announcement.textContent(), "Outside the current filter"),
        );
        assert.equal(liveOperations().length, 1);
        assert.deepEqual(sentHistory().at(-1).variables.filter.packetTypes, ["ACK"]);
        const ackResult = await resultsAnnouncement.locator("span").elementHandle();
        await page.getByRole("checkbox", { name: "KUN", exact: true }).click();
        await page.waitForFunction((previous) => !previous.isConnected, ackResult);
        assert.equal(await resultsAnnouncement.textContent(), "2 receptions loaded");
        await page.getByRole("checkbox", { name: "KUN", exact: true }).click();
        await page.getByRole("checkbox", { name: "Ack", exact: true }).click();
        await assertEventually(async () =>
            assert.equal(await resultsAnnouncement.textContent(), "65 receptions loaded"),
        );
        await assertEventually(async () =>
            assert.match(await announcement.textContent(), /^Reception \d+ of \d+: WirePacketCode/),
        );
        assert.equal(liveOperations().length, 1);

        const applyRange = async () => {
            await page.getByRole("button", { name: /Edit Arrival time/ }).click();
            await page.getByRole("textbox", { name: "From" }).fill("2026-11-20 15:00:00");
            await page.getByRole("textbox", { name: "To" }).fill("2026-11-20 17:00:00");
            await page.getByRole("button", { name: "Apply range" }).click();
            await row("bounded-history").waitFor();
            assert.equal(await row("live-one").count(), 0);
            assert.equal(await page.locator("[data-feed-status]").count(), 0);
        };
        await applyRange();
        assert.equal(
            operations.find(({ payload }) => payload.query.includes("meshNodeChanged")).completed,
            undefined,
        );
        const clearRange = () => page.getByRole("button", { name: "Clear arrival time" }).click();
        await clearRange();
        await waitForOperation(2);
        await row("live-one").waitFor();
        const historyCount = sentHistory().length;

        await setPaused(true);
        await status("paused").waitFor();
        await assertEventually(() => assert.equal(activeLive().length, 0));
        await applyRange();
        await clearRange();
        await status("paused").waitFor();
        assert.equal(activeLive().length, 0);
        await setPaused(false);
        await waitForOperation(3);
        const paused = status("paused").first();
        const interruption = await paused.getByRole("time").first().getAttribute("datetime");
        assert.doesNotMatch(await paused.innerText(), /Resumed at/);
        addLive(initial[0]);
        await paused.getByText(/Resumed at/).waitFor();
        assert.equal(await paused.getByRole("time").first().getAttribute("datetime"), interruption);
        assert.equal(sentHistory().length, historyCount);

        const overviewButton = page.getByRole("button", { name: "Full overview" });
        const backToReception = page.getByRole("button", { name: "Back to reception details" });
        const overviewHeading = page.getByRole("heading", { name: "Packet overview", exact: true });
        const overview = page.getByRole("region", { name: "Packet overview", exact: true });
        for (const id of ["history-10", "history-11"]) {
            await row(id).click();
            const response = page.waitForResponse((response) => {
                const request = response.request().postDataJSON();
                return (
                    request?.operationName === "PacketReceptionOverview" &&
                    request.variables.id === uuid(id)
                );
            });
            await overviewButton.click();
            await backToReception.waitFor();
            const overviewPanel = page.locator(".packets-reception-overview");
            await overviewPanel.getByText("WirePacketCode", { exact: true }).waitFor();
            if (id === "history-10") {
                releaseOverview();
            } else {
                const fallbackBadge = overviewPanel.getByRole("button", {
                    name: "Advert",
                    exact: true,
                });
                await fallbackBadge.focus();
                assert.ok(
                    await fallbackBadge.evaluate((element) => element === document.activeElement),
                );
                releasePartialOverview();
            }
            await (await response).finished();
            if (id === "history-10") {
                await page.evaluate(
                    () =>
                        new Promise((resolve) =>
                            requestAnimationFrame(() => requestAnimationFrame(resolve)),
                        ),
                );
                await overviewPanel.getByText("WirePacketCode", { exact: true }).waitFor();
                assert.equal(await overview.count(), 0);
            } else {
                await overview.waitFor();
                assert.ok(
                    await overviewHeading.evaluate((element) => element === document.activeElement),
                );
                await overview
                    .getByRole("region", { name: "Exact packet" })
                    .getByText("WirePacketCode", { exact: true })
                    .waitFor();
                await overview
                    .getByRole("region", { name: "Reception", exact: true })
                    .getByText("broker", { exact: true })
                    .waitFor();
                await overview
                    .getByRole("button", { name: /Inspect prefix 1: ab, Unknown/i })
                    .waitFor();
                assert.equal(
                    requests.filter(({ operationName }) => operationName === "PacketPathCandidates")
                        .length,
                    0,
                );
                const ackFilter = page.getByRole("checkbox", { name: "Ack", exact: true });
                await ackFilter.click();
                await assertEventually(async () =>
                    assert.equal(await announcement.textContent(), "Outside the current filter"),
                );
                assert.ok(await overview.isVisible());
                await ackFilter.click();
                await row(id).waitFor({ state: "attached" });
                await assertEventually(async () =>
                    assert.match(
                        await announcement.textContent(),
                        /^Reception \d+ of \d+: WirePacketCode/,
                    ),
                );
            }
            const previousAnnouncement =
                id === "history-11" ? await announcement.locator("span").elementHandle() : null;
            await backToReception.click();
            if (previousAnnouncement)
                await page.waitForFunction(
                    (previous) => !previous.isConnected,
                    previousAnnouncement,
                );
            await assertEventually(async () =>
                assert.match(
                    await announcement.textContent(),
                    /^Reception \d+ of \d+: WirePacketCode/,
                ),
            );
        }
        await row("history-12").click();
        assert.equal(
            requests.filter(
                ({ operationName, variables }) =>
                    operationName === "PacketReceptionOverview" &&
                    variables.id === uuid("history-12"),
            ).length,
            0,
        );
        await overviewButton.click();
        await page.locator(".packets-reception-overview .ks-reception-facts").waitFor();
        await backToReception.focus();
        releaseFullOverview();
        await page.getByRole("region", { name: "Packet overview", exact: true }).waitFor();
        assert.ok(await backToReception.evaluate((element) => element === document.activeElement));
        assert.equal(await page.getByText("Synthetic fixture", { exact: true }).count(), 0);
        await page
            .getByRole("region", { name: "Exact packet" })
            .getByText("WirePacketCode")
            .waitFor();
        assert.equal(await page.getByRole("button", { name: /Browse .* hearings/ }).count(), 0);
        releaseRelated();
        await page.getByRole("button", { name: /Inspect prefix 1/ }).click();
        await page.getByText("Known repeater", { exact: true }).waitFor();
        await page
            .getByRole("code")
            .filter({ hasText: /^ef01$/ })
            .waitFor();
        const candidatePages = requests.filter(
            ({ operationName }) => operationName === "PacketPathCandidates",
        );
        const [first, second] = candidatePages.slice(-2).map(({ variables }) => variables);
        assert.equal(first.candidateOffset, 0);
        assert.equal(second.candidateOffset, first.candidateCount);
        assert.equal(second.candidateCount, first.candidateCount);
        await page.getByRole("button", { name: "Browse 1 hearings" }).click();
        await page.getByText(/Different packet · shared payload/).waitFor();
        await page.getByRole("button", { name: /Open hearing at/ }).click();
        await page.locator(`[data-overview-reception="${uuid("other-hearing")}"]`).waitFor();
        await assertEventually(() =>
            assert.ok(
                requests.some(
                    ({ operationName, variables }) =>
                        operationName === "PacketHearingPayload" &&
                        variables.id === "different-packet",
                ),
            ),
        );
        await page
            .getByRole("region", { name: "Exact packet" })
            .getByText("WirePacketCode")
            .waitFor();
        await page.getByRole("button", { name: /Inspect prefix 1: ab, Unknown/i }).waitFor();
        await page.getByRole("button", { name: "Back to reception details" }).click();
        await page.getByRole("region", { name: "Reception details", exact: true }).waitFor();

        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = 0;
        });
        addLive(reception("before-disconnect"));
        await row("before-disconnect").waitFor();
        const [active] = activeLive();
        active.ended = true;
        await active.socket.close({ code: 4000, reason: "Test disconnect" });
        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = 0;
        });
        await status("lost-connection").waitFor();
        await page.evaluate(async () => {
            const { reconnectNodeRegistry } = await import("/src/nodes/node-registry-sync.ts");
            reconnectNodeRegistry();
        });
        await waitForOperation(4);
        const nodeOperations = () =>
            operations.filter(({ payload }) => payload.query.includes("meshNodeChanged"));
        const currentRegistry = nodeOperations().at(-1);
        assert.equal(currentRegistry.socket, activeLive()[0].socket);
        await page.getByRole("link", { name: "Nodes", exact: true }).click();
        await page.waitForURL(`${origin}/nodes`);
        assert.equal(activeLive().length, 0);
        assert.equal(currentRegistry.completed, undefined);
        currentRegistry.socket.send(
            JSON.stringify({
                type: "next",
                id: currentRegistry.id,
                payload: { data: { meshNodeChanged: { ...registryNode, name: "Still syncing" } } },
            }),
        );
        await page.waitForFunction(async () => {
            const { getMeshNode } = await import("/src/nodes/node-registry.ts");
            return getMeshNode("candidate")?.name === "Still syncing";
        });
        await page.getByRole("link", { name: "Packets", exact: true }).click();
        await waitForOperation(5);
        addLive(reception("before-operation-error"));
        await row("before-operation-error").waitFor();
        const failed = activeLive()[0];
        failed.ended = true;
        failed.socket.send(
            JSON.stringify({
                type: "error",
                id: failed.id,
                payload: [{ message: "Operation failed" }],
            }),
        );
        await status("lost-connection").first().waitFor();
        await setPaused(true);
        await setPaused(false);
        await waitForOperation(6);
        await page.getByRole("link", { name: "Nodes", exact: true }).click();
        await page.waitForURL(`${origin}/nodes`);
        assert.equal(activeLive().length, 0);
        assert.equal(currentRegistry.completed, undefined);

        await page.setViewportSize({ width: 390, height: 844 });
        await page.getByRole("link", { name: "Packets", exact: true }).click();
        await waitForOperation(7);
        await row("history-12").evaluate((card) => card.scrollIntoView({ block: "center" }));
        const mobileTop = await position("history-12");
        addLive(reception("mobile-live"));
        addLive(initial[3]);
        await row("mobile-live").waitFor();
        await page.waitForFunction(
            ({ y, id }) =>
                Math.abs(
                    document
                        .querySelector(`[data-packet-cards-scroll] [data-reception-id="${id}"]`)
                        ?.getBoundingClientRect().top - y,
                ) < 1,
            { y: mobileTop, id: uuid("history-12") },
        );
        assert.equal(await row("history-3").count(), 1);

        await page.setViewportSize({ width: 1440, height: 900 });
        const scroller = page.locator("[data-packet-table-scroll]");
        await scroller.evaluate((element) => {
            element.scrollTop = 0;
        });
        await row("mobile-live").click();
        await row("mobile-live").focus();
        await page.evaluate(
            async (receptions) => {
                const { retainLiveReception } = await import("/src/receptions/live-receptions.ts");
                for (const reception of receptions) retainLiveReception(reception);
            },
            Array.from({ length: 500 }, (_, index) => reception(`fifo-${index}`)),
        );
        await assertEventually(async () =>
            assert.equal(await announcement.textContent(), "Not in the loaded receptions"),
        );
        assert.equal(await row("mobile-live").count(), 0);
        assert.ok(await scroller.evaluate((element) => element === document.activeElement));
        assert.deepEqual(errors, []);
    },
);
