import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";
import { mapReceptionResponse } from "./map-receptions.mjs";

const gateway = "http://127.0.0.1:5100";
const uuid = (number) => `feb00000-0000-4000-8000-${String(number).padStart(12, "0")}`;
const observerId = uuid(1);
const otherObserver = uuid(2);
const selectedId = uuid(900);
const otherHearing = uuid(901);
const nodeId = uuid(999);
const range = { from: "2026-11-20T13:00:00Z", to: "2026-11-20T15:00:00Z" };
const node = {
    id: nodeId,
    name: "Investigation repeater",
    publicKey: "abcd",
    role: "REPEATER",
    sourceType: "ObservedAdvert",
    hasAcceptedAdvert: true,
    location: { longitude: 24, latitude: 55 },
};
const connection = (nodes, endCursor = null, startCursor = null) => ({
    edges: nodes.map((node) => ({ node })),
    pageInfo: {
        hasNextPage: endCursor !== null,
        endCursor,
        hasPreviousPage: startCursor !== null,
        startCursor,
    },
});

function reception(id) {
    return {
        __typename: "MeshPacketReception",
        id,
        arrivedAt: "2026-11-20T14:00:00Z",
        observer: { id: observerId, name: "Kaunas observer", publicKey: "ca00" },
        region: { code: "KUN" },
        packet: {
            __typename: "MeshPacket",
            id: uuid(1000),
            shortHash: id === selectedId ? "DEEP001" : id === otherHearing ? "DEEP002" : "ROW0001",
            routeType: "FLOOD",
            pathPrefixWidth: "ONE_BYTE",
            pathHops: [],
            payload: {
                __typename: "AdvertPayload",
                type: 4,
                name: "Hilltop",
                role: "REPEATER",
                signatureStatus: "VERIFIED",
            },
        },
        pathAssessment: null,
        broker: null,
        heardAt: null,
        rssi: -90,
        snr: 2,
    };
}

let vite, browser, origin;
before(async () => {
    const previous = process.env.PULSAS_GATEWAY_URL;
    process.env.PULSAS_GATEWAY_URL = gateway;
    try {
        vite = await createServer({
            cacheDir: "../../.tmp/vite-investigation-test",
            server: { port: 0, hmr: false, watch: null },
            logLevel: "silent",
        });
        await vite.listen();
    } finally {
        if (previous === undefined) delete process.env.PULSAS_GATEWAY_URL;
        else process.env.PULSAS_GATEWAY_URL = previous;
    }
    origin = `http://127.0.0.1:${vite.httpServer.address().port}`;
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
});

after(async () => {
    await browser?.close();
    await vite?.close();
});

async function open(t, mockHistory = () => connection([]), catalog = {}) {
    const page = await browser.newPage({
        viewport: { width: 1440, height: 900 },
        reducedMotion: "reduce",
        serviceWorkers: "block",
    });
    t.after(() => page.close());
    page.setDefaultTimeout(5000);
    const requests = [];
    const operations = [];
    await page.routeWebSocket("**/*", (socket) => {
        if (socket.url() !== "ws://127.0.0.1:5100/graphql/ws") return socket.close();
        socket.onMessage((raw) => {
            const message = JSON.parse(raw);
            if (message.type === "connection_init") socket.send('{"type":"connection_ack"}');
            if (message.type === "subscribe") operations.push({ ...message, socket });
            if (message.type === "complete") {
                const operation = operations.find(({ id }) => id === message.id);
                if (operation) operation.completed = true;
            }
        });
        socket.onClose(() => {
            for (const operation of operations) {
                if (operation.socket === socket) operation.completed = true;
            }
        });
    });
    await page.route("**/*", async (route) => {
        const url = new URL(route.request().url());
        if (url.origin !== origin) return route.abort();
        if (url.pathname !== "/graphql") return route.continue();
        const { operationName, variables } = route.request().postDataJSON();
        requests.push({ operationName, variables });
        let data;
        switch (operationName) {
            case "NodeRegistry":
                data = { meshNodes: connection([]) };
                break;
            case "NodeObservers":
                data = { observers: connection([]) };
                break;
            case "NodeActivity":
                data = { meshNodeActivity: null };
                break;
            case "NodeAdvertReceptions":
                data = { meshNodeAdvertReceptions: connection([]) };
                break;
            case "MapNodeDetails":
                assert.equal(variables.id, nodeId);
                data = { meshNodeById: node };
                break;
            case "InitialMapCenter":
                data = { initialMapCenter: null };
                break;
            case "PacketGroupHistory":
                data = { meshPacketGroups: connection(catalog.groups ?? []) };
                break;
            case "PacketGroupHistogram":
                data = { meshPacketGroupHistogram: emptyPacketHistogram };
                break;
            case "PacketReceptionHistogram": {
                const from = variables.filter.arrivedFrom ?? range.from;
                const to = variables.filter.arrivedTo ?? range.to;
                data = {
                    meshPacketReceptionHistogram: {
                        from,
                        to,
                        sampledAt: catalog.sampledAt ?? null,
                        isSnapshot: true,
                        nextRefreshCursor: null,
                        buckets: [{ from, to, packetTypes: [] }],
                    },
                };
                break;
            }
            case "PacketFilterOptions":
                data = {
                    ...(variables.readObservers && {
                        observers: connection(
                            catalog.observers ?? [reception(selectedId).observer],
                        ),
                    }),
                    ...(variables.readRegions && {
                        regions: connection(catalog.regions ?? [{ id: uuid(10), code: "KUN" }]),
                    }),
                };
                break;
            case "PacketHistory": {
                const result = await mockHistory(variables);
                if (!result) return route.abort();
                if (result.errors) return route.fulfill({ json: result });
                data = { meshPacketReceptions: result };
                break;
            }
            case "PacketReceptionOverview":
                data = {
                    meshPacketReceptionById: catalog.detail
                        ? catalog.detail(variables.id)
                        : reception(variables.id),
                };
                break;
            default:
                throw new Error(`Unexpected operation ${operationName}`);
        }
        await route.fulfill({ json: { data } });
    });
    const navigate = async (target) => {
        await page
            .getByRole("navigation", { name: "Main navigation" })
            .getByRole("link", { name: target, exact: true })
            .click();
        await page.getByRole("heading", { name: target, exact: true, level: 1 }).waitFor();
    };
    return {
        page,
        navigate,
        history: () =>
            requests
                .filter(({ operationName }) => operationName === "PacketHistory")
                .map(({ variables }) => variables),
        requestNames: () => requests.map(({ operationName }) => operationName),
        details: () =>
            requests
                .filter(({ operationName }) => operationName === "PacketReceptionOverview")
                .map(({ variables }) => variables.id),
        packetOperations: () =>
            operations.filter(({ payload }) =>
                payload.query.includes("meshPacketReceptionProcessed"),
            ),
        nodeOperations: () =>
            operations.filter(({ payload }) => payload.query.includes("meshNodeChanged")),
    };
}

async function navigateReception(page, id) {
    await page.evaluate(
        (reception) =>
            window.__TSR_ROUTER__.navigate({ search: (current) => ({ ...current, reception }) }),
        id,
    );
}

function url(path, search = {}) {
    if ((path === "packets" || path === "map") && !search.reception)
        search = { packetMode: "receptions", ...search };
    const params = new URLSearchParams(
        Object.entries(search).map(([key, value]) => [
            key,
            Array.isArray(value) ? JSON.stringify(value) : value,
        ]),
    );
    return `${origin}/${path}?${params}`;
}

test("Map filters apply to history and live arrivals and follow the user to Packets", async (t) => {
    const excluded = { ...reception(uuid(870)), region: { code: "VNO" } };
    const matching = reception(uuid(871));
    const { page, history, navigate, packetOperations, requestNames } = await open(
        t,
        ({ filter }) => connection(filter.regionCodes ? [matching] : [excluded, matching]),
    );
    const row = (id) => page.locator(`[data-reception-id="${id}"]`);
    await page.goto(url("map"));
    await row(excluded.id).waitFor();
    assert.ok(!requestNames().includes("PacketFilterOptions"));
    const toggle = page.getByRole("button", { name: "Show filters" });
    const panel = page.locator("#map-active-panel");
    const bounds = await panel.boundingBox();
    await toggle.click();
    const heading = panel.getByRole("heading", { name: "Packet filters" });
    await heading.waitFor();
    assert.deepEqual(await panel.boundingBox(), bounds);
    assert.equal(await page.getByRole("dialog").count(), 0);
    assert.ok(await page.getByRole("button", { name: "Hide filters", expanded: true }).isVisible());
    await panel.getByRole("button", { name: "Region", exact: true }).click();
    await panel.getByRole("checkbox", { name: "KUN" }).click();
    await row(excluded.id).waitFor({ state: "detached" });
    await row(matching.id).waitFor();
    assert.deepEqual(history().at(-1).filter.regionCodes, ["KUN"]);
    await page.keyboard.press("Escape");
    await panel.getByRole("heading", { name: "Visible nodes", level: 2 }).waitFor();
    assert.equal(await toggle.evaluate((button) => button === document.activeElement), true);
    assert.match(await toggle.textContent(), /1/);
    const operation = packetOperations().at(-1);
    const hidden = { ...excluded, id: uuid(872) };
    const visible = { ...matching, id: uuid(873) };
    await page.evaluate((id) => {
        window.excludedArrivalRendered = false;
        const observer = new MutationObserver((changes) => {
            for (const change of changes)
                for (const node of change.addedNodes)
                    if (node.dataset?.receptionId === id) window.excludedArrivalRendered = true;
        });
        observer.observe(document.querySelector("#incoming-packets-body"), {
            subtree: true,
            childList: true,
        });
    }, hidden.id);
    for (const arrival of [hidden, visible])
        operation.socket.send(
            JSON.stringify({
                type: "next",
                id: operation.id,
                payload: { data: { meshPacketReceptionProcessed: arrival } },
            }),
        );
    await row(visible.id).waitFor();
    assert.equal(await row(hidden.id).count(), 0);
    assert.equal(await page.evaluate(() => window.excludedArrivalRendered), false);
    await navigate("Packets");
    await page.getByRole("button", { name: "Region", exact: true }).click();
    assert.ok(await page.getByRole("checkbox", { name: "KUN" }).isChecked());
    await navigate("Map");
    await toggle.click();
    await page.getByRole("button", { name: "Clear filters", exact: true }).click();
    await row(hidden.id).waitFor();
    await row(excluded.id).waitFor();
    assert.ok(!new URL(page.url()).searchParams.has("regionCodes"));
});

test("Packets and Map keep the same pause across Groups and Receptions", async (t) => {
    const group = mapReceptionResponse("PacketGroup", {}).meshPacketGroupById;
    const groups = Array.from({ length: 32 }, (_, i) => ({ ...group, id: uuid(200 + i) }));
    const { page, navigate, packetOperations } = await open(
        t,
        () => connection([reception(uuid(10))]),
        { groups },
    );
    await page.goto(url("packets"));
    const table = page.locator("[data-packet-table-scroll]");
    const toggle = page.getByRole("button", { name: /^Live updates/ });
    const paused = table.locator('[data-feed-status="paused"]');
    await table.locator("[data-reception-id]").first().waitFor();
    await toggle.click();
    const timestamp = await paused.locator("time").getAttribute("datetime");
    const check = async (mode, resumed = false) => {
        await page.getByRole("radio", { name: mode, exact: true }).click();
        const heading = mode === "Groups" ? "First heard" : "Age";
        await table.getByRole("columnheader", { name: heading, exact: true }).waitFor();
        await table.locator("[data-reception-id]").first().waitFor();
        await paused.getByText("Live paused", { exact: true }).waitFor();
        assert.equal(await paused.locator("time").getAttribute("datetime"), timestamp);
        const labels = await table.locator("[data-feed-status] strong").allTextContents();
        assert.deepEqual(labels, resumed ? ["Live resumed", "Live paused"] : ["Live paused"]);
    };
    await check("Receptions");
    await check("Groups");
    await navigate("Map");
    await check("Groups");
    await check("Receptions");
    await toggle.click();
    await check("Groups", true);
    await navigate("Packets");
    await check("Groups", true);
    await check("Receptions", true);
    const { socket, id } = packetOperations().at(-1);
    const arrival = { ...reception(uuid(20)), sharedPayloadId: uuid(199) };
    socket.send(
        JSON.stringify({
            type: "next",
            id,
            payload: { data: { meshPacketReceptionProcessed: arrival } },
        }),
    );
    await table.locator(`[data-reception-id="${arrival.id}"]`).waitFor();
    groups.unshift({
        ...group,
        id: arrival.sharedPayloadId,
        summary: { ...group.summary, firstReceptionId: arrival.id },
    });
    await check("Groups", true);
    assert.equal(await table.locator(`[data-reception-id="${arrival.id}"]`).count(), 0);
    assert.equal(
        await table.locator(`[data-reception-id="${arrival.sharedPayloadId}"]`).count(),
        1,
    );
    assert.equal(
        await table.locator("tbody tr").first().getAttribute("data-reception-id"),
        uuid(199),
    );
});

for (const view of ["packets", "map"]) {
    test(`${view} jumps back to the start and follows new receptions`, async (t) => {
        const history = Array.from({ length: 60 }, (_, i) => reception(uuid(100 + i)));
        const { page, packetOperations } = await open(t, () => connection(history));
        await page.goto(url(view));
        const scroll = page.locator("[data-packet-table-scroll]");
        const jump = page.getByRole("button", { name: "Jump to start" });
        const first = scroll.locator("[data-reception-id]").first();
        await first.waitFor();
        assert.equal(await jump.isVisible(), false);
        await scroll.evaluate((el) => {
            el.scrollTop = 500;
        });
        await jump.waitFor();
        const toggle = page.getByRole("button", { name: /^Live updates/ });
        await toggle.click();
        await toggle.click();
        await jump.press("Enter");
        await jump.waitFor({ state: "hidden" });
        assert.ok(
            await scroll.evaluate((el) => el.scrollTop === 0 && el === document.activeElement),
        );
        await scroll.locator('[data-feed-status="resumed"]').waitFor();
        const { socket, id } = packetOperations().at(-1);
        socket.send(
            JSON.stringify({
                type: "next",
                id,
                payload: { data: { meshPacketReceptionProcessed: reception(uuid(200)) } },
            }),
        );
        await scroll.locator(`[data-reception-id="${uuid(200)}"]`).waitFor();
        assert.equal(await first.getAttribute("data-reception-id"), uuid(200));
        assert.equal(await scroll.evaluate((el) => el.scrollTop), 0);
        assert.equal(await jump.isVisible(), false);
    });

    test(`${view} batches live reception rows without losing arrivals`, async (t) => {
        const { page, packetOperations } = await open(t, () => connection([reception(uuid(10))]), {
            sampledAt: range.from,
        });
        const start = Date.now();
        await page.clock.install({ time: start });
        await page.goto(url(view));
        const rows = page.locator("[data-reception-id]");
        await rows.first().waitFor();
        await page.getByRole("button", { name: "Live updates", exact: true }).waitFor();
        const { socket, id } = packetOperations().at(-1);
        const send = (number) =>
            socket.send(
                JSON.stringify({
                    type: "next",
                    id,
                    payload: { data: { meshPacketReceptionProcessed: reception(uuid(number)) } },
                }),
            );
        send(11);
        await page.locator(`[data-reception-id="${uuid(11)}"]`).waitFor();
        await page.clock.pauseAt(start + 10_000);
        const raw = await page.evaluateHandle(
            async () => (await import("/src/receptions/live-receptions.ts")).liveReceptions,
        );
        const receive = async (number) => {
            send(number);
            await page.waitForFunction(({ raw, id }) => raw.getState().receptions[0].id === id, {
                raw,
                id: uuid(number),
            });
        };
        for (const number of [12, 13, 14]) await receive(number);
        assert.equal(await rows.first().getAttribute("data-reception-id"), uuid(11));
        await page.clock.runFor(250);
        assert.deepEqual(
            await rows.evaluateAll((nodes) => nodes.map((row) => row.dataset.receptionId)),
            [14, 13, 12, 11, 10].map(uuid),
        );
        await receive(15);
        const toggle = page.getByRole("button", { name: /^Live updates/ });
        await toggle.click();
        assert.equal(await rows.first().getAttribute("data-reception-id"), uuid(15));
        const marker = page.locator('[data-feed-status="paused"]');
        assert.ok(await marker.isVisible());
        await receive(16);
        await toggle.click();
        const resumed = page.locator('[data-feed-status="resumed"]');
        assert.ok(await resumed.isVisible());
        assert.ok(await marker.isVisible());
        assert.doesNotMatch(await marker.innerText(), /resumed/i);
        await receive(17);
        await page.clock.runFor(250);
        assert.equal(await rows.first().getAttribute("data-reception-id"), uuid(17));
        assert.equal(await page.locator(`[data-reception-id="${uuid(16)}"]`).count(), 0);
    });
}

test("plain packet search keeps its scope across Packets and Map", async (t) => {
    const alias = "ABCDE12345";
    const matching = reception(selectedId);
    matching.packet.displayAlias = alias;
    const longer = reception(otherHearing);
    longer.packet.displayAlias = `${alias}6`;
    const prefix = alias.slice(0, -1);
    const { page, history, navigate } = await open(t, ({ search }) =>
        connection(search?.term === prefix ? [matching, longer] : search ? [matching] : [longer]),
    );
    await page.goto(url("packets"));
    await page.locator(`[data-reception-id="${otherHearing}"]`).waitFor();
    const input = page.getByRole("searchbox", { name: /^Search packets/ });
    await input.fill(alias.toLowerCase());
    await input.press("Enter");
    await page.locator(`[data-reception-id="${selectedId}"]`).waitFor();
    assert.equal(await page.locator(`[data-reception-id="${otherHearing}"]`).count(), 0);
    assert.deepEqual(history().at(-1).search, { term: alias.toLowerCase() });
    assert.equal(new URL(page.url()).searchParams.get("packetSearch"), alias.toLowerCase());
    await navigate("Map");
    assert.equal(new URL(page.url()).searchParams.get("packetSearch"), alias.toLowerCase());
    await navigate("Packets");
    await input.fill(prefix);
    const request = page.waitForResponse(
        (response) =>
            response.url().endsWith("/graphql") &&
            response.request().postDataJSON().variables?.search?.term === prefix,
    );
    await input.press("Enter");
    await request;
    await page.locator(`[data-reception-id="${otherHearing}"]`).waitFor();
    assert.deepEqual(history().at(-1).search, { term: prefix });
});

async function nextPage(page) {
    await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
        scroller.scrollTop = scroller.scrollHeight;
    });
}

for (const clearFirst of [false, true]) {
    test(`packet search resubmission replaces revoked results${clearFirst ? " after clearing" : " at the same URL"}`, async (t) => {
        const term = "synthetic chat";
        const stale = Array.from({ length: 32 }, (_, index) => reception(uuid(2000 + index)));
        const fresh = Array.from({ length: 32 }, (_, index) => reception(uuid(3000 + index)));
        let revoked = false;
        let release;
        const held = new Promise((resolve) => (release = resolve));
        t.after(release);
        const { page, history, navigate } = await open(t, async ({ search, after }) => {
            if (!search) return connection([]);
            if (!revoked) return connection(stale, "old-lookahead");
            if (!after) {
                await held;
                return connection(fresh, "fresh-lookahead");
            }
            assert.equal(after, "fresh-lookahead");
            return connection([reception(otherHearing)]);
        });
        await page.goto(url("packets", { packetSearch: term, ...range }));
        const staleRow = page.locator(`[data-reception-id="${stale[0].id}"]`);
        await staleRow.waitFor();
        const input = page.getByRole("searchbox", { name: /^Search packets/ });
        const first = history().find(({ search }) => search?.term === term);
        revoked = true;
        if (clearFirst) {
            await page.getByRole("button", { name: "Clear packet search" }).click();
            await page.waitForURL((value) => !value.searchParams.has("packetSearch"));
            await input.fill(term);
        }
        const nextRequest = page.waitForRequest((request) => {
            const body = request.postDataJSON();
            return body?.operationName === "PacketHistory" && body.variables.search?.term === term;
        });
        await input.press("Enter");
        await staleRow.waitFor({ state: "detached", timeout: 2000 });
        const { variables } = (await nextRequest).postDataJSON();
        assert.equal(variables.after, null);
        assert.deepEqual(variables.filter, first.filter);
        assert.equal(await page.locator("[data-reception-id]").count(), 0);
        release();
        await page.locator(`[data-reception-id="${fresh[0].id}"]`).waitFor();
        const continuation = waitForNext(page, "fresh-lookahead");
        await nextPage(page);
        await continuation;
        await page.locator(`[data-reception-id="${otherHearing}"]`).waitFor();
        assert.ok(!history().some(({ after }) => after === "old-lookahead"));
        const reads = history().length;
        await navigate("Map");
        await navigate("Packets");
        await count(page, 33);
        assert.equal(history().length, reads);
    });
}

test("numeric key prefixes keep their spelling through submission and URL reload", async (t) => {
    const { page, history } = await open(t, ({ search }) =>
        connection(search ? [reception(selectedId)] : []),
    );
    await page.goto(url("packets"));
    const input = page.getByRole("searchbox", { name: /^Search packets/ });
    for (const term of ["00", "0012", "123456", "12"]) {
        await input.fill(term);
        await input.press("Enter");
        await page.waitForURL((value) => !!value.searchParams.get("packetSearch")?.includes(term));
        await page.locator(`[data-reception-id="${selectedId}"]`).waitFor();
        assert.equal(history().at(-1).search.term, term);
    }
    await page.goto(url("packets", { packetSearch: "123456" }));
    await page.locator(`[data-reception-id="${selectedId}"]`).waitFor();
    assert.equal(history().at(-1).search.term, "123456");
});

function count(page, value) {
    return page
        .locator(".packets-results-count")
        .filter({ hasText: new RegExp(`^${value} receptions loaded$`) })
        .waitFor();
}

const waitForNext = (page, after) =>
    page.waitForRequest((request) => {
        const body = request.postDataJSON();
        return body?.operationName === "PacketHistory" && body.variables.after === after;
    });

function deferred() {
    let resolve;
    const promise = new Promise((done) => {
        resolve = done;
    });
    return { promise, resolve };
}

test("Map and Packets share compact columns and only Summary grows", async (t) => {
    const base = mapReceptionResponse("PacketGroup", {}).meshPacketGroupById;
    const counts = {
        ...base.summary,
        routeTypes: ["TRANSPORT_DIRECT"],
        receptionCount: 99,
        observerCount: 98,
        pathCount: 97,
    };
    const scopes = ["#kun", "#long"];
    const groups = scopes.map((scopeName, index) => ({
        ...base,
        id: uuid(200 + index),
        scopeName,
        summary: counts,
        full: index ? { ...counts, pathCount: 99 } : counts,
    }));
    const rows = scopes.map((scopeName, index) => {
        const row = reception(uuid(300 + index));
        return { ...row, packet: { ...row.packet, routeType: "TRANSPORT_DIRECT", scopeName } };
    });
    const { page } = await open(t, () => connection(rows), { groups });
    const table = page.locator("[data-packet-table-scroll] table");
    const widths = () =>
        table
            .getByRole("columnheader")
            .evaluateAll((cells) =>
                Object.fromEntries(
                    cells.map((cell) => [cell.textContent, cell.getBoundingClientRect().width]),
                ),
            );
    let standard;
    for (const packetMode of ["groups", "receptions"]) {
        for (const route of ["map", "packets"]) {
            await page.setViewportSize({ width: 1440, height: 900 });
            await page.goto(url(route, { packetMode }));
            const time = packetMode === "groups" ? "First heard" : "Age";
            await table.getByRole("columnheader", { name: time, exact: true }).waitFor();
            await table.getByText("#kun", { exact: true }).waitFor();
            await page.evaluate(() => document.fonts.ready.then(() => true));
            for (const name of scopes) {
                const scope = table.getByText(name, { exact: true });
                const measured = await scope.evaluate((el) => ({
                    truncated: el.scrollWidth > el.clientWidth,
                    overflow: getComputedStyle(el).textOverflow,
                    title: el.title,
                    rowHeight: el.closest("tr").getBoundingClientRect().height,
                    contained:
                        el.getBoundingClientRect().right <=
                        el.closest("td").getBoundingClientRect().right,
                }));
                assert.deepEqual(measured, {
                    truncated: name !== "#kun",
                    overflow: "ellipsis",
                    title: name,
                    rowHeight: 40,
                    contained: true,
                });
            }
            if (packetMode === "groups") {
                for (const value of ["98", "97", "97/99"]) {
                    const count = table.getByRole("cell", { name: value, exact: true }).first();
                    assert.ok(
                        await count
                            .locator(":scope > span")
                            .evaluate((el) => el.scrollWidth <= el.clientWidth),
                        value,
                    );
                }
            } else {
                for (const name of ["Region", "Age"]) {
                    const header = table.getByRole("columnheader", { name, exact: true });
                    assert.ok(
                        await header.evaluate((cell) => {
                            const row = cell
                                .closest("table")
                                .querySelector("tr[data-reception-id]");
                            return [cell, row.cells[cell.cellIndex]].every(
                                (el) => getComputedStyle(el).textAlign === "center",
                            );
                        }),
                        `${route} ${name} header and value are centered`,
                    );
                }
            }
            const before = await widths();
            const shared = [before.Code, before.Type, before.Transport, before[time]];
            standard ??= shared;
            assert.deepEqual(shared, standard, `${route} ${packetMode}`);
            await page.setViewportSize({ width: 1680, height: 900 });
            const after = await widths();
            assert.ok(after.Summary > before.Summary);
            assert.deepEqual(after, { ...before, Summary: after.Summary });
        }
    }
});

test("the Packets Age column fits yesterday with both side panels open", async (t) => {
    const older = { ...reception(otherHearing), arrivedAt: "2023-01-01T14:00:00Z" };
    const { page } = await open(t, () => connection([reception(selectedId), older]));
    await page.setViewportSize({ width: 1080, height: 900 });
    await page.clock.setFixedTime(new Date("2026-11-21T14:00:00Z"));
    await page.goto(url("packets", { reception: selectedId }));
    await page.getByRole("separator", { name: "Resize packet filters" }).waitFor();
    await page.getByRole("separator", { name: "Resize reception details" }).waitFor();
    const list = page.locator("[data-packet-table-scroll]");
    const age = list.locator(`[data-reception-id="${selectedId}"] time`);
    await age.waitFor();
    await page.evaluate(() => document.fonts.ready.then(() => true));
    const measured = await age.evaluate((element) => {
        const cell = element.closest("td");
        const text = document.createRange();
        text.selectNode(element.firstChild);
        return {
            label: element.firstChild.textContent,
            fits:
                text.getBoundingClientRect().right <=
                cell.getBoundingClientRect().right -
                    parseFloat(getComputedStyle(cell).paddingRight) +
                    1,
        };
    });
    assert.deepEqual(measured, { label: "yesterday", fits: true });
    assert.equal(await list.evaluate((element) => element.scrollWidth - element.clientWidth), 0);
    assert.ok(await list.locator(`[data-reception-id="${older.id}"] time`).getAttribute("title"));
});

test("ten-character packet codes still fit after repeated visits to Nodes", async (t) => {
    const group = {
        ...mapReceptionResponse("PacketGroup", {}).meshPacketGroupById,
        displayAlias: "G-7K3M9X2W",
    };
    const hearing = reception(selectedId);
    hearing.packet.displayAlias = "8WX2N7KM4P";
    const { page, navigate } = await open(t, () => connection([hearing]), { groups: [group] });
    await page.goto(url("packets", { packetMode: "groups" }));
    for (let visit = 0; visit < 3; visit++) {
        if (visit) {
            await navigate("Nodes");
            await navigate("Packets");
        }
        for (const [mode, code] of [
            ["Groups", group.displayAlias],
            ["Receptions", hearing.packet.displayAlias],
        ]) {
            await page.getByRole("radio", { name: mode, exact: true }).click();
            const value = page.locator(`tr .packet-reception-code[title="${code}"]`);
            await value.waitFor();
            assert.ok(
                await value.evaluate((el) => el.scrollWidth <= el.clientWidth),
                `${mode} visit ${visit + 1}: ${code} should fit`,
            );
        }
    }
});

test("packet selection keeps its fill on hover and focus after visiting Nodes", async (t) => {
    const { page, navigate } = await open(t, () =>
        connection([reception(selectedId), reception(otherHearing)]),
    );
    await page.emulateMedia({ colorScheme: "dark" });
    await page.goto(url("packets"));
    const rows = page.locator("tr[data-reception-id]");
    const fills = (row) =>
        row.evaluate((el) =>
            Array.from(el.cells, (cell) => getComputedStyle(cell).backgroundColor),
        );
    await rows.first().click();
    await rows.first().and(page.locator("[data-selected]")).waitFor();
    const selected = await fills(rows.first());
    assert.notEqual(selected[0], (await fills(rows.last()))[0]);

    await navigate("Nodes");
    await navigate("Packets");
    await page.getByRole("radio", { name: "Receptions", exact: true }).click();
    await rows.first().click();
    await rows.first().and(page.locator("[data-selected]")).waitFor();
    assert.deepEqual(await fills(rows.first()), selected);
    await rows.first().press("ArrowDown");
    await rows.last().and(page.locator("[data-selected]:focus-visible")).waitFor();
    assert.deepEqual(await fills(rows.last()), selected);
    await page.getByRole("button", { name: "Previous", exact: true }).focus();
    await rows.last().hover();
    assert.deepEqual(await fills(rows.last()), selected);
});

test("Advert role labels fit without tinting the Summary cell at desktop split widths", async (t) => {
    const roles = ["ROOM_SERVER", "REPEATER", "CLIENT"];
    const samples = roles.map((role, index) => {
        const row = reception(uuid(20 + index));
        row.packet.payload.role = role;
        row.packet.payload.name = ["Hilltop", "LongAdvertisedRepeaterName", null][index];
        return row;
    });
    const { page } = await open(t, () => connection(samples));
    await page.goto(url("packets"));
    const list = page.locator("[data-packet-table-scroll]");
    await list.locator(`[data-reception-id="${samples[0].id}"]`).press("Enter");
    const left = page.getByRole("separator", { name: "Resize packet filters" });
    const right = page.getByRole("separator", { name: "Resize reception details" });
    await right.waitFor();
    await left.press("End");
    await right.press("Home");
    await page.mouse.move(0, 0);
    await page.evaluate(() => document.fonts.ready.then(() => true));

    const snapshots = [];
    for (const viewport of [1440, 1024]) {
        await page.emulateMedia({ colorScheme: viewport === 1440 ? "light" : "dark" });
        await page.setViewportSize({ width: viewport, height: 900 });
        if (viewport === 1024) {
            await page.waitForFunction(() => {
                const list = document.querySelector("[data-packet-table-scroll]");
                return Math.abs(list.getBoundingClientRect().width - 544) <= 1;
            });
        }
        const measure = await list.evaluate((scroller) => {
            const bounds = (el) => el.getBoundingClientRect();
            return {
                listWidth: bounds(scroller).width,
                overflow: scroller.scrollWidth - scroller.clientWidth,
                rows: [...scroller.querySelectorAll("tr[data-reception-id]")].map((row) => {
                    const badge = row.querySelector(".ks-role-badge");
                    const wrapper = row.querySelector(".packet-reception-summary");
                    const name = row.querySelector(".packet-advert-name");
                    const label = badge.querySelector(":scope > span");
                    const text = document.createRange();
                    text.selectNodeContents(label);
                    const wrapperBox = bounds(wrapper);
                    const badgeBox = bounds(badge);
                    const textFits = [...text.getClientRects()].every(
                        (rect) =>
                            rect.left >= Math.max(wrapperBox.left, badgeBox.left) - 0.5 &&
                            rect.right <= Math.min(wrapperBox.right, badgeBox.right) + 0.5 &&
                            rect.top >= badgeBox.top - 0.5 &&
                            rect.bottom <= badgeBox.bottom + 0.5,
                    );
                    const fill = (el) => getComputedStyle(el).backgroundColor;
                    return {
                        label: label.textContent,
                        summaryWidth: wrapperBox.width,
                        textWidth: text.getBoundingClientRect().width,
                        textFits,
                        glyphVisible:
                            getComputedStyle(badge.querySelector("svg")).display !== "none",
                        name: name?.textContent ?? null,
                        nameWidth: name ? bounds(name).width : 0,
                        title: wrapper.title,
                        height: bounds(row).height,
                        summaryFill: fill(badge.closest("td")),
                        neighbourFill: fill(row.lastElementChild),
                        badgeFill: fill(badge),
                        badgeBorder: getComputedStyle(badge).borderTopWidth,
                        typeFill: fill(row.querySelector(".packet-reception-type")),
                    };
                }),
            };
        });
        snapshots.push({ viewport, ...measure });
    }
    const diagnostics = JSON.stringify(snapshots);
    t.diagnostic(diagnostics);
    for (const { viewport, rows, overflow } of snapshots) {
        assert.deepEqual(
            rows.map(({ label }) => label),
            ["Room server", "Repeater", "Client"],
        );
        assert.equal(overflow, 0, diagnostics);
        assert.ok(
            rows.every(({ height }) => height === 40),
            diagnostics,
        );
        assert.ok(
            rows.every(({ textFits }) => textFits),
            diagnostics,
        );
        assert.ok(
            rows.every(({ glyphVisible }) => glyphVisible === (viewport === 1440)),
            diagnostics,
        );
        assert.ok(
            rows.every(({ badgeBorder }) => badgeBorder === "0px"),
            diagnostics,
        );
        assert.deepEqual(
            rows.map(({ name }) => name),
            ["Hilltop", "LongAdvertisedRepeaterName", null],
        );
        assert.deepEqual(
            rows.map(({ title }) => title),
            ["Hilltop · Room server", "LongAdvertisedRepeaterName · Repeater", "Client"],
        );
        assert.ok(rows[0].nameWidth >= 30 && rows[1].nameWidth >= 60, diagnostics);
        assert.ok(
            rows.every(({ summaryFill, neighbourFill }) => summaryFill === neighbourFill),
            diagnostics,
        );
        assert.ok(
            rows.every(
                ({ summaryFill, badgeFill, typeFill }) =>
                    summaryFill !== badgeFill && summaryFill !== typeFill,
            ),
            diagnostics,
        );
    }
});

for (const mobile of [false, true]) {
    test(`anchored ${mobile ? "cards" : "table"} preload one newer page and retain the visible row and focus`, async (t) => {
        const ids = (start, length) => Array.from({ length }, (_, index) => uuid(start - index));
        const afterAnchor = ids(4999, 31);
        const anchorId = uuid(5000);
        const newer = ids(5005, 5);
        const newest = ids(5008, 3);
        const oldest = ids(4968, 2);
        const documentTime = "2026-11-20T14:00:00.000Z";
        const entryTime = "2026-11-20T14:02:00.000Z";
        const arrival = mobile ? "2099-01-01T00:00:00.123456Z" : "2026-11-20T13:59:00Z";
        const detail = (id) => ({
            ...reception(id),
            arrivedAt: !mobile && id > anchorId ? "2026-11-20T14:01:00Z" : arrival,
        });
        const normal = deferred();
        const preload = deferred();
        const nextPageAbove = deferred();
        const { page, history, packetOperations } = await open(
            t,
            async ({ filter, aroundReceptionId, before, after }) => {
                if (aroundReceptionId) {
                    assert.equal(aroundReceptionId, anchorId);
                    return connection([anchorId, ...afterAnchor].map(detail), "older", "newer");
                }
                if (before === "newer") {
                    await preload.promise;
                    return connection(
                        newer
                            .map(detail)
                            .filter(
                                (row) => Date.parse(row.arrivedAt) < Date.parse(filter.arrivedTo),
                            ),
                        null,
                        "more-newer",
                    );
                }
                if (before === "more-newer") {
                    await nextPageAbove.promise;
                    return connection(newest.map(detail));
                }
                if (after) return connection(oldest.map(detail));
                if (!mobile) await normal.promise;
                return connection([reception(uuid(10))]);
            },
            { detail },
        );
        if (mobile) await page.setViewportSize({ width: 390, height: 844 });
        await page.clock.setFixedTime(new Date(documentTime));
        const normalRequest = waitForNext(page, null);
        await page.goto(url("packets", { reception: anchorId }));
        await normalRequest;
        await page.clock.setFixedTime(new Date(entryTime));
        normal.resolve();
        const list = page.locator(
            mobile ? "[data-packet-cards-scroll]" : "[data-packet-table-scroll]",
        );
        const listRows = list.locator("[data-reception-id]");
        const anchor = list.locator(`[data-reception-id="${anchorId}"]`);
        await anchor.waitFor();
        const loadingNewer = page.getByText("Loading newer receptions…", { exact: true });
        await loadingNewer.waitFor({ state: "attached" });
        if (mobile) {
            const drawer = page.getByRole("dialog", { name: /Reception details/i });
            await drawer.getByRole("button", { name: "Hide details" }).click();
            await drawer.waitFor({ state: "hidden" });
        }
        assert.equal(await listRows.first().getAttribute("data-reception-id"), anchorId);
        assert.equal(await list.evaluate((root) => root.scrollTop), 0);
        assert.deepEqual(
            history()
                .filter(({ before }) => before)
                .map(({ before }) => before),
            ["newer"],
        );
        assert.equal(
            await anchor.getAttribute(mobile ? "aria-current" : "data-selected"),
            mobile ? "true" : "",
        );
        const operation = packetOperations()[0];
        const first = history().find(({ aroundReceptionId }) => aroundReceptionId);
        assert.equal(history()[0].filter.arrivedTo, documentTime);
        if (mobile) assert.ok(first.filter.arrivedTo > arrival);
        else assert.equal(first.filter.arrivedTo, entryTime);
        assert.equal(new URL(page.url()).searchParams.has("to"), false);
        await page.clock.setFixedTime(new Date("2026-11-20T14:03:00.000Z"));

        await anchor.focus();
        const top = await anchor.evaluate((row) => row.getBoundingClientRect().top);
        const swipeUpTowardNewer = async () => {
            await list.evaluate((root) => {
                for (const [type, clientY] of [
                    ["touchstart", 100],
                    ["touchmove", 135],
                ]) {
                    root.dispatchEvent(
                        new TouchEvent(type, {
                            bubbles: true,
                            touches: [new Touch({ identifier: 1, target: root, clientY })],
                        }),
                    );
                }
            });
        };
        if (mobile) await swipeUpTowardNewer();
        else await anchor.press("ArrowUp");
        preload.resolve();
        await count(page, 37);
        assert.equal(await anchor.evaluate((row) => row === document.activeElement), true);
        assert.ok(
            Math.abs((await anchor.evaluate((row) => row.getBoundingClientRect().top)) - top) < 1,
        );
        assert.equal(new URL(page.url()).searchParams.get("reception"), anchorId);
        assert.equal(
            await anchor.getAttribute(mobile ? "aria-current" : "data-selected"),
            mobile ? "true" : "",
        );
        assert.ok(await list.evaluate((root) => root.scrollTop > 0));
        assert.equal(history().filter(({ before }) => before).length, 1);
        const previous = history().find(({ before }) => before);
        assert.deepEqual(
            {
                first: previous.first,
                last: previous.last,
                before: previous.before,
                anchor: previous.aroundReceptionId,
            },
            { first: null, last: 32, before: "newer", anchor: undefined },
        );
        assert.deepEqual(previous.filter, first.filter);

        await list.evaluate((root) => {
            root.scrollTop += 1;
            return new Promise((resolve) =>
                requestAnimationFrame(() => requestAnimationFrame(resolve)),
            );
        });
        assert.equal(history().filter(({ before }) => before).length, 1);
        const nextNewerRequest = page.waitForRequest(
            (request) => request.postDataJSON()?.variables?.before === "more-newer",
        );
        await list.evaluate((root) => {
            root.scrollTop = 120;
        });
        await nextNewerRequest;
        assert.equal(await list.evaluate((root) => root.scrollTop), 120);
        nextPageAbove.resolve();
        await count(page, 40);
        const nextNewer = history().filter(({ before }) => before)[1];
        assert.equal(nextNewer.before, "more-newer");
        assert.equal(nextNewer.last, 32);
        assert.deepEqual(nextNewer.filter, first.filter);

        await list.evaluate((root) => {
            root.scrollTop = root.scrollHeight;
        });
        await count(page, 42);
        const older = history().find(({ after }) => after);
        assert.equal(older.after, "older");
        assert.equal(older.aroundReceptionId, undefined);
        assert.deepEqual(older.filter, first.filter);
        if (mobile) {
            assert.deepEqual(
                await listRows.evaluateAll((rows) => rows.map((row) => row.dataset.receptionId)),
                [...newest, ...newer, anchorId, ...afterAnchor, ...oldest],
            );
        }
        assert.deepEqual(packetOperations(), [operation]);
        assert.equal(operation.completed, undefined);
        const live = reception(uuid(7000));
        operation.socket.send(
            JSON.stringify({
                type: "next",
                id: operation.id,
                payload: { data: { meshPacketReceptionProcessed: live } },
            }),
        );
        await page.waitForFunction(async (id) => {
            const { liveReceptions } = await import("/src/receptions/live-receptions.ts");
            return liveReceptions.getState().receptions.some((row) => row.id === id);
        }, live.id);
        await list.evaluate((root) => {
            root.scrollTop = 0;
        });
        await list.locator(`[data-reception-id="${newest[0]}"]`).waitFor();
        assert.equal(await listRows.first().getAttribute("data-reception-id"), newest[0]);
        if (!mobile) {
            await page.getByRole("button", { name: "Previous", exact: true }).click();
            await page.waitForURL((value) => value.searchParams.get("reception") === newer.at(-1));
            assert.equal(history().filter(({ aroundReceptionId }) => aroundReceptionId).length, 1);
        }
        const selected = new URL(page.url()).searchParams.get("reception");
        await page.getByRole("button", { name: "Jump to start" }).click();
        await list.locator(`[data-reception-id="${live.id}"]`).waitFor();
        assert.equal(await listRows.first().getAttribute("data-reception-id"), live.id);
        assert.equal(new URL(page.url()).searchParams.get("reception"), selected);
        assert.deepEqual(packetOperations(), [operation]);
    });
}

test("scoped anchor misses retain details, unavailable stays unavailable, and a failure can be retried", async (t) => {
    let attempts = 0;
    const { page } = await open(
        t,
        ({ aroundReceptionId }) => {
            if (aroundReceptionId === selectedId && ++attempts === 1)
                return { errors: [{ message: "Temporary failure" }] };
            return connection([reception(uuid(30))]);
        },
        { detail: (id) => (id === selectedId ? reception(id) : null) },
    );
    await page.goto(url("packets", { ...range, reception: selectedId, regionCodes: ["VNO"] }));
    await page.getByText("Reception history could not be loaded.").waitFor();
    assert.equal(await page.getByText("Not in the loaded receptions", { exact: true }).count(), 0);
    await page.getByRole("button", { name: "Retry", exact: true }).click();
    const inspector = page.getByRole("region", { name: "Reception details", exact: true });
    await inspector.getByText("Not in the loaded receptions", { exact: true }).waitFor();
    assert.equal(new URL(page.url()).searchParams.get("reception"), selectedId);
    await page.goto(url("packets", { reception: otherHearing }));
    await inspector.getByText("Reception unavailable", { exact: true }).waitFor();
    assert.equal(
        await inspector.getByText("Not in the loaded receptions", { exact: true }).count(),
        0,
    );
    await inspector.getByRole("button", { name: "Clear selection" }).click();
    await page.waitForURL((url) => !url.searchParams.has("reception"));
    await inspector.waitFor({ state: "hidden" });
});

test("a scoped miss keeps the ordinary list, its live feed, and its continuation", async (t) => {
    const stored = Array.from({ length: 32 }, (_, index) => reception(uuid(20 + index)));
    const more = reception(uuid(60));
    const eligible = reception(uuid(70));
    const excluded = { ...reception(uuid(71)), region: { code: "VNO" } };
    const privateFallback = reception(uuid(80));
    const miss = deferred();
    const { page, history, packetOperations } = await open(
        t,
        async ({ aroundReceptionId, after }) => {
            if (aroundReceptionId) {
                await miss.promise;
                return connection([privateFallback]);
            }
            return after === "ordinary" ? connection([more]) : connection(stored, "ordinary");
        },
        { detail: (id) => ({ ...reception(id), region: { code: "VNO" } }) },
    );
    const anchorRequest = page.waitForRequest(
        (request) => request.postDataJSON()?.variables?.aroundReceptionId === selectedId,
    );
    await page.goto(url("packets", { reception: selectedId, regionCodes: ["KUN"] }));
    await anchorRequest;
    const list = page.locator("[data-packet-table-scroll]");
    const row = list.locator(`[data-reception-id="${stored[8].id}"]`);
    await row.waitFor();
    const operation = packetOperations()[0];
    for (const node of [eligible, excluded]) {
        operation.socket.send(
            JSON.stringify({
                type: "next",
                id: operation.id,
                payload: { data: { meshPacketReceptionProcessed: node } },
            }),
        );
    }
    await count(page, 33);
    await list.locator('[data-feed-status="live"]').waitFor();
    await list.evaluate((root) => {
        root.scrollTop = 160;
    });
    await row.focus();
    const offset = await row.evaluate((element) => element.getBoundingClientRect().top);
    miss.resolve();
    const inspector = page.getByRole("region", { name: "Reception details", exact: true });
    await inspector.getByText("Not in the loaded receptions", { exact: true }).waitFor();
    assert.equal(await row.evaluate((element) => element === document.activeElement), true);
    assert.equal(await row.evaluate((element) => element.getBoundingClientRect().top), offset);
    assert.equal(await list.locator(`[data-reception-id="${privateFallback.id}"]`).count(), 0);
    await nextPage(page);
    await count(page, 34);
    assert.deepEqual(
        history().map(({ after }) => after),
        [null, undefined, "ordinary"],
    );
    assert.deepEqual(history()[2].filter, history()[0].filter);
    assert.deepEqual(packetOperations(), [operation]);
    assert.equal(operation.completed, undefined);
    assert.ok(history().every(({ before }) => !before));
});

test("empty anchored continuations exhaust both ends without asking for Retry", async (t) => {
    const stored = [selectedId, ...Array.from({ length: 31 }, (_, index) => uuid(100 + index))];
    const exhausted = deferred();
    const { page, history } = await open(t, async ({ aroundReceptionId, before }) => {
        if (aroundReceptionId) return connection(stored.map(reception), "older", "newer");
        if (before) await exhausted.promise;
        return connection([]);
    });
    await page.goto(url("packets", { ...range, reception: selectedId }));
    const anchor = page.locator(`[data-reception-id="${selectedId}"][data-selected]`);
    await anchor.waitFor();
    const anchors = history().filter(({ aroundReceptionId }) => aroundReceptionId);
    assert.deepEqual(
        anchors.map(({ aroundReceptionId }) => aroundReceptionId),
        [selectedId],
    );
    assert.ok(history().every(({ after }) => !after));
    const lastOrdinary = history().findLast(({ aroundReceptionId }) => !aroundReceptionId);
    assert.deepEqual(anchors[0].filter, lastOrdinary.filter);
    const loadingNewer = page.getByText("Loading newer receptions…", { exact: true });
    await loadingNewer.waitFor({ state: "attached" });
    await anchor.press("ArrowUp");
    exhausted.resolve();
    await loadingNewer.waitFor({ state: "detached" });
    await anchor.press("ArrowUp");
    await nextPage(page);
    await page.getByText("End of available history.", { exact: true }).waitFor();
    await count(page, 32);
    assert.equal(await page.getByRole("button", { name: "Retry", exact: true }).count(), 0);
    assert.equal(history().filter(({ before }) => before).length, 1);
    assert.equal(history().filter(({ after }) => after).length, 1);
});

test("a failed preload keeps the anchor usable and Retry repeats only the failed page", async (t) => {
    const fail = deferred();
    const { page, history } = await open(t, async ({ aroundReceptionId, before }) => {
        if (before === "newer") {
            if (history().filter(({ before }) => before).length === 1) {
                await fail.promise;
                return { errors: [{ message: "Temporary newer page failure" }] };
            }
            return connection([reception(otherHearing)], null, "more-newer");
        }
        if (aroundReceptionId) return connection([reception(selectedId)], null, "newer");
        return connection([]);
    });
    await page.goto(url("packets", { ...range, reception: selectedId }));
    const anchor = page.locator(`[data-reception-id="${selectedId}"][data-selected]`);
    await anchor.waitFor();
    await page
        .getByText("Loading newer receptions…", { exact: true })
        .waitFor({ state: "attached" });
    await anchor.focus();
    fail.resolve();
    await page.getByText("Reception history could not be loaded.").waitFor();
    assert.equal(await anchor.evaluate((row) => row === document.activeElement), true);
    assert.equal(await page.getByText("Not in the loaded receptions", { exact: true }).count(), 0);
    assert.equal(history().filter(({ before }) => before).length, 1);
    await page.getByRole("button", { name: "Retry", exact: true }).click();
    await count(page, 2);
    assert.equal(await anchor.count(), 1);
    assert.equal(history().filter(({ aroundReceptionId }) => aroundReceptionId).length, 1);
    const requests = history().filter(({ before }) => before);
    assert.equal(requests.length, 2);
    assert.deepEqual(requests[0], requests[1]);
});

test(
    "Map continues Packets history, receives live rows, and returns an off-list selection without restarting",
    { timeout: 35_000 },
    async (t) => {
        const pages = Array.from({ length: 3 }, (_, page) =>
            Array.from({ length: 32 }, (_, i) => reception(uuid(10 + page * 32 + i))),
        );
        const { page, navigate, history, details, requestNames, packetOperations, nodeOperations } =
            await open(t, ({ after, aroundReceptionId }) =>
                aroundReceptionId === otherHearing
                    ? connection([reception(otherHearing)])
                    : after === "second"
                      ? connection(pages[2])
                      : after === "first"
                        ? connection(pages[1], "second")
                        : connection(pages[0], "first"),
            );
        await page.goto(
            url("packets", {
                observerIds: [otherObserver.toUpperCase(), observerId, observerId],
                packetTypes: ["TRACE", "ADVERT", "ADVERT"],
                regionCodes: ["kun", "KUN"],
            }),
        );
        await count(page, 32);
        const expected = new URLSearchParams(new URL(page.url()).search);
        assert.deepEqual(JSON.parse(expected.get("observerIds")), [observerId, otherObserver]);
        assert.deepEqual(JSON.parse(expected.get("packetTypes")), ["ADVERT", "TRACE"]);
        assert.deepEqual(JSON.parse(expected.get("regionCodes")), ["KUN", "kun"]);
        assert.equal(expected.has("asOf"), false);
        await nextPage(page);
        await count(page, 64);
        assert.equal(packetOperations().length, 1);
        const operation = packetOperations()[0];
        const catalogs = requestNames().filter((name) => name === "PacketFilterOptions").length;
        await navigate("Map");
        assert.deepEqual(new URL(page.url()).searchParams, expected);
        const dock = page.locator("[data-packet-table-scroll]");
        await dock.locator(`[data-reception-id="${pages[0][0].id}"]`).waitFor();
        const continued = waitForNext(page, "second");
        await nextPage(page);
        await continued;
        await page.waitForFunction(
            () =>
                document
                    .querySelector("[data-packet-table-scroll] table")
                    ?.getAttribute("aria-rowcount") === "97",
        );
        await nextPage(page);
        await dock.locator(`[data-reception-id="${pages[2].at(-1).id}"]`).waitFor();
        assert.equal(
            requestNames().filter((name) => name === "PacketFilterOptions").length,
            catalogs,
        );
        assert.equal(await page.getByText(/fixture/i).count(), 0);

        const live = reception(uuid(800));
        live.packet.payload = { __typename: "TracePayload", type: 9, tag: 0 };
        const excluded = { ...reception(uuid(801)), region: { code: "VNO" } };
        for (const reception of [live, excluded])
            operation.socket.send(
                JSON.stringify({
                    type: "next",
                    id: operation.id,
                    payload: { data: { meshPacketReceptionProcessed: reception } },
                }),
            );
        await dock.evaluate((scroller) => {
            scroller.scrollTop = 0;
        });
        await dock
            .locator(`[data-reception-id="${live.id}"]`)
            .getByText("Tag 0", { exact: true })
            .waitFor();
        await page.waitForFunction(async (id) => {
            const { liveReceptions } = await import("/src/receptions/live-receptions.ts");
            return liveReceptions.getState().receptions.some((row) => row.id === id);
        }, excluded.id);
        await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(resolve)));
        assert.equal(await dock.getByRole("table").getAttribute("aria-rowcount"), "99");

        const first = dock.locator(`[data-reception-id="${pages[0][0].id}"]`);
        const roleBadge = first.locator(".ks-role-badge");
        assert.equal(await roleBadge.textContent(), "Repeater");
        assert.equal(await roleBadge.locator(".ks-badge-modifiers").count(), 0);
        await first.click();
        await page.waitForURL((url) => url.searchParams.get("reception") === pages[0][0].id);
        await first.and(page.locator("[data-selected]")).waitFor();
        await first.press("ArrowDown");
        await page.waitForURL((url) => url.searchParams.get("reception") === pages[0][1].id);
        await page.goBack();
        await page.waitForURL((url) => !url.searchParams.has("reception"));
        await page.goForward();
        await page.waitForURL((url) => url.searchParams.get("reception") === pages[0][1].id);

        const panel = page.getByRole("region", { name: "What's active", exact: true });
        await navigateReception(page, otherHearing);
        await panel.locator(`[data-overview-reception="${otherHearing}"]`).waitFor();
        assert.ok(details().includes(otherHearing));
        assert.equal(new URL(page.url()).searchParams.get("reception"), otherHearing);
        assert.equal(await dock.locator("[data-selected]").count(), 0);
        assert.equal(
            await page.getByRole("region", { name: "Reception details", exact: true }).count(),
            0,
        );
        await page.getByRole("button", { name: "Hide nodes", exact: true }).click();
        assert.equal(new URL(page.url()).searchParams.get("reception"), otherHearing);
        await page.getByRole("button", { name: "Show nodes", exact: true }).click();
        await panel.locator(`[data-overview-reception="${otherHearing}"]`).waitFor();

        const selectedSearch = new URLSearchParams(new URL(page.url()).search);
        await page.goBack();
        await page.waitForURL((url) => url.searchParams.get("reception") === pages[0][1].id);
        await page.goForward();
        await panel.locator(`[data-overview-reception="${otherHearing}"]`).waitFor();
        await navigate("Packets");
        await dock.locator(`[data-reception-id="${otherHearing}"][data-selected]`).waitFor();
        assert.equal(
            await dock.locator("[data-reception-id]").first().getAttribute("data-reception-id"),
            otherHearing,
        );
        assert.deepEqual(new URL(page.url()).searchParams, selectedSearch);
        const inspector = page.getByRole("region", { name: "Reception details", exact: true });
        await inspector.getByText("DEEP002", { exact: true }).waitFor();
        const summary = inspector.getByRole("region", { name: "Summary", exact: true });
        await summary.getByText("Repeater", { exact: true }).waitFor();
        await summary.getByText("Hilltop", { exact: true }).waitFor();
        const observer = inspector.getByRole("region", { name: "Observer", exact: true });
        await observer.getByText("Kaunas observer", { exact: true }).waitFor();
        assert.equal(await inspector.locator('dt:text-is("RSSI") + dd').innerText(), "-90 dBm");
        assert.deepEqual(
            history()
                .filter(({ aroundReceptionId }) => !aroundReceptionId)
                .map(({ after }) => after),
            [null, "first", "second"],
        );
        const [initial, ...continuation] = history().filter(
            ({ aroundReceptionId }) => !aroundReceptionId,
        );
        for (const request of continuation) assert.deepEqual(request.filter, initial.filter);
        assert.equal(packetOperations().length, 1);
        assert.equal(packetOperations()[0], operation);
        assert.equal(operation.completed, undefined);
        assert.equal(nodeOperations().length, 1);
        assert.equal(nodeOperations()[0].completed, undefined);
        await page.reload();
        await dock.locator(`[data-reception-id="${otherHearing}"][data-selected]`).waitFor();
        assert.equal(history().at(-1).aroundReceptionId, otherHearing);
        assert.ok(history().at(-1).filter.arrivedTo > initial.filter.arrivedTo);
        assert.deepEqual(new URL(page.url()).searchParams, selectedSearch);
        assert.ok(history().every(({ before }) => !before));
        await navigate("Nodes");
        assert.equal(new URL(page.url()).search, "");
        const registry = nodeOperations().at(-1);
        assert.equal(registry.completed, undefined);
        registry.socket.send(
            JSON.stringify({
                type: "next",
                id: registry.id,
                payload: { data: { meshNodeChanged: node } },
            }),
        );
        await page.waitForFunction(async (id) => {
            const { getMeshNode } = await import("/src/nodes/node-registry.ts");
            return getMeshNode(id)?.name === "Investigation repeater";
        }, nodeId);
    },
);

test("rapid browser history ignores an old anchor response", async (t) => {
    const pending = deferred();
    const { page } = await open(t, async ({ aroundReceptionId }) => {
        if (aroundReceptionId === otherHearing) {
            await pending.promise;
            return connection([reception(otherHearing)]);
        }
        return connection([reception(selectedId)]);
    });
    await page.goto(url("packets", { ...range, reception: selectedId }));
    const list = page.locator("[data-packet-table-scroll]");
    const first = list.locator(`[data-reception-id="${selectedId}"][data-selected]`);
    await first.waitFor();
    await page.locator(`[data-overview-reception="${selectedId}"]`).waitFor();
    const request = page.waitForRequest(
        (request) => request.postDataJSON()?.variables?.aroundReceptionId === otherHearing,
    );
    await navigateReception(page, otherHearing);
    await request;
    await page.goBack();
    await first.waitFor();
    pending.resolve();
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(resolve)));
    assert.equal(new URL(page.url()).searchParams.get("reception"), selectedId);
    assert.equal(await first.count(), 1);
    assert.equal(await list.locator(`[data-reception-id="${otherHearing}"]`).count(), 0);
});

test("preloading at a short history edge does not move the anchor", async (t) => {
    const preload = deferred();
    const { page, history } = await open(t, async ({ aroundReceptionId, before }) => {
        if (before) {
            await preload.promise;
            return connection([reception(otherHearing)]);
        }
        return aroundReceptionId
            ? connection([reception(selectedId)], null, "newer")
            : connection([]);
    });
    await page.goto(url("packets", { ...range, reception: selectedId }));
    const anchor = page.locator(`[data-reception-id="${selectedId}"][data-selected]`);
    await anchor.waitFor();
    const position = await anchor.evaluate((row) => row.getBoundingClientRect().top);
    preload.resolve();
    await count(page, 2);
    assert.equal(await anchor.evaluate((row) => row.getBoundingClientRect().top), position);
    assert.equal(history().filter(({ before }) => before).length, 1);
});

test(
    "malformed investigation URLs do not issue history or enable live reception",
    { timeout: 25_000 },
    async (t) => {
        const { page, history, packetOperations, nodeOperations } = await open(t);
        for (const invalid of [
            { from: range.from },
            { from: range.to, to: range.from },
            { from: "2026-02-31T12:00:00Z", to: range.to },
            { observerIds: [observerId, "not-a-uuid"] },
            { packetTypes: ["ADVERT", "UNKNOWN"] },
            { regionCodes: ["é".repeat(240)] },
            { reception: selectedId, node: nodeId },
            { reception: `${selectedId}\n` },
        ]) {
            await page.goto(url("packets", invalid));
            await page.getByRole("heading", { name: "Invalid investigation link" }).waitFor();
        }
        await page.goto(url("packets/missing"));
        await page.getByText("Not Found", { exact: true }).waitFor();
        assert.equal(
            await page
                .getByRole("link", { name: "Packets", exact: true })
                .getAttribute("aria-current"),
            null,
        );
        assert.deepEqual(history(), []);
        assert.equal(packetOperations().length, 0);
        assert.ok(nodeOperations().length > 0);
    },
);

test(
    "Map resolves a direct node link without making it a registry marker or a passive reception",
    { timeout: 20_000 },
    async (t) => {
        const { page, navigate, requestNames } = await open(t);
        await page.goto(url("map", { ...range, node: nodeId.toUpperCase() }));
        await page.getByRole("heading", { name: node.name, exact: true }).waitFor();
        assert.ok(requestNames().includes("MapNodeDetails"));
        assert.equal(new URL(page.url()).searchParams.get("node"), nodeId);
        assert.equal(
            await page.evaluate(async () => {
                const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
                return nodeRegistryStore.getState().nodesById.size;
            }),
            0,
        );
        await navigate("Packets");
        assert.equal(new URL(page.url()).searchParams.get("node"), nodeId);
        await navigate("Map");
        await page.getByRole("heading", { name: node.name, exact: true }).waitFor();
        await page.getByRole("button", { name: "Back to node list", exact: true }).click();
        await page.waitForURL((url) => !url.searchParams.has("node"));
        assert.equal(
            Date.parse(new URL(page.url()).searchParams.get("from")),
            Date.parse(range.from),
        );
    },
);

test(
    "cancelled continuation keeps committed pages and retry replaces an expired chain atomically",
    { timeout: 35_000 },
    async (t) => {
        const old = Array.from({ length: 64 }, (_, i) => reception(uuid(10 + i)));
        const fresh = Array.from({ length: 64 }, (_, i) => reception(uuid(110 + i)));
        const canceled = deferred();
        const replay = deferred();
        let attempt = 0;
        let reload = 0;
        const expired = {
            errors: [
                {
                    message: "Invalid or expired browser cursor.",
                    extensions: { code: "INVALID_CURSOR" },
                },
            ],
        };
        const { page, navigate, history } = await open(t, async ({ after }) => {
            if (after === "expired") {
                if (++attempt === 1) return canceled.promise;
                return expired;
            }
            if (after === "old-second") return connection(old.slice(32), "expired");
            if (after === "fresh-second") {
                if (reload === 2) return { errors: [{ message: "Temporary replay failure" }] };
                return replay.promise;
            }
            return ++reload > 1
                ? connection(fresh.slice(0, 32), "fresh-second")
                : connection(old.slice(0, 32), "old-second");
        });
        const firstOldRow = page.locator(`[data-reception-id="${old[0].id}"]`);
        await page.goto(url("packets"));
        await count(page, 32);
        await nextPage(page);
        await count(page, 64);
        const next = waitForNext(page, "expired");
        await nextPage(page);
        const request = await next;
        const failed = page.waitForEvent("requestfailed", {
            predicate: (failed) => failed === request,
        });
        await navigate("Map");
        assert.match((await failed).failure().errorText, /ABORTED/i);
        canceled.resolve(null);
        await navigate("Packets");
        await count(page, 64);
        await firstOldRow.waitFor();
        assert.deepEqual(
            history().map(({ after }) => after),
            [null, "old-second", "expired"],
        );
        await nextPage(page);
        await page.getByText(/history has expired/i).waitFor();
        await count(page, 64);
        const retry = page.getByRole("button", { name: "Retry", exact: true });
        await retry.click();
        await page.getByText(/history could not be loaded/i).waitFor();
        await count(page, 64);
        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = 0;
        });
        await firstOldRow.waitFor();
        await navigate("Map");
        await navigate("Packets");
        await firstOldRow.waitFor();
        const replaying = waitForNext(page, "fresh-second");
        await retry.click();
        await replaying;
        await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
            scroller.scrollTop = 0;
        });
        await firstOldRow.waitFor();
        await count(page, 64);
        replay.resolve(connection(fresh.slice(32)));
        await page.locator(`[data-reception-id="${fresh[0].id}"]`).waitFor();
        assert.equal(await firstOldRow.count(), 0);
        assert.deepEqual(
            history().map(({ after }) => after),
            [null, "old-second", "expired", "expired", null, "fresh-second", null, "fresh-second"],
        );
        assert.ok(
            history().every(({ filter }) => filter.arrivedTo === history()[0].filter.arrivedTo),
        );
    },
);

test(
    "direct links resolve independent selections and Back and Forward restore hearings",
    { timeout: 35_000 },
    async (t) => {
        const { page, navigate, details, history, packetOperations } = await open(
            t,
            ({ aroundReceptionId }) =>
                connection(aroundReceptionId ? [reception(aroundReceptionId)] : []),
        );
        await page.goto(
            url("packets", { ...range, reception: selectedId.toUpperCase(), regionCodes: ["KUN"] }),
        );
        const inspector = page.getByRole("region", { name: "Reception details", exact: true });
        await inspector.getByText("DEEP001", { exact: true }).waitFor();
        await page.locator(`[data-reception-id="${selectedId}"][data-selected]`).waitFor();
        assert.deepEqual([...new Set(details())], [selectedId]);
        const search = () => new URL(page.url()).searchParams;
        assert.equal(search().get("reception"), selectedId);
        assert.equal(packetOperations().length, 0);
        const initial = history()[0].filter;
        assert.equal(Date.parse(initial.arrivedTo), Date.parse(range.to));
        await inspector.locator(`[data-overview-reception="${selectedId}"]`).waitFor();
        await navigateReception(page, otherHearing);
        await page.locator(`[data-overview-reception="${otherHearing}"]`).waitFor();
        await page.locator(`[data-reception-id="${otherHearing}"][data-selected]`).waitFor();
        assert.equal(search().get("reception"), otherHearing);
        await page.goBack();
        await page.waitForURL((url) => url.searchParams.get("reception") === selectedId);
        await page.locator(`[data-reception-id="${selectedId}"][data-selected]`).waitFor();
        await page.goForward();
        await page.waitForURL((url) => url.searchParams.get("reception") === otherHearing);
        await navigate("Map");
        await page.locator(`[data-overview-reception="${otherHearing}"]`).waitFor();
        assert.equal(search().get("reception"), otherHearing);
        assert.equal(Date.parse(search().get("from")), Date.parse(range.from));
        await navigate("Packets");
        await inspector.getByText("DEEP002", { exact: true }).waitFor();
        await page.reload();
        await inspector.getByText("DEEP002", { exact: true }).waitFor();
        assert.equal(search().get("reception"), otherHearing);
        await page.setViewportSize({ width: 390, height: 844 });
        const drawer = page.getByRole("dialog", { name: /Reception details/i });
        await drawer.waitFor();
        await drawer.getByRole("button", { name: "Hide details" }).click();
        await drawer.waitFor({ state: "hidden" });
        assert.equal(search().get("reception"), otherHearing);
        await page.getByRole("button", { name: /Show details/ }).click();
        await drawer.getByText("DEEP002", { exact: true }).waitFor();
        assert.equal(packetOperations().length, 0);
        await page.setViewportSize({ width: 1440, height: 900 });
        await page.getByRole("button", { name: "Clear filters", exact: true }).click();
        await page.waitForURL((url) => [...url.searchParams.keys()].join() === "reception");
        assert.equal(search().get("reception"), otherHearing);
        await page.goBack();
        await page.waitForURL(
            (url) => url.searchParams.has("from") && url.searchParams.has("regionCodes"),
        );
        assert.equal(search().get("reception"), otherHearing);
    },
);

test(
    "explicit selections push and keyboard browsing replaces the current entry",
    { timeout: 20_000 },
    async (t) => {
        const first = uuid(10);
        const second = uuid(11);
        const { page, history } = await open(t, () =>
            connection([reception(first), reception(second)]),
        );
        await page.goto(url("packets", { node: nodeId }));
        await count(page, 2);
        const row = (id) => page.locator(`[data-reception-id="${id}"]`);
        await row(first).click();
        await page.waitForURL(
            (url) => url.searchParams.get("reception") === first && !url.searchParams.has("node"),
        );
        await row(first).press("Tab");
        await row(second).and(page.locator(":focus")).waitFor();
        await page.waitForURL((url) => url.searchParams.get("reception") === second, {
            timeout: 5000,
        });
        await page.keyboard.press("Shift+Tab");
        await row(first).and(page.locator(":focus")).waitFor();
        await page.waitForURL((url) => url.searchParams.get("reception") === first);
        await page.keyboard.press("ArrowDown");
        await page.waitForURL((url) => url.searchParams.get("reception") === second);
        await page.goBack();
        await page.waitForURL(
            (url) => url.searchParams.get("node") === nodeId && !url.searchParams.has("reception"),
        );
        await page.goForward();
        await page.waitForURL((url) => url.searchParams.get("reception") === second);
        await row(second).and(page.locator("[data-selected]")).waitFor();
        assert.equal(history().length, 1);
    },
);

test("a superseded departure keeps the presented investigation and reception operation", async (t) => {
    const { page, navigate, packetOperations } = await open(t);
    await page.goto(url("packets", { regionCodes: ["KUN"], reception: selectedId }));
    await page.getByText("DEEP001", { exact: true }).waitFor();
    assert.equal(packetOperations().length, 1);
    await page.evaluate(() => {
        const router = window.__TSR_ROUTER__;
        router.routesById["/app/nodes"].update({
            beforeLoad: ({ abortController }) =>
                new Promise((resolve) => {
                    abortController.signal.addEventListener("abort", resolve, { once: true });
                }),
        });
        void router.navigate({ to: "/nodes" });
    });
    await page.waitForURL("**/nodes");
    await page.getByRole("heading", { name: "Packets", exact: true }).waitFor();
    const navigation = page.getByRole("navigation", { name: "Main navigation" });
    assert.equal(
        await navigation
            .getByRole("link", { name: "Packets", exact: true })
            .getAttribute("aria-current"),
        "page",
    );
    assert.equal(
        await navigation
            .getByRole("link", { name: "Nodes", exact: true })
            .getAttribute("aria-current"),
        null,
    );
    const link = page.getByRole("link", { name: "Map", exact: true });
    const target = new URL(await link.getAttribute("href"), origin);
    assert.equal(target.searchParams.get("reception"), selectedId);
    assert.equal(packetOperations()[0].completed, undefined);
    await page.getByRole("button", { name: "Region", exact: true }).click();
    await page.getByRole("checkbox", { name: "KUN", exact: true }).click();
    await page.waitForURL(
        (url) => url.pathname === "/packets" && !url.searchParams.has("regionCodes"),
    );
    assert.equal(new URL(page.url()).searchParams.get("reception"), selectedId);
    await navigate("Map");
    await navigate("Packets");
    assert.equal(new URL(page.url()).searchParams.get("reception"), selectedId);
    assert.equal(packetOperations().length, 1);
    assert.equal(packetOperations()[0].completed, undefined);
});

test("dismissed desktop deep-link details reopen without changing browser history", async (t) => {
    const { page } = await open(t);
    await page.goto(url("packets", { reception: selectedId }));
    const inspector = page.getByRole("region", { name: "Reception details", exact: true });
    await inspector.getByText("DEEP001", { exact: true }).waitFor();
    const href = page.url();
    const length = await page.evaluate(() => history.length);
    await inspector.getByRole("button", { name: "Hide details" }).click();
    await inspector.waitFor({ state: "hidden" });
    await page.getByRole("button", { name: "Show details" }).click();
    await inspector.getByText("DEEP001", { exact: true }).waitFor();
    assert.equal(page.url(), href);
    assert.equal(await page.evaluate(() => history.length), length);
});

test("Map row selection survives local dismissal and Back restores it after an empty map click", async (t) => {
    const { page, navigate } = await open(t, () => connection([reception(otherHearing)]));
    await page.goto(url("map", { reception: selectedId }));
    const selected = page.locator(`[data-overview-reception="${selectedId}"]`);
    await selected.waitFor();
    const first = page
        .getByRole("table", { name: "Packet receptions" })
        .locator("tr[data-reception-id]")
        .first();
    await first.press("Enter");
    const overview = page.locator(`[data-overview-reception="${otherHearing}"]`);
    await overview.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("reception"), otherHearing);
    const href = page.url();
    await page.getByRole("button", { name: "Hide nodes", exact: true }).click();
    assert.equal(page.url(), href);
    await page.getByRole("button", { name: "Show nodes", exact: true }).click();
    await overview.waitFor();
    await page.locator(".maplibregl-canvas").click({ position: { x: 500, y: 120 } });
    await page.waitForURL((url) => !url.searchParams.has("reception"));
    await page.goBack();
    await overview.waitFor();
    assert.equal(page.url(), href);
    await navigate("Packets");
    await page
        .getByRole("region", { name: "Reception details", exact: true })
        .getByText("DEEP002", { exact: true })
        .waitFor();
});

test("Map retries bounded history without loading filter catalogs until the panel opens", async (t) => {
    let attempts = 0;
    const rows = Array.from({ length: 32 }, (_, i) => reception(uuid(10 + i)));
    const { page, history, requestNames, packetOperations } = await open(t, ({ after }) => {
        if (after === "next")
            return ++attempts === 1
                ? { errors: [{ message: "Temporary failure" }] }
                : connection([reception(uuid(101))]);
        return connection(rows, "next");
    });
    await page.goto(
        url("map", {
            ...range,
            observerIds: [observerId],
            regionCodes: ["KUN"],
            packetTypes: ["ADVERT"],
        }),
    );
    await page.locator(`[data-reception-id="${rows[0].id}"]`).waitFor();
    const initialRequests = history().length;
    assert.ok(history().every(({ after }) => after === null));
    await nextPage(page);
    await page.getByText("Reception history could not be loaded.").waitFor();
    await page.getByRole("button", { name: "Retry", exact: true }).click();
    await page.waitForFunction(
        () =>
            document
                .querySelector("[data-packet-table-scroll] table")
                ?.getAttribute("aria-rowcount") === "34",
    );
    assert.deepEqual(
        history()
            .slice(initialRequests)
            .map(({ after }) => after),
        ["next", "next"],
    );
    for (const { filter } of history())
        assert.deepEqual(filter, {
            arrivedFrom: "2026-11-20T13:00:00.000000000Z",
            arrivedTo: "2026-11-20T15:00:00.000000000Z",
            observerIds: [observerId],
            regionCodes: ["KUN"],
            packetTypes: ["ADVERT"],
        });
    assert.equal(requestNames().includes("PacketFilterOptions"), false);
    assert.equal(packetOperations().length, 0);
    const filters = page.getByRole("button", { name: "Show filters" });
    assert.match(await filters.textContent(), /4/);
    await filters.click();
    const panel = page.locator("#map-active-panel");
    await panel.getByRole("button", { name: "Observer", exact: true }).click();
    assert.ok(await panel.getByRole("checkbox", { name: "Kaunas observer" }).isChecked());
    await panel.getByRole("button", { name: "Clear arrival time" }).click();
    await page.waitForURL((url) => !url.searchParams.has("from") && !url.searchParams.has("to"));
    assert.deepEqual(JSON.parse(new URL(page.url()).searchParams.get("observerIds")), [observerId]);
});

test("a transient continuation retry never requests already committed pages", async (t) => {
    const second = deferred();
    let attempts = 0;
    const { page, history } = await open(t, ({ after }) => {
        if (after === "next")
            return ++attempts === 1
                ? { errors: [{ message: "Temporary failure" }] }
                : second.promise;
        return connection(
            Array.from({ length: 32 }, (_, i) => reception(uuid(10 + i))),
            "next",
        );
    });
    await page.goto(url("packets"));
    await count(page, 32);
    await nextPage(page);
    await page.getByText("Reception history could not be loaded.").waitFor();
    const retry = waitForNext(page, "next");
    await page.getByRole("button", { name: "Retry", exact: true }).click();
    await retry;
    await count(page, 32);
    second.resolve(connection([reception(uuid(101))]));
    await count(page, 33);
    assert.deepEqual(
        history().map(({ after }) => after),
        [null, "next", "next"],
    );
});

test("over-budget observer and region edits preserve the valid investigation", async (t) => {
    const selected = Array.from({ length: 100 }, (_, i) => uuid(i + 100));
    const withinBudget = "é".repeat(230);
    const { page, history } = await open(t, undefined, {
        observers: [
            ...selected.map((id) => ({ id, name: id })),
            { id: otherObserver, name: "Extra observer" },
        ],
        regions: [
            { id: uuid(500), code: withinBudget },
            { id: uuid(501), code: "Another region code" },
        ],
    });
    await page.goto(
        url("packets", {
            observerIds: selected,
            regionCodes: [withinBudget],
            reception: selectedId,
        }),
    );
    await page.getByText("DEEP001", { exact: true }).waitFor();
    const href = page.url();
    const requestCount = history().length;
    for (const [group, name] of [
        ["observer", "Extra observer"],
        ["region", "Another region code"],
    ]) {
        const label = group === "observer" ? "Observer" : "Region";
        await page.getByRole("button", { name: label, exact: true }).click();
        const choice = page.getByRole("checkbox", { name, exact: true });
        await choice.click();
        await page
            .locator(`[data-filter-group="${group}"]`)
            .getByRole("status")
            .filter({ hasText: "Too many selections. Remove an option and try again." })
            .waitFor();
        assert.equal(await choice.getAttribute("aria-checked"), "false");
        assert.equal(page.url(), href);
    }
    assert.equal(history().length, requestCount);
    await page.getByRole("region", { name: "Reception details", exact: true }).waitFor();
});

test("range apply keeps exact untouched bounds, even within the same second", async (t) => {
    const { page, history } = await open(t);
    const precise = {
        from: "2026-11-20T13:00:00.123456789Z",
        to: "2026-11-20T13:00:00.987654321Z",
    };
    await page.goto(url("packets", precise));
    const edit = page.locator(".ks-arrival-trigger");
    const dialog = page.getByRole("dialog", { name: "Arrival time", exact: true });
    const apply = dialog.getByRole("button", { name: "Apply range" });
    await edit.click();
    const href = page.url();
    const length = await page.evaluate(() => window.history.length);
    await apply.click();
    await dialog.waitFor({ state: "hidden" });
    assert.equal(page.url(), href);
    assert.equal(await page.evaluate(() => window.history.length), length);
    await edit.click();
    await dialog.getByLabel("To", { exact: true }).fill("2026-11-20 15:00:01");
    const changed = page.waitForRequest((request) => {
        const body = request.postDataJSON();
        return (
            body?.operationName === "PacketHistory" &&
            body.variables.filter.arrivedTo === "2026-11-20T13:00:01.000000000Z"
        );
    });
    await apply.click();
    await page.waitForURL((url) => url.searchParams.get("to") === "2026-11-20T13:00:01.000000000Z");
    assert.equal(new URL(page.url()).searchParams.get("from"), precise.from);
    await changed;
    assert.equal(history().at(-1).filter.arrivedFrom, precise.from);
});
