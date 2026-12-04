import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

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
    location: { longitude: 24, latitude: 55 },
};
const connection = (nodes, endCursor = null) => ({
    edges: nodes.map((node) => ({ node })),
    pageInfo: { hasNextPage: endCursor !== null, endCursor },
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
            case "MapNodeDetails":
                assert.equal(variables.id, nodeId);
                data = { meshNodeById: node };
                break;
            case "InitialMapCenter":
                data = { initialMapCenter: null };
                break;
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
                data = { meshPacketReceptionById: reception(variables.id) };
                break;
            case "PacketHearingPayload":
                data = {
                    meshPacketById: { __typename: "MeshPacket", sharedPayload: { id: uuid(1001) } },
                };
                break;
            case "PacketOtherHearings":
                data = {
                    meshPacketPayloadById: {
                        __typename: "MeshPacketPayload",
                        receptions: connection(
                            [selectedId, otherHearing].map((id) => ({
                                ...reception(id),
                                packetId: uuid(1000),
                            })),
                        ),
                    },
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

function url(path, search = {}) {
    const params = new URLSearchParams(
        Object.entries(search).map(([key, value]) => [
            key,
            Array.isArray(value) ? JSON.stringify(value) : value,
        ]),
    );
    return `${origin}/${path}?${params}`;
}

async function nextPage(page) {
    await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
        scroller.scrollTop = scroller.scrollHeight;
    });
}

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

test(
    "Map continues Packets history, receives live rows, and returns an off-list selection without restarting",
    { timeout: 35_000 },
    async (t) => {
        const pages = Array.from({ length: 3 }, (_, page) =>
            Array.from({ length: 32 }, (_, i) => reception(uuid(10 + page * 32 + i))),
        );
        const { page, navigate, history, details, requestNames, packetOperations, nodeOperations } =
            await open(t, ({ after }) =>
                after === "second"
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
        await dock.locator(`[data-reception-id="${live.id}"]`).waitFor();
        await page.waitForFunction(async (id) => {
            const { liveReceptions } = await import("/src/receptions/live-receptions.ts");
            return liveReceptions.getState().receptions.some((row) => row.id === id);
        }, excluded.id);
        await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(resolve)));
        assert.equal(await dock.getByRole("table").getAttribute("aria-rowcount"), "99");

        const first = dock.locator(`[data-reception-id="${pages[0][0].id}"]`);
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
        await panel.getByRole("button", { name: "Browse 2 hearings" }).click();
        await panel.getByRole("button", { name: /Open hearing at.*DEEP002/ }).click();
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
        await count(page, 97);
        assert.deepEqual(new URL(page.url()).searchParams, selectedSearch);
        await page
            .getByRole("region", { name: "Reception details", exact: true })
            .getByText("DEEP002", { exact: true })
            .waitFor();
        assert.deepEqual(
            history().map(({ after }) => after),
            [null, "first", "second"],
        );
        const [initial, ...continuation] = history();
        for (const request of continuation) assert.deepEqual(request.filter, initial.filter);
        assert.equal(packetOperations().length, 1);
        assert.equal(packetOperations()[0], operation);
        assert.equal(operation.completed, undefined);
        assert.equal(nodeOperations().length, 1);
        assert.equal(nodeOperations()[0].completed, undefined);
        await page.reload();
        await count(page, 32);
        assert.equal(history().at(-1).after, null);
        assert.ok(history().at(-1).filter.arrivedTo > initial.filter.arrivedTo);
        assert.deepEqual(new URL(page.url()).searchParams, selectedSearch);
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
        await page.getByRole("button", { name: "Clear selection", exact: true }).click();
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
        const { page, navigate, details, history, packetOperations } = await open(t);
        await page.goto(
            url("packets", { ...range, reception: selectedId.toUpperCase(), regionCodes: ["KUN"] }),
        );
        const inspector = page.getByRole("region", { name: "Reception details", exact: true });
        await inspector.getByText("DEEP001", { exact: true }).waitFor();
        assert.deepEqual([...new Set(details())], [selectedId]);
        const search = () => new URL(page.url()).searchParams;
        assert.equal(search().get("reception"), selectedId);
        assert.equal(packetOperations().length, 0);
        const initial = history()[0].filter;
        assert.equal(Date.parse(initial.arrivedTo), Date.parse(range.to));
        await page.getByRole("button", { name: "Full overview" }).click();
        await page.getByRole("button", { name: "Back to reception details" }).waitFor();
        await page.getByRole("button", { name: "Browse 1 hearings" }).click();
        await page.getByRole("button", { name: /Open hearing at/ }).click();
        await page.locator(`[data-overview-reception="${otherHearing}"]`).waitFor();
        assert.equal(search().get("reception"), otherHearing);
        await page.goBack();
        await page.waitForURL((url) => url.searchParams.get("reception") === selectedId);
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
        await drawer.getByRole("button", { name: /Close|Dismiss/ }).click();
        await drawer.waitFor({ state: "hidden" });
        assert.equal(search().get("reception"), otherHearing);
        await page.getByRole("button", { name: /Show details/ }).click();
        await drawer.getByText("DEEP002", { exact: true }).waitFor();
        assert.equal(packetOperations().length, 0);
        await page.setViewportSize({ width: 1440, height: 900 });
        await page.getByRole("button", { name: "Reset search and filters" }).click();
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
    await inspector.getByRole("button", { name: "Close reception details" }).click();
    await inspector.waitFor({ state: "hidden" });
    await page.getByRole("button", { name: "Show details" }).click();
    await inspector.getByText("DEEP001", { exact: true }).waitFor();
    assert.equal(page.url(), href);
    assert.equal(await page.evaluate(() => history.length), length);
});

test("Map row selection, local dismissal, and empty map clicks preserve the shared reception", async (t) => {
    const { page, navigate } = await open(t, () => connection([reception(otherHearing)]));
    await page.goto(url("map", { reception: selectedId }));
    const selected = page.locator(`[data-overview-reception="${selectedId}"]`);
    await selected.waitFor();
    const first = page
        .getByRole("table", { name: "Packet receptions" })
        .locator("tr[data-reception-id]")
        .first();
    await first.locator("td").first().click();
    const overview = page.locator(`[data-overview-reception="${otherHearing}"]`);
    await overview.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("reception"), otherHearing);
    const href = page.url();
    await page.locator(".maplibregl-canvas").click({ position: { x: 500, y: 120 } });
    await overview.waitFor();
    assert.equal(page.url(), href);
    await page.getByRole("button", { name: "Hide nodes", exact: true }).click();
    assert.equal(page.url(), href);
    await page.getByRole("button", { name: "Show nodes", exact: true }).click();
    await overview.waitFor();
    const panel = page.getByRole("region", { name: "What's active", exact: true });
    await panel.getByRole("button", { name: "Clear selection", exact: true }).click();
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

test("Map applies bounded URL criteria and retries its own continuation without filter catalogs or live reception", async (t) => {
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
