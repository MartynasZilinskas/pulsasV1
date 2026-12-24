import assert from "node:assert/strict";
import { test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { chromium } from "playwright";
import { createServer } from "vite";

const gateway = "http://127.0.0.1:5100";
const openFilter = (page, name) => page.getByRole("button", { name, exact: true }).click();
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

test("the Packets histogram refreshes its own rolling tail and zooms to the sampled range", async (t) => {
    const vite = await createServer({
        cacheDir: "../../.tmp/vite-packet-histogram-test",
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
    page.setDefaultTimeout(5000);
    await page.clock.install({ time: new Date("2026-11-20T15:00:00Z") });
    let sendReception;
    await page.routeWebSocket("**/*", (socket) => {
        if (socket.url() !== "ws://127.0.0.1:1/graphql/ws") return socket.close();
        socket.onMessage((raw) => {
            const message = JSON.parse(raw);
            if (message.type === "connection_init")
                socket.send(JSON.stringify({ type: "connection_ack" }));
            if (
                message.type === "subscribe" &&
                message.payload.query.includes("meshPacketReceptionProcessed")
            )
                sendReception = (node) =>
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id: message.id,
                            payload: { data: { meshPacketReceptionProcessed: node } },
                        }),
                    );
        });
    });
    const requests = [];
    const history = [];
    const at = (time) => `2026-11-20T${time}Z`;
    const bucket = (from, to, count = 0) => ({
        from: at(from),
        to: at(to),
        packetTypes: count ? [{ packetType: "ADVERT", count }] : [],
    });
    const original = [
        bucket("14:00:00", "14:15:00"),
        {
            from: at("14:15:00"),
            to: at("14:30:00"),
            packetTypes: [
                { packetType: "ADVERT", count: 8 },
                { packetType: "GROUP_TEXT", count: 1 },
                { packetType: "GROUP_DATA", count: 1 },
            ],
        },
        bucket("14:30:00", "14:45:00", 3),
    ];
    const missed = [
        bucket("14:30:00", "14:45:00", 8),
        bucket("14:45:00", "15:00:00"),
        bucket("15:00:00", "15:15:00", 2),
    ];
    const sampledAt = at("15:06:07.123456789");
    let response, releaseTail, releaseFirstPoll;
    const firstPoll = new Promise((resolve) => {
        releaseFirstPoll = resolve;
    });
    const heldTail = new Promise((resolve) => {
        releaseTail = resolve;
    });
    const groupText = reception("group-text", 5);
    Object.assign(groupText.packet, {
        routeType: "TRANSPORT_FLOOD",
        scopeName: "#baltics",
        payload: {
            __typename: "GroupTextPayload",
            type: 5,
            channelHash: "d9",
            chatMessage: {
                id: uuid("chat"),
                channel: { id: uuid("channel"), name: "#test" },
                claimedSenderName: "Ada",
                text: "Ada: On my way",
            },
        },
    });
    await page.route("**/*", async (route) => {
        const url = new URL(route.request().url());
        if (url.origin !== origin) return route.abort();
        if (url.pathname === "/geography/areas.geojson") return route.fulfill({ status: 404 });
        if (url.pathname !== "/graphql") return route.continue();
        const { operationName, variables, query } = route.request().postDataJSON();
        if (operationName === "NodeRegistry")
            return route.fulfill({ json: { data: { meshNodes: connection([]) } } });
        if (operationName === "PacketFilterOptions")
            return route.fulfill({
                json: { data: { observers: connection([]), regions: connection([]) } },
            });
        if (operationName === "PacketHistory") {
            history.push(variables);
            assert.match(query, /routeType\s+scopeName\s+unresolvedScopeCode/);
            const groupData = reception("group-data", 6);
            Object.assign(groupData.packet, {
                routeType: "TRANSPORT_FLOOD",
                unresolvedScopeCode: "BEEF",
            });
            groupData.packet.payload = { __typename: "GroupDataPayload", type: 6 };
            return route.fulfill({
                json: {
                    data: {
                        meshPacketReceptions: connection([
                            reception("histogram-row"),
                            groupText,
                            groupData,
                        ]),
                    },
                },
            });
        }
        if (operationName === "PacketReceptionOverview") {
            const selected = variables.id === groupText.id ? groupText : reception("histogram-row");
            assert.equal(variables.id, selected.id);
            return route.fulfill({
                json: {
                    data: {
                        meshPacketReceptionById: {
                            ...selected,
                            __typename: "MeshPacketReception",
                            broker: null,
                            heardAt: null,
                            rssi: null,
                            snr: null,
                            pathAssessment: null,
                        },
                    },
                },
            });
        }
        assert.equal(operationName, "PacketReceptionHistogram");
        requests.push(variables);
        return route.fulfill({ json: await response(variables) });
    });
    const snapshot = (buckets, cursor, sample = null) => ({
        data: {
            meshPacketReceptionHistogram: {
                from: buckets[0].from,
                to: buckets.at(-1).to,
                sampledAt: sample,
                isSnapshot: true,
                nextRefreshCursor: cursor,
                buckets,
            },
        },
    });
    response = async ({ refreshCursor }) => {
        if (!refreshCursor) return snapshot(original, "initial", at("14:32:00.123457"));
        await firstPoll;
        const result = snapshot(original, "same", at("14:33:00.123456789"));
        Object.assign(result.data.meshPacketReceptionHistogram, {
            isSnapshot: false,
            buckets: [bucket("14:30:00", "14:45:00", 5)],
        });
        return result;
    };

    await page.goto(`${origin}/packets?packetMode=receptions`);
    const bins = page.locator("[data-histogram-bucket]");
    const starts = () =>
        bins.evaluateAll((nodes) => nodes.map((node) => node.dataset.histogramBucket));
    await bins.nth(2).waitFor();
    assert.equal(
        await page.getByRole("button", { name: "Last 24h" }).getAttribute("aria-pressed"),
        "true",
    );
    const toolbar = page.locator(".packets-toolbar");
    const toolbarCenters = () =>
        toolbar.locator('input[type="search"], button:visible').evaluateAll((controls) =>
            controls.map((control) => {
                const { y, height } = control.getBoundingClientRect();
                return { center: y + height / 2, height };
            }),
        );
    const wideControls = await toolbarCenters();
    assert.equal(wideControls[0].height, 32);
    for (const { center, height } of wideControls) {
        assert.ok(Math.abs(center - wideControls[0].center) < 1);
        assert.equal(height, wideControls[0].height);
    }
    const chartBounds = () =>
        page.locator(".packets-histogram-body").evaluate((el) => {
            const { y, height } = el.getBoundingClientRect();
            return { y, height };
        });
    const resultsTop = () =>
        page.locator(".packets-results-count").evaluate((el) => el.getBoundingClientRect().top);
    const initialChart = await chartBounds();
    const initialResultsTop = await resultsTop();
    const plot = page.locator("[data-histogram-plot]");
    const readPlot = () =>
        plot.evaluate((element) => {
            const { y, height } = element.getBoundingClientRect();
            const { backgroundImage, borderBottomColor } = getComputedStyle(element);
            return { y, height, backgroundImage, borderBottomColor };
        });
    const initialPlot = await readPlot();
    const originalPlot = await plot.elementHandle();
    const axisLabels = page.locator(".time-histogram-axis > span");
    assert.ok((await axisLabels.count()) > 0);
    assert.deepEqual(requests[0], { window: "ROLLING_DAY", filter: {}, refreshCursor: null });
    await bins.first().hover();
    await page.getByText("0 receptions", { exact: true }).waitFor();
    assert.equal(await page.getByText("Histogram could not be loaded.").count(), 0);
    const mixedBucket = bins.nth(1);
    await mixedBucket.hover();
    const segments = await mixedBucket
        .locator("span")
        .evaluateAll((spans) => spans.map((span) => getComputedStyle(span).backgroundColor));
    const breakdown = page.locator(".time-histogram-counts");
    const badgeColors = [];
    const swatchColors = [];
    for (const [type, name] of [
        ["0x04", "Advert"],
        ["0x05", "Group text"],
        ["0x06", "Group data"],
    ]) {
        const badge = page.locator(`.packet-reception-table [data-packet-type="${type}"]`);
        const { color, fill } = await badge.evaluate((element) => ({
            color: getComputedStyle(element).color,
            fill: getComputedStyle(element.closest("td")).backgroundColor,
        }));
        const swatch = breakdown.getByText(name, { exact: true }).locator("span");
        swatchColors.push(await swatch.evaluate((span) => getComputedStyle(span).backgroundColor));
        badgeColors.push({ color, fill });
    }
    assert.deepEqual(segments, swatchColors);
    assert.notEqual(swatchColors[1], swatchColors[2]);
    assert.notEqual(badgeColors[1].color, badgeColors[2].color);
    assert.notEqual(badgeColors[1].fill, badgeColors[2].fill);
    const routeBadge = (id) => page.locator(`[data-reception-id="${uuid(id)}"] .ks-route-badge`);
    await page
        .locator(".packet-reception-table")
        .getByText("#test Ada: On my way", { exact: true })
        .waitFor();
    for (const [id, label, tone] of [
        ["group-text", "#baltics", "green"],
        ["group-data", "BEEF", "amber"],
    ]) {
        const route = routeBadge(id);
        const scope = route.locator("code");
        assert.match(await route.textContent(), /T·Flood/);
        assert.equal(await scope.getAttribute("data-tone"), tone);
        assert.ok((await scope.textContent()).endsWith(label));
        await scope.waitFor();
    }
    assert.equal(await routeBadge("histogram-row").locator("code").count(), 0);
    await routeBadge("group-text").click();
    const message = page.locator(`[data-overview-reception="${groupText.id}"]`);
    await message.getByText("Group text", { exact: true }).waitFor();
    const summary = message.getByRole("region", { name: "Summary" });
    await summary.getByText("Ada", { exact: true }).waitFor();
    await summary.getByText("On my way", { exact: true }).waitFor();
    const destination = new URL(await summary.getByRole("link").getAttribute("href"), origin);
    assert.equal(destination.pathname, "/channels");
    assert.equal(destination.searchParams.get("message"), uuid("chat"));
    assert.equal(destination.searchParams.get("channel"), uuid("channel"));
    assert.doesNotMatch(await message.innerText(), /Message text not shown|Channel hash|Ada:/);
    await page.getByRole("button", { name: "Close reception details" }).click();
    const showOpenCount = async (count) => {
        await bins.last().hover();
        await page.getByText(`${count} receptions`, { exact: true }).waitFor();
    };
    const buffer = (receptions) =>
        page.evaluate(async (nodes) => {
            const { liveReceptions } = await import("/src/receptions/live-receptions.ts");
            liveReceptions.setState({ receptions: nodes });
        }, receptions);
    const included = reception("provisional-advert", 4, at("14:32:00.123457"));
    const olderDelivery = reception("older-delivery", 4, at("14:32:00.123456"));
    const nextBucket = reception("next-bucket", 4, at("14:45:00"));
    await assertEventually(() => assert.ok(sendReception));
    await showOpenCount(3);
    for (const { id, arrivedAt, observer, region, packet } of [
        olderDelivery,
        nextBucket,
        included,
    ]) {
        sendReception({
            id,
            arrivedAt,
            observer: { id: observer.id },
            region,
            packet: {
                __typename: "MeshPacket",
                shortHash: packet.shortHash,
                routeType: packet.routeType,
                payload: { type: 4, name: "Hilltop" },
            },
        });
        await page.locator(`[data-reception-id="${id}"]`).waitFor();
        const total = id === included.id ? "4 receptions" : "3 receptions";
        await page.locator(".time-histogram-inspect").getByText(total, { exact: true }).waitFor();
    }
    assert.equal(
        await bins
            .last()
            .locator("span")
            .evaluate((segment) => segment.style.height),
        "40%",
    );
    assert.ok(requests.every(({ refreshCursor }) => refreshCursor === null));
    const provisional = [included, included, olderDelivery, nextBucket];
    const typeTime = at("14:32:01");
    const reserved = reception("provisional-reserved", 12, typeTime);
    reserved.packet.payload.__typename = "Reserved12Payload";
    const unavailable = reception("provisional-unavailable", 4, typeTime);
    unavailable.packet = { __typename: "MeshPacketDecodeError", message: "No decoded packet" };
    const pending = reception("provisional-pending", 4, typeTime);
    pending.packet.payload = null;
    await buffer([reserved, unavailable, pending, ...provisional]);
    await showOpenCount(6);
    const types = await page.locator(".time-histogram-inspect").innerText();
    assert.match(types, /Reserved 0x0C\s+1/);
    assert.match(types, /Unavailable\s+1/);
    await buffer(provisional);
    await showOpenCount(4);
    const beforePause = requests.length;

    const pause = (paused) =>
        page.evaluate(async (value) => {
            const { liveActivityStore } = await import("/src/live-activity.ts");
            liveActivityStore.getState().setActivityPaused(value);
            await new Promise((resolve) =>
                requestAnimationFrame(() => requestAnimationFrame(resolve)),
            );
        }, paused);
    await pause(true);
    const inFlightArrival = reception("in-flight-ack", 3, at("14:33:00.123457"));
    await buffer([inFlightArrival, ...provisional]);
    await showOpenCount(3);
    await page.clock.fastForward(60_000);
    assert.equal(requests.length, beforePause);
    await buffer(provisional);
    await pause(false);
    await page.clock.fastForward(30_001);
    await assertEventually(() => assert.equal(requests.at(-1).refreshCursor, "initial"));
    await buffer([inFlightArrival, ...provisional]);
    await showOpenCount(5);
    releaseFirstPoll();
    await showOpenCount(6);
    const readout = await page.locator(".time-histogram-inspect").innerText();
    assert.match(readout, /Advert\s+5/);
    assert.match(readout, /Ack\s+1/);
    await buffer([]);
    await showOpenCount(5);
    assert.deepEqual(
        await starts(),
        original.map(({ from }) => from),
    );

    let weekSnapshot = 0;
    let releaseWeek;
    const heldWeek = new Promise((resolve) => {
        releaseWeek = resolve;
    });
    response = async ({ refreshCursor, window }) => {
        if (refreshCursor === "same") {
            await heldTail;
            return snapshot(missed, "stale", sampledAt);
        }
        if (refreshCursor === "expired")
            return { errors: [{ message: "Expired", extensions: { code: "INVALID_CURSOR" } }] };
        if (refreshCursor === "fresh") {
            const result = snapshot(missed, "after-gap", sampledAt);
            result.data.meshPacketReceptionHistogram.isSnapshot = false;
            return result;
        }
        if (window === "ROLLING_WEEK") {
            await heldWeek;
            return snapshot(original, ++weekSnapshot === 1 ? "expired" : "fresh", at("14:33:00"));
        }
        return { errors: [{ message: "Could not read" }] };
    };
    await page.clock.fastForward(30_001);
    await assertEventually(() => assert.equal(requests.at(-1).refreshCursor, "same"));
    await page.setViewportSize({ width: 390, height: 844 });
    await routeBadge("group-text").getByText("#baltics", { exact: true }).waitFor();
    const period = page.getByRole("combobox", { name: "Histogram period" });
    assert.equal(await period.innerText(), "Last 24h");
    await assertEventually(async () => {
        const [groups, receptions, search, ...actions] = await toolbarCenters();
        assert.equal(groups.center, receptions.center);
        assert.ok(actions.length >= 3);
        assert.ok(search.center > groups.center + 20);
        assert.ok(actions.every(({ center }) => center > search.center + 20));
        assert.ok(actions.every(({ center }) => Math.abs(center - actions[0].center) < 1));
        assert.ok(actions.every(({ height }) => height === search.height));
    });
    await period.press("ArrowDown");
    await page.getByRole("option", { name: "Last 7d", exact: true }).click();
    await page.setViewportSize({ width: 1440, height: 900 });
    assert.equal(
        await page.getByRole("button", { name: "Last 7d" }).getAttribute("aria-pressed"),
        "true",
    );
    await page.getByRole("status").filter({ hasText: "Loading histogram…" }).waitFor();
    assert.deepEqual(await chartBounds(), initialChart);
    assert.equal(await resultsTop(), initialResultsTop);
    assert.ok(await plot.isVisible());
    assert.deepEqual(await readPlot(), initialPlot);
    assert.ok(await plot.evaluate((element, original) => element === original, originalPlot));
    assert.equal(await plot.getAttribute("inert"), "");
    assert.equal(await bins.count(), 0);
    assert.equal(await axisLabels.count(), 0);
    releaseWeek();
    await assertEventually(async () =>
        assert.deepEqual(
            await starts(),
            original.map(({ from }) => from),
        ),
    );
    assert.deepEqual(await chartBounds(), initialChart);
    assert.equal(await resultsTop(), initialResultsTop);
    assert.deepEqual(await readPlot(), initialPlot);
    assert.equal(await plot.getAttribute("inert"), null);
    assert.ok((await axisLabels.count()) > 0);
    releaseTail();
    await page.clock.fastForward(30_001);
    await assertEventually(() =>
        assert.deepEqual(
            requests.slice(-2).map(({ refreshCursor }) => refreshCursor),
            ["expired", null],
        ),
    );
    await page.clock.fastForward(30_001);
    await assertEventually(() => assert.equal(requests.at(-1).refreshCursor, "fresh"));
    await assertEventually(async () =>
        assert.deepEqual(
            await starts(),
            missed.map(({ from }) => from),
        ),
    );
    assert.equal(history.length, 1, "presets and tail reads do not touch row history");

    response = ({ window, filter }) =>
        window === "HISTORICAL"
            ? snapshot([{ from: filter.arrivedFrom, to: filter.arrivedTo, packetTypes: [] }], null)
            : { errors: [{ message: "Could not read" }] };
    await bins.last().click();
    await page.getByRole("button", { name: "Zoom", exact: true }).click();
    const historic = { arrivedFrom: at("15:00:00.000000000"), arrivedTo: sampledAt };
    await assertEventually(() =>
        assert.deepEqual(requests.at(-1), {
            window: "HISTORICAL",
            filter: historic,
            refreshCursor: null,
        }),
    );
    await bins.first().waitFor();
    assert.deepEqual(await starts(), [historic.arrivedFrom]);
    await buffer([reception("historical-arrival", 4, at("15:01:00"))]);
    await showOpenCount(0);
    assert.deepEqual(history.at(-1).filter, historic);
    const requestCount = requests.length;
    await page.clock.fastForward(60_000);
    assert.equal(requests.length, requestCount, "a bounded range that includes today never polls");
    await page.getByRole("button", { name: "Clear arrival time" }).click();
    await page.getByRole("status").filter({ hasText: "Histogram could not be loaded." }).waitFor();
    assert.deepEqual(await chartBounds(), initialChart);
    assert.equal(await resultsTop(), initialResultsTop);
    assert.deepEqual(requests.at(-1), { window: "ROLLING_WEEK", filter: {}, refreshCursor: null });
    assert.equal(await bins.count(), 0, "an error never displays synthetic zero buckets");
    response = () => snapshot(original, "filtered", at("14:33:00"));
    await openFilter(page, "Packet type");
    await page.getByRole("checkbox", { name: "Advert", exact: true }).click();
    await bins.first().waitFor();
    const filtered = { packetTypes: ["ADVERT"] };
    assert.deepEqual(requests.at(-1), {
        window: "ROLLING_WEEK",
        filter: filtered,
        refreshCursor: null,
    });
    assert.deepEqual(history.at(-1).filter, {
        ...filtered,
        arrivedTo: history[0].filter.arrivedTo,
    });
    await buffer([
        reception("filtered-ack", 3, at("14:33:00")),
        reception("filtered-advert", 4, at("14:33:00")),
    ]);
    await showOpenCount(4);
    const row = page.locator(`[data-reception-id="${uuid("histogram-row")}"]`);
    const showDetails = page.getByRole("button", { name: "Show details", exact: true });
    const hideDetails = toolbar.getByRole("button", { name: "Hide details", exact: true });
    const urlSearch = () => new URL(page.url()).searchParams;
    await row.press("Enter");
    await hideDetails.press("Enter");
    const selectedUrl = page.url();
    assert.equal(urlSearch().get("reception"), uuid("histogram-row"));
    assert.equal(await row.getAttribute("aria-current"), "true");
    await showDetails.press("Enter");
    assert.equal(page.url(), selectedUrl);
    await page.getByRole("button", { name: "Close reception details" }).press("Enter");
    await page.waitForURL((url) => !url.searchParams.has("reception"));
    const selectedSearch = new URL(selectedUrl).searchParams;
    selectedSearch.delete("reception");
    assert.equal(urlSearch().toString(), selectedSearch.toString());
    assert.equal(await showDetails.count(), 0);
    assert.equal(await hideDetails.count(), 0);
    assert.equal(await row.getAttribute("aria-current"), null);
    await page.getByRole("button", { name: "Clear filters" }).click();
    await assertEventually(() =>
        assert.deepEqual(requests.at(-1), {
            window: "ROLLING_WEEK",
            filter: {},
            refreshCursor: null,
        }),
    );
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
            hasTouch: true,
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
        let failCandidates = true;
        let failAssessment = true;
        const relatedHold = new Promise((resolve) => {
            releaseRelated = resolve;
        });
        page.on("pageerror", (error) => errors.push(error.message));
        const initial = Array.from({ length: 32 }, (_, index) => reception(`history-${index}`));
        const older = Array.from({ length: 32 }, (_, index) => reception(`older-${index}`));
        const registryNode = {
            id: uuid("candidate"),
            name: "Known repeater",
            publicKey: "abcd".repeat(16),
            advertPathPrefixWidth: "ONE_BYTE",
            regionCode: "KUN",
            role: "REPEATER",
            sourceType: "ObservedAdvert",
            hasAcceptedAdvert: true,
            location: null,
        };
        await page.addInitScript(() => {
            Object.defineProperty(navigator, "clipboard", {
                value: {
                    writeText: async (value) => {
                        window.copiedLink = value;
                    },
                },
            });
        });
        await page.route("**/*", async (route) => {
            const url = new URL(route.request().url());
            if (url.origin !== origin) return route.abort();
            if (url.pathname === "/geography/areas.geojson") return route.fulfill({ status: 404 });
            if (url.pathname !== "/graphql") return route.continue();
            const { operationName, variables, query } = route.request().postDataJSON();
            requests.push({ operationName, variables, query });
            let data;
            switch (operationName) {
                case "NodeRegistry":
                    data = {
                        meshNodes: connection([registryNode]),
                        minimumAdvertPrefixBytes: 2,
                        minimumHopPrefixBytes: 1,
                    };
                    break;
                case "NodeObservers":
                    data = { observers: connection([]) };
                    break;
                case "NodeActivity":
                    assert.equal(variables.id, registryNode.id);
                    data = { meshNodeActivity: null };
                    break;
                case "NodeAdvertReceptions":
                    assert.equal(variables.id, registryNode.id);
                    data = { meshNodeAdvertReceptions: connection([]) };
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
                case "PacketGroupHistory":
                    data = { meshPacketGroups: connection([]) };
                    break;
                case "PacketGroupHistogram":
                case "PacketReceptionHistogram": {
                    const {
                        arrivedFrom = "2026-11-20T14:00:00Z",
                        arrivedTo = "2026-11-20T14:15:00Z",
                    } = variables.filter;
                    data = {
                        [operationName === "PacketGroupHistogram"
                            ? "meshPacketGroupHistogram"
                            : "meshPacketReceptionHistogram"]: {
                            from: arrivedFrom,
                            to: arrivedTo,
                            sampledAt: null,
                            isSnapshot: true,
                            nextRefreshCursor: null,
                            buckets: [{ from: arrivedFrom, to: arrivedTo, packetTypes: [] }],
                        },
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
                    assert.match(query, /matchingNode\s*\{/);
                    assert.doesNotMatch(query, /\bassessedAt\b/);
                    const { observer } = reception(id);
                    data = {
                        minimumHopPrefixBytes: 1,
                        meshPacketReceptionById: {
                            ...reception(id),
                            observer: {
                                ...observer,
                                matchingNode:
                                    id === "history-12"
                                        ? {
                                              id: uuid("tower"),
                                              publicKey: observer.publicKey,
                                              name: "Kaunas tower",
                                              role: "REPEATER",
                                          }
                                        : null,
                            },
                            sharedPayloadId: id === "history-12" ? uuid("parent") : null,
                            __typename: "MeshPacketReception",
                            broker: { name: "broker" },
                            heardAt: null,
                            rssi: id === "history-11" ? null : -91,
                            snr: id === "history-11" ? 0 : 2,
                            packet: {
                                ...reception(id).packet,
                                pathPrefixWidth: "ONE_BYTE",
                                pathHops:
                                    id === "history-12"
                                        ? [{ prefix: "ab" }, { prefix: "cd" }]
                                        : [{ prefix: "ab" }],
                                id: id === "other-hearing" ? "different-packet" : "exact-packet",
                            },
                            pathAssessment:
                                id !== "history-12"
                                    ? null
                                    : {
                                          pathKind: "FLOOD_HISTORY",
                                          status: "PARTIAL",
                                          hops: [
                                              {
                                                  position: 0,
                                                  width: 1,
                                                  prefix: "ab",
                                                  outcome: "RESOLVED",
                                                  preferredCandidate: {
                                                      publicKey: registryNode.publicKey,
                                                  },
                                              },
                                              {
                                                  position: 1,
                                                  width: 1,
                                                  prefix: "cd",
                                                  outcome: "UNKNOWN",
                                              },
                                          ],
                                      },
                        },
                    };
                    if (id === "history-11" && !failAssessment) {
                        const result = data.meshPacketReceptionById;
                        result.packet.routeType = "DIRECT";
                        result.pathAssessment = {
                            pathKind: "DIRECT_REMAINING_ROUTE",
                            status: "UNSUPPORTED_DIRECT_ASSESSMENT",
                            hops: [],
                        };
                    }
                    if (id === "history-11" && failAssessment) {
                        failAssessment = false;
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
                    }
                    break;
                }
                case "PacketPathCandidates":
                    await relatedHold;
                    if (failCandidates) {
                        failCandidates = false;
                        return route.fulfill({ status: 503 });
                    }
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
                                                            ? registryNode.id
                                                            : uuid("second-candidate"),
                                                    publicKey:
                                                        variables.candidateOffset === 0
                                                            ? registryNode.publicKey
                                                            : "ef01",
                                                    confidence:
                                                        variables.candidateOffset === 0
                                                            ? "STRONG"
                                                            : "WEAK",
                                                    selected: variables.candidateOffset === 0,
                                                    reasons: ["PREFIX_MATCH"],
                                                    supportCount: 0,
                                                },
                                            ],
                                        },
                                    },
                                    { position: 1, candidates: { hasMore: false, items: [] } },
                                ],
                            },
                        },
                    };
                    break;
                case "PacketGroup":
                    await relatedHold;
                    return route.fulfill({
                        json: { errors: [{ message: "Related lookup failed" }] },
                    });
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

        await page.goto(`${origin}/packets?packetMode=receptions`);
        await row("history-0").waitFor();
        await waitForOperation(1);
        const catalogEmpty = page.getByText("No options available.", { exact: true });
        await assertEventually(() =>
            assert.ok(requests.some((r) => r.operationName === "PacketFilterOptions")),
        );
        await openFilter(page, "Observer");
        await openFilter(page, "Region");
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
        await openFilter(page, "Observer");
        await openFilter(page, "Region");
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
        assert.ok(await page.getByRole("searchbox", { name: /^Search packets/ }).isEnabled());
        await openFilter(page, "Packet type");
        const typeOptions = page.getByRole("group", { name: "Packet type options", exact: true });
        const typeList = typeOptions.locator(".ks-searchable-multi-select-scroll");
        const rawCustom = typeOptions.getByRole("checkbox", { name: "Raw custom", exact: true });
        assert.ok(await typeList.evaluate((list) => list.scrollHeight > list.clientHeight));
        await typeList.hover();
        await page.mouse.wheel(0, 400);
        await assertEventually(async () =>
            assert.ok(await typeList.evaluate((list) => list.scrollTop > 0)),
        );
        await typeOptions
            .getByRole("checkbox", { name: "Reserved 0x0E", exact: true })
            .press("Tab");
        await page.keyboard.press("Tab");
        assert.ok(await rawCustom.evaluate((option) => option === document.activeElement));
        await openFilter(page, "Observer");
        await openFilter(page, "Region");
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
                .every(
                    ({ query }) =>
                        /sharedPayloadId/.test(query) &&
                        !/pathAssessment|\bsharedPayload\b|pathHops/.test(query),
                ),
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
        // The old announcement clears before the new filter's history resolves.
        await resultsAnnouncement.locator("span").waitFor({ state: "attached" });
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
        assert.equal(await status("resumed").count(), 0);
        addLive(initial[0]);
        await status("resumed").waitFor();
        assert.equal(await paused.getByRole("time").first().getAttribute("datetime"), interruption);
        assert.equal(sentHistory().length, historyCount);

        const overviewHeading = page.getByRole("heading", {
            name: "Reception details",
            exact: true,
        });
        const overview = page.getByRole("region", { name: "Packet overview", exact: true });
        for (const id of ["history-10", "history-11"]) {
            const response = page.waitForResponse((response) => {
                const request = response.request().postDataJSON();
                return (
                    request?.operationName === "PacketReceptionOverview" &&
                    request.variables.id === uuid(id)
                );
            });
            await row(id).click();
            assert.equal(await page.getByRole("button", { name: "Show full details" }).count(), 0);
            const overviewPanel = page.locator(".packets-reception-overview");
            await overviewPanel.getByText("WirePacketCode", { exact: true }).waitFor();
            if (id === "history-10") {
                releaseOverview();
            } else {
                const fallbackBadge = overviewPanel.getByRole("button", {
                    name: "Node advert",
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
                const facts = overview.getByRole("region", { name: "Exact packet" });
                await facts.getByText("WirePacketCode", { exact: true }).waitFor();
                assert.equal(await facts.locator('dt:text-is("RSSI") + dd').innerText(), "Unknown");
                assert.equal(await facts.locator('dt:text-is("SNR") + dd').innerText(), "0 dB");
                const reporter = overview.getByRole("region", { name: "Observer", exact: true });
                await reporter.getByText("Kaunas observer", { exact: true }).waitFor();
                assert.equal(await reporter.locator("a, button").count(), 0);
                const staticCard = reporter.locator(".reception-observer");
                const background = () =>
                    staticCard.evaluate((el) => getComputedStyle(el).backgroundColor);
                const resting = await background();
                await staticCard.hover();
                assert.equal(await background(), resting);
                assert.doesNotMatch(
                    await reporter.innerText(),
                    /Repeater|matching advert|RSSI|SNR/,
                );
                assert.doesNotMatch(await overview.innerText(), /broker|Technical details/i);
                const retryAssessment = overview.getByRole("button", {
                    name: /retry.*assessment/i,
                });
                await retryAssessment.waitFor();
                await overview.locator(".ks-hop-prefix").filter({ hasText: /^ab$/i }).waitFor();
                assert.equal(
                    await overview.locator('[data-state="missing"], [data-empty]').count(),
                    0,
                );
                await retryAssessment.click();
                await retryAssessment.waitFor({ state: "hidden" });
                const direct = overview.getByRole("region", { name: "Path", exact: true });
                await direct.getByText(/not supported/i).waitFor();
                assert.doesNotMatch(await direct.innerText(), /View on map|Assessed|no .*hops/i);
                await direct
                    .getByRole("button", { name: /ab, Unknown, Candidates unknown/i })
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
            await assertEventually(async () =>
                assert.match(
                    await announcement.textContent(),
                    /^Reception \d+ of \d+: WirePacketCode/,
                ),
            );
        }
        const opening = page.waitForRequest((request) => {
            const body = request.postDataJSON();
            return (
                body?.operationName === "PacketReceptionOverview" &&
                body.variables.id === uuid("history-12")
            );
        });
        await row("history-12").click();
        await opening;
        const investigationUrl = page.url();
        const copyLink = page.getByRole("button", { name: "Copy link", exact: true });
        const initialBox = await copyLink.boundingBox();
        await page.evaluate(() => {
            const write = navigator.clipboard.writeText;
            navigator.clipboard.writeText = async () => {
                navigator.clipboard.writeText = write;
                throw new DOMException("Clipboard denied", "NotAllowedError");
            };
        });
        await copyLink.click();
        await page
            .getByText("Couldn’t copy the link. Copy the address from your browser.")
            .waitFor();
        assert.deepEqual(await copyLink.boundingBox(), initialBox);
        await copyLink.click();
        await page.getByText("Link copied.", { exact: true }).waitFor();
        assert.deepEqual(await copyLink.boundingBox(), initialBox);
        assert.equal(await page.evaluate(() => window.copiedLink), investigationUrl);
        await page.locator(".packets-reception-overview .packet-inspection-facts").waitFor();
        await copyLink.focus();
        releaseFullOverview();
        await overview.waitFor();
        assert.ok(await copyLink.evaluate((element) => element === document.activeElement));
        const hearing = overview.getByRole("region", { name: "Observer", exact: true });
        for (const text of ["Kaunas observer", "Repeater"])
            await hearing.getByText(text, { exact: true }).waitFor();
        assert.doesNotMatch(await hearing.innerText(), /RSSI|SNR/);
        assert.doesNotMatch(
            await overview.innerText(),
            /Kaunas tower|Advertised node|Matched by public key|broker|Technical details/i,
        );
        const nodeCard = hearing.getByRole("link", { name: /Kaunas observer/ });
        assert.equal(await nodeCard.getAttribute("href"), `/nodes/${uuid("tower")}`);
        assert.equal(await nodeCard.locator("a, button").count(), 0);
        assert.equal(await page.getByText("Synthetic fixture", { exact: true }).count(), 0);
        const packetFacts = overview.getByRole("region", { name: "Exact packet" });
        await packetFacts.getByText("WirePacketCode").waitFor();
        assert.equal(await packetFacts.locator('dt:text-is("RSSI") + dd').innerText(), "-91 dBm");
        assert.equal(await packetFacts.locator('dt:text-is("SNR") + dd').innerText(), "2 dB");
        assert.equal(
            await packetFacts.locator('dt:text-is("Heard by observer") + dd').innerText(),
            "Unknown",
        );
        assert.equal(await page.getByRole("button", { name: /Browse .* hearings/ }).count(), 0);
        await overview.getByText("Loading candidates…", { exact: true }).waitFor();
        const pathDetails = overview.getByRole("region", { name: "Path", exact: true });
        assert.doesNotMatch(await pathDetails.innerText(), /Partial|Assessed|not supported/i);
        assert.equal(await overview.locator(".ks-path-hop[data-empty]").count(), 0);
        releaseRelated();
        const retryCandidates = overview.getByRole("button", { name: /retry.*candidate/i });
        await retryCandidates.waitFor();
        assert.equal(await overview.locator(".ks-path-hop[data-empty]").count(), 0);
        await retryCandidates.click();
        const unknown = overview.getByRole("button", {
            name: /Inspect hop 2: cd, Unknown, 0 candidates/,
        });
        assert.equal(await unknown.evaluate((el) => getComputedStyle(el).borderStyle), "dashed");
        await unknown.click();
        await page.getByText(/No candidates for this prefix/).waitFor();
        await page.keyboard.press("Escape");
        const hop = overview.getByRole("button", {
            name: /Inspect hop 1: ab \+1, Resolved, 2 candidates/i,
        });
        await hop.press("Enter");
        const candidate = page.getByRole("button", {
            name: /Open Node overview for Known repeater/,
        });
        await candidate.waitFor();
        const picker = page.getByRole("radiogroup", { name: "Active candidate for hop 1" });
        const preferred = picker.getByRole("radio", { name: /Known repeater/ });
        const alternative = picker.getByRole("radio", { name: /Unnamed node/ });
        assert.ok(await preferred.isChecked());
        assert.doesNotMatch(await picker.innerText(), /abcdabcd|ef01|No location|Assessment pick/);
        await page.getByRole("button", { name: "Evidence", exact: true }).click();
        const evidence = await picker
            .getByRole("list", { name: "Evidence for Known repeater" })
            .innerText();
        assert.match(evidence, /Assessment pick/);
        assert.match(evidence, /Support: 0/);
        assert.match(evidence, /Prefix match/);
        await alternative.click();
        assert.ok(await alternative.isChecked());
        await page.getByRole("button", { name: "Reset", exact: true }).click();
        await hop.and(page.locator(":focus")).waitFor();
        await hop.press("Enter");
        assert.ok(await preferred.isChecked());
        await alternative.click();
        const candidatePages = requests.filter(
            ({ operationName }) => operationName === "PacketPathCandidates",
        );
        const [first, second] = candidatePages.slice(-2).map(({ variables }) => variables);
        assert.equal(first.candidateOffset, 0);
        assert.equal(second.candidateOffset, first.candidateCount);
        assert.equal(second.candidateCount, first.candidateCount);
        await page.keyboard.press("Escape");
        await hop.and(page.locator(":focus")).waitFor();
        await hop.press("Enter");
        await candidate.click();
        await page.getByRole("heading", { name: registryNode.name }).waitFor();
        const nodeGrip = page.getByRole("separator", { name: "Resize node overview" });
        await nodeGrip.press("End");
        const nodePanel = page.getByRole("region", { name: "Node overview", exact: true });
        assert.ok(
            await nodePanel
                .locator(".panel-header")
                .evaluate((el) => el.scrollWidth <= el.clientWidth),
        );
        assert.ok(
            await nodePanel
                .locator(".nodes-overview-body")
                .evaluate((el) => el.scrollWidth <= el.clientWidth),
        );
        assert.equal(page.url(), investigationUrl);
        assert.equal(
            await page.getByRole("link", { name: "Full details" }).getAttribute("href"),
            `/nodes/${registryNode.id}`,
        );
        await page.getByRole("button", { name: "Copy link", exact: true }).click();
        assert.equal(
            await page.evaluate(() => window.copiedLink),
            `${origin}/nodes?node=${registryNode.id}`,
        );
        await page.getByRole("button", { name: "Back to reception", exact: true }).click();
        await hop.and(page.locator(":focus")).waitFor();
        assert.match(await hop.getAttribute("aria-label"), /Manual choice/);
        assert.equal(await overview.getAttribute("data-overview-reception"), uuid("history-12"));
        await page.getByText("Group unavailable", { exact: true }).waitFor();
        await page
            .getByRole("region", { name: "Exact packet" })
            .getByText("WirePacketCode")
            .waitFor();
        await page
            .getByRole("region", { name: "Reception details", exact: true })
            .getByRole("button", { name: "Close reception details" })
            .click();
        await page.waitForURL((url) => !url.searchParams.has("reception"));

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
        await page.waitForFunction(async (id) => {
            const { getMeshNode } = await import("/src/nodes/node-registry.ts");
            return getMeshNode(id)?.name === "Still syncing";
        }, registryNode.id);
        await page.getByRole("link", { name: "Packets", exact: true }).click();
        await waitForOperation(5);
        await page
            .locator('[aria-label="Packet view"]')
            .getByRole("radio", { name: "Receptions" })
            .click();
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
        const toggle = page.getByRole("button", { name: /^Live updates/ });
        await toggle.click();
        await toggle.click();
        await waitForOperation(6);
        addLive(reception("recovered"));
        await row("recovered").waitFor();
        await status("resumed").first().waitFor();
        await page.getByRole("link", { name: "Nodes", exact: true }).click();
        await page.waitForURL(`${origin}/nodes`);
        assert.equal(activeLive().length, 0);
        assert.equal(currentRegistry.completed, undefined);

        await page.setViewportSize({ width: 390, height: 844 });
        await page.getByRole("link", { name: "Packets", exact: true }).click();
        await waitForOperation(7);
        await page
            .locator('[aria-label="Packet view"]')
            .getByRole("radio", { name: "Receptions" })
            .click();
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

        const jump = page.getByRole("button", { name: "Jump to start" });
        await jump.tap();
        await jump.waitFor({ state: "hidden" });
        assert.equal(
            await page.locator("[data-packet-cards-scroll]").evaluate((el) => el.scrollTop),
            0,
        );
        await row("history-12").tap();
        await hop.tap();
        assert.ok(await picker.getByRole("radio", { name: /Still syncing/ }).isChecked());
        await page.getByRole("button", { name: /Open Node overview for Still syncing/ }).tap();
        const nodeDrawer = page.getByRole("dialog", { name: "Node overview" });
        await nodeDrawer.getByRole("heading", { name: "Still syncing" }).waitFor();
        assert.ok(await nodeDrawer.evaluate((el) => el.scrollWidth <= el.clientWidth));
        await nodeDrawer.getByRole("button", { name: "Close node overview" }).tap();
        await page.waitForURL((url) => !url.searchParams.has("reception"));
        await row("history-12").and(page.locator(":focus")).waitFor();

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
