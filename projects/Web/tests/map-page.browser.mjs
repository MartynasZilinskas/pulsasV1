import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import {
    mapReceptions,
    mapReceptionResponse,
    mapOverviewExample,
    receptionConnection,
} from "./map-receptions.mjs";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
const nodeId = (index) => `00000000-0000-4000-8000-${String(index).padStart(12, "0")}`;
const firstNodeId = nodeId(1);
const node = (index, name, location, role = "REPEATER") => ({
    id: nodeId(index),
    publicKey: index.toString(16).padStart(64, "0"),
    name,
    role,
    sourceType: "ObservedAdvert",
    location,
});
const coordinates = (longitude, latitude) => ({ longitude, latitude });
const registryNodes = [
    ...Array.from({ length: 36 }, (_, index) =>
        node(
            index + 1,
            `Klaipėda ${String(index + 1).padStart(4, "0")}`,
            coordinates(21.14, 55.71),
        ),
    ),
    ...Array.from({ length: 32 }, (_, index) =>
        node(index + 37, `Kaunas ${index + 1}`, coordinates(23.9 + index * 0.0002, 54.9)),
    ),
    node(69, "Reykjavík relay", coordinates(-21.94, 64.15)),
    node(70, "Helsinki relay", coordinates(24.95, 60.17)),
    node(71, "Unlocated relay", null),
    ...Array.from({ length: 44 }, (_, index) =>
        node(index + 72, `Kaunas east ${index + 1}`, coordinates(24.07 + index * 0.0002, 55.02)),
    ),
];
const registryPage = (nodes, endCursor = null) => ({
    edges: nodes.map((node) => ({ node })),
    pageInfo: { hasNextPage: endCursor !== null, endCursor },
});
const desktop = { viewport: { width: 1440, height: 1000 } };
let browser;

before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
        args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"],
    });
});
after(async () => {
    await browser?.close();
});

async function withMap(options, verify, prepare, data = {}) {
    const context = await browser.newContext({
        reducedMotion: "reduce",
        serviceWorkers: "block",
        ...options,
    });
    const errors = [];
    const unexpected = [];
    await context.routeWebSocket("**/*", (socket) => {
        if (!new URL(socket.url()).pathname.endsWith("/graphql/ws")) return socket.close();
        socket.onMessage((raw) => {
            const message = JSON.parse(raw);
            if (message.type === "connection_init")
                socket.send(JSON.stringify({ type: "connection_ack" }));
            else if (
                message.type === "subscribe" &&
                message.payload.query.includes("meshNodeChanged")
            )
                data.onSubscription?.(socket, message.id);
            else if (
                message.type === "subscribe" &&
                message.payload.query.includes("meshPacketReceptionProcessed")
            )
                data.onPackets?.(socket, message.id);
            else if (message.type !== "complete")
                unexpected.push(message.payload?.query ?? message.type);
        });
    });
    await context.route("**/*", async (route) => {
        const target = new URL(route.request().url());
        if (target.origin === "https://tiles.openfreemap.org") return route.abort();
        if (target.origin === origin && target.pathname === "/geography/areas.geojson")
            return route.fulfill(data.geography ? { json: data.geography } : { status: 404 });
        if (target.origin === origin && target.pathname === "/graphql") {
            const { operationName, variables, query } = route.request().postDataJSON();
            if (operationName === "NodeActivity")
                return route.fulfill({
                    json: { data: { meshNodeActivity: data.activity ?? null } },
                });
            if (operationName === "NodeAdvertReceptions")
                return route.fulfill({
                    json: { data: { meshNodeAdvertReceptions: registryPage([]) } },
                });
            const grouped = await data.readGroup?.(operationName, variables);
            if (grouped) return route.fulfill({ json: grouped });
            if (operationName === "PacketHistory" && data.readHistory)
                return route.fulfill({
                    json: { data: { meshPacketReceptions: await data.readHistory(variables) } },
                });
            if (operationName === "PacketReceptionOverview" && data.readOverview) {
                assert.match(query, /selectedCandidate\s*\{\s*nodeId\s*\}/);
                return route.fulfill({
                    json: {
                        data: {
                            minimumHopPrefixBytes: 1,
                            meshPacketReceptionById: await data.readOverview(variables.id),
                        },
                    },
                });
            }
            const receptionData = mapReceptionResponse(operationName, variables);
            if (receptionData) return route.fulfill({ json: { data: receptionData } });
            if (operationName === "InitialMapCenter")
                return route.fulfill({
                    json: data.readCenter
                        ? await data.readCenter()
                        : { data: { initialMapCenter: (await data.center) ?? null } },
                });
            if (operationName === "MapNodeDetails")
                return route.fulfill({ json: { data: { meshNodeById: null } } });
            if (operationName === "NodeRegistry") {
                const meshNodes = data.readPage
                    ? await data.readPage(variables.after)
                    : variables.after
                      ? registryPage(registryNodes.slice(100))
                      : registryPage(registryNodes.slice(0, 100), "next");
                return route.fulfill({
                    json: {
                        data: { meshNodes, minimumAdvertPrefixBytes: 2, minimumHopPrefixBytes: 1 },
                    },
                });
            }
        }
        if (target.origin !== origin || /^\/(api|graphql)(\/|$)/.test(target.pathname)) {
            unexpected.push(target.href);
            return route.abort();
        }
        return route.continue();
    });
    const page = await context.newPage();
    page.setDefaultTimeout(10000);
    page.on("pageerror", (error) => errors.push(error.message));
    await page.addInitScript(() => {
        document.addEventListener("map-preview-rendered", (event) => {
            window.renderedMap = event.detail;
        });
    });
    try {
        await prepare?.(page);
        const search = `&${new URLSearchParams({ packetMode: "receptions", ...data.search })}`;
        assert.equal((await page.goto(`${origin}/map?mapDiagnostics${search}`)).status(), 200);
        await page.getByRole("heading", { name: "Map", exact: true, level: 1 }).waitFor();
        await page.getByRole("region", { name: "Map workspace", exact: true }).waitFor();
        await data.beforeRender?.(page);
        await page.waitForFunction(() => window.renderedMap?.zoom !== undefined);
        if (!data.readPage) {
            await page.waitForFunction(async () => {
                const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
                return nodeRegistryStore.getState().loadStatus === "complete";
            });
            await page.waitForFunction(
                () => window.renderedMap?.zoom < 10 && window.renderedMap.markerIds.length > 0,
            );
        }
        if (!data.readHistory)
            await page.locator("[data-packet-table-scroll] [data-reception-id]").first().waitFor();
        await verify(page);
        assert.deepEqual(errors, []);
        assert.deepEqual(unexpected, []);
    } finally {
        await context.close();
    }
}

async function exposeWorkspaceMap(page) {
    await page.route(/\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/, async (route) => {
        const response = await route.fetch();
        const source = await response.text();
        assert.ok(source.includes("map = new MapLibre("));
        await route.fulfill({
            response,
            body: source.replace(
                "map = new MapLibre(",
                "map = window.workspaceMap = new MapLibre(",
            ),
        });
    });
}

function waitForMarkers(page, ids) {
    return page.waitForFunction(async (expected) => {
        const source = window.workspaceMap?.getSource("markers");
        if (!source) return false;
        const { features } = await source.getData();
        const actual = features.map(({ properties }) => properties.previewId).sort();
        return JSON.stringify(actual) === JSON.stringify([...expected].sort());
    }, ids);
}

const readCamera = (page) =>
    page.evaluate(() => {
        const map = window.workspaceMap;
        return { center: map.getCenter().toArray(), zoom: map.getZoom() };
    });

const waitForDockRelease = (page) =>
    page.waitForFunction(() => {
        const stage = document.querySelector(".map-preview-stage");
        return (
            !document.querySelector(".map-workspace-split[data-dragging]") &&
            Math.abs(stage.clientHeight - stage.querySelector("canvas").clientHeight) <= 1
        );
    });

const localCenter = coordinates(23.9036, 54.8985);
const localRelay = node(1, "Local relay", localCenter);
const remoteRelay = node(3, "Remote relay", coordinates(-21.94, 64.15));

async function assertThreeRowDock(page) {
    const scroller = page.locator(".map-workspace-packets [data-packet-table-scroll]");
    await scroller.locator("[data-reception-id]").first().waitFor();
    const { available, row } = await scroller.evaluate((element) => ({
        available:
            element.clientHeight - element.querySelector("thead").getBoundingClientRect().height,
        row: element.querySelector("[data-reception-id]").getBoundingClientRect().height,
    }));
    assert.ok(
        available >= 3 * row - 1 && available < 3.5 * row,
        JSON.stringify({ available, row }),
    );
}

async function assertPacketControls(page) {
    const heading = await page.getByRole("heading", { name: "Packets", exact: true }).boundingBox();
    const filter = await page.getByRole("button", { name: "Show filters" }).boundingBox();
    const modes = await page.locator('[aria-label="Packet view"]').boundingBox();
    const gap = modes.x - (filter.x + filter.width);
    assert.ok(gap >= 0 && gap < 16, "Filters is next to the view switch");
    assert.ok(Math.abs(filter.y + filter.height / 2 - modes.y - modes.height / 2) < 2);
    const headingGap = filter.x - (heading.x + heading.width);
    assert.ok(headingGap >= 0 && headingGap < 16, "Filters is next to the Packets heading");
}

function filterOptions(operation) {
    if (operation === "PacketFilterOptions")
        return { data: { observers: receptionConnection([]), regions: receptionConnection([]) } };
}

for (const options of [
    desktop,
    { viewport: { width: 320, height: 780 }, isMobile: true, hasTouch: true },
]) {
    test(`Map packet controls stay put when clicked at ${options.viewport.width}px`, async () => {
        await withMap(
            options,
            async (page) => {
                const controls = page.locator(".map-workspace-packet-controls");
                const positions = () =>
                    controls.locator("button").evaluateAll((buttons) =>
                        buttons.map((button) => {
                            const { x, y } = button.getBoundingClientRect();
                            return { x, y };
                        }),
                    );
                const initial = await positions();
                assert.equal(initial.length, 3);
                await controls.getByRole("button", { name: "Show filters" }).click();
                assert.deepEqual(await positions(), initial);
                await controls.getByRole("button", { name: "Hide filters" }).click();
                const history = Promise.withResolvers();
                await page.route("**/graphql", async (route) => {
                    if (route.request().postDataJSON().operationName === "PacketGroupHistory")
                        await history.promise;
                    await route.fallback();
                });
                try {
                    await controls.getByRole("radio", { name: "Groups" }).click();
                    await page.locator('#incoming-packets-body[aria-busy="true"]').waitFor();
                    assert.deepEqual(await positions(), initial);
                } finally {
                    history.resolve();
                }
                await page.getByText("G-000002", { exact: true }).waitFor();
                assert.deepEqual(await positions(), initial);
                await controls.getByRole("radio", { name: "Receptions" }).click();
                await page.getByRole("table", { name: "Packet receptions" }).waitFor();
                assert.deepEqual(await positions(), initial);
            },
            undefined,
            { readGroup: filterOptions },
        );
    });
}

test("Mobile Map can filter Groups over the collapsed feed without moving the map", async () => {
    await withMap(
        { viewport: { width: 320, height: 780 }, isMobile: true, hasTouch: true },
        async (page) => {
            await assertThreeRowDock(page);
            await page.getByRole("button", { name: "Hide packets" }).click();
            const show = page.getByRole("button", { name: "Show packets" });
            await show.waitFor();
            const camera = await readCamera(page);
            const markers = await page.evaluate(() => window.renderedMap.markerIds);
            const toggle = page.getByRole("button", { name: "Show filters" });
            await toggle.tap();
            const panel = page.locator("#map-active-panel");
            const heading = panel.getByRole("heading", { name: "Packet filters" });
            await heading.waitFor();
            assert.equal(await page.getByRole("dialog").count(), 0);
            assert.ok(await show.isVisible());
            await panel.getByRole("button", { name: /Edit arrival time/i }).tap();
            const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
            await editor.getByRole("button", { name: "Cancel" }).tap();
            await editor.waitFor({ state: "hidden" });
            assert.ok(await heading.isVisible());
            await panel.getByRole("button", { name: "Packet type", exact: true }).tap();
            const history = page.waitForRequest(
                (request) =>
                    request.url() === `${origin}/graphql` &&
                    request.postDataJSON().operationName === "PacketGroupHistory",
            );
            await panel.getByRole("checkbox", { name: "Text", exact: true }).tap();
            assert.deepEqual((await history).postDataJSON().variables.filter.packetTypes, ["TEXT"]);
            await panel.getByRole("button", { name: "Close filters" }).tap();
            await panel.waitFor({ state: "hidden" });
            assert.ok(await show.isVisible());
            assert.match(await toggle.textContent(), /1/);
            await assertPacketControls(page);
            await toggle.tap();
            await page.getByRole("button", { name: "Collapse panel" }).tap();
            await panel.waitFor({ state: "hidden" });
            assert.match(await toggle.textContent(), /1/);
            await page.getByRole("button", { name: "Map settings", exact: true }).tap();
            const settings = page.getByRole("region", { name: "Map settings" });
            await settings.waitFor();
            await toggle.tap();
            await heading.waitFor();
            assert.equal(await settings.isVisible(), false);
            assert.ok(
                await panel.evaluate((element) => element.scrollWidth <= element.clientWidth),
            );
            await panel.getByRole("button", { name: "Clear filters", exact: true }).tap();
            await page.waitForURL((url) => !url.searchParams.has("packetTypes"));
            await panel.getByRole("button", { name: "Close filters" }).tap();
            assert.equal((await toggle.innerText()).trim(), "Filters");
            assert.deepEqual(await readCamera(page), camera);
            assert.deepEqual(await page.evaluate(() => window.renderedMap.markerIds), markers);
            assert.ok(
                await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
            );
        },
        exposeWorkspaceMap,
        { search: { packetMode: "groups" }, readGroup: filterOptions },
    );
});

test("Map filter panel restores the finder and selection, and yields to packet and map picks", async () => {
    await withMap(
        desktop,
        async (page) => {
            const panel = page.locator("#map-active-panel");
            const show = page.getByRole("button", { name: "Show filters" });
            const heading = panel.getByRole("heading", { name: "Packet filters" });
            const list = panel.getByRole("listbox", { name: "Nodes in view" });
            await list.evaluate((element) => (element.scrollTop = 320));
            await show.click();
            await panel.getByRole("button", { name: "Close filters" }).click();
            assert.equal(await list.evaluate((element) => element.scrollTop), 320);
            await panel.getByRole("button", { name: "Find node" }).click();
            const input = panel.getByRole("searchbox", { name: "Name or node ID" });
            await input.fill(firstNodeId);
            const opened = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const result = await agent.act({
                    steps: [{ ref: "Show filters", action: "press" }],
                });
                return result.ok || result.error?.message;
            });
            assert.equal(opened, true);
            await heading.waitFor();
            assert.ok(!(await input.isVisible()));
            await page.getByRole("button", { name: "Hide filters", expanded: true }).click();
            assert.equal(await input.inputValue(), firstNodeId);
            await panel.getByRole("option", { name: /Klaipėda 0001/ }).click();
            const node = panel.getByRole("region", { name: "Node overview" });
            await node.waitFor();
            const selectedUrl = page.url();
            const resize = page.getByRole("separator", { name: "Resize map sidebar" });
            await resize.press("Home");
            const narrow = (await panel.boundingBox()).width;
            assert.ok(await node.evaluate((el) => el.scrollWidth <= el.clientWidth));
            await show.click();
            assert.equal((await panel.boundingBox()).width, narrow);
            assert.ok(await panel.evaluate((el) => el.scrollWidth <= el.clientWidth));
            await panel.getByRole("button", { name: /Edit arrival time/i }).click();
            await page.getByRole("dialog", { name: "Arrival time" }).waitFor();
            await page.keyboard.press("Escape");
            await page.getByRole("dialog", { name: "Arrival time" }).waitFor({ state: "hidden" });
            assert.ok(await heading.isVisible());
            await panel.getByRole("button", { name: "Close filters" }).click();
            await node.waitFor();
            assert.equal(page.url(), selectedUrl);
            assert.equal((await panel.boundingBox()).width, narrow);

            const row = page.locator("tr[data-reception-id]").first();
            const details = panel.getByRole("region", { name: "Packet overview" });
            await show.click();
            await row.locator("td").first().click();
            await details.waitFor();
            await show.click();
            await row.locator("td").first().click();
            await details.waitFor();
            await show.click();
            await page.evaluate(async () => {
                const map = window.workspaceMap;
                const ready = map.once("idle");
                map.jumpTo({ center: [24.95, 60.17], zoom: 14 });
                await ready;
            });
            await page.locator(".maplibregl-canvas").press("Enter");
            await panel.getByRole("heading", { name: "Helsinki relay" }).waitFor();
            assert.ok(await show.isVisible());
        },
        exposeWorkspaceMap,
        { readGroup: filterOptions },
    );
});

test("Map keeps filter focus and full evidence when an observer filter excludes the nested reception", async () => {
    const selected = mapReceptions[2];
    const group = selected.sharedPayloadId;
    const other = mapReceptions[4];
    let checkedMembership = false;
    function readGroup(operation, variables) {
        if (operation === "PacketFilterOptions") {
            const options = filterOptions(operation);
            options.data.observers = receptionConnection([selected.observer, other.observer]);
            return options;
        }
        if (!operation.includes("Group") || !variables?.filter) return;
        const filtered = variables.filter.observerIds?.includes(other.observer.id);
        if (filtered && variables.reception === selected.id) checkedMembership = true;
        const parent = mapReceptionResponse("PacketGroup", {}).meshPacketGroupById;
        const full = { ...parent.full, pathCount: 2 };
        const summary = filtered
            ? { ...full, observerCount: 1, pathCount: 1, receptionCount: 1 }
            : full;
        const item = { ...parent, full, summary };
        if (operation === "PacketGroupHistory")
            return { data: { meshPacketGroups: receptionConnection([item]) } };
        if (operation === "PacketGroup") return { data: { meshPacketGroupById: item } };
        const { evidence } = mapReceptionResponse(operation, variables).meshPacketGroupById;
        const { paths, receptions } = evidence;
        const original = paths.edges[0].node;
        original.receptionCount = 2;
        const short = {
            ...original,
            key: "short",
            receptionCount: 1,
            path: { ...original.path, prefixes: [] },
        };
        assert.equal(variables.scope, "FULL");
        paths.edges = receptionConnection([original, short]).edges;
        for (const edge of receptions.edges) {
            edge.matchesSelection = !filtered || edge.node.id === other.id;
            if (edge.node.id !== other.id) continue;
            edge.pathKey = short.key;
            edge.node = { ...other, packet: { ...other.packet, pathHops: [] } };
        }
        receptions.edges = receptions.edges.filter(
            (edge) => !variables.path || variables.path === edge.pathKey,
        );
        return { data: { meshPacketGroupById: { ...item, evidence } } };
    }
    await withMap(
        desktop,
        async (page) => {
            const filters = page.getByRole("button", { name: "Show filters" });
            await page.locator(`[data-overview-reception="${selected.id}"]`).waitFor();
            await filters.press("Enter");
            await page.getByRole("button", { name: "Observer", exact: true }).press("Enter");
            const option = page.getByRole("checkbox", { name: other.observer.name });
            await option.press("Space");
            await page
                .getByText("Outside current filters or search", { exact: true })
                .waitFor({ state: "attached" });
            assert.equal(new URL(page.url()).searchParams.get("reception"), selected.id);
            assert.equal(new URL(page.url()).searchParams.get("group"), group);
            assert.ok(checkedMembership, "the filtered lookup checked the selected reception");
            assert.ok(await option.isChecked());
            assert.ok(await option.evaluate((el) => document.activeElement === el));
            await page.getByRole("button", { name: "Close filters" }).press("Enter");
            await page.locator(`[data-overview-reception="${selected.id}"]`).waitFor();
            assert.ok(await filters.evaluate((el) => document.activeElement === el));
        },
        undefined,
        {
            search: {
                packetMode: "groups",
                group,
                path: "abc",
                reception: selected.id,
                inspect: "reception",
            },
            readPage: () => registryPage([localRelay]),
            readGroup,
        },
    );
});

test("Map refreshes a returning group once without refitting after Filters, cluster or collapse", async () => {
    const group = mapReceptions[2].sharedPayloadId;
    let overviews = 0;
    let mapPages = 0;
    let observers = 1;
    function readGroup(operation, variables) {
        if (operation === "GroupMapPage") mapPages++;
        if (operation !== "GroupOverview") return filterOptions(operation);
        overviews++;
        const data = mapReceptionResponse(operation, variables);
        const item = data.meshPacketGroupById;
        item.summary = item.full = { ...item.summary, observerCount: observers };
        item.evidence.paths.edges[0].node.possibleRepeatCount = 3 - observers;
        return { data };
    }
    await withMap(
        desktop,
        async (page) => {
            const row = page.locator(`[data-reception-id="${group}"]`);
            const panel = page.locator("[data-overview-group]");
            const filters = page.getByRole("button", { name: "Show filters" });
            const canvas = page.locator(".maplibregl-canvas");
            const check = async (count) => {
                await page.getByText(/3\/3 Rx loaded/).waitFor({ state: "attached" });
                await row
                    .locator(".packet-group-observers", { hasText: String(observers) })
                    .waitFor();
                await panel.getByText(new RegExp(`${3 - observers} possible repeat`)).waitFor();
                assert.equal(overviews, count);
                assert.equal(mapPages, count);
            };
            await row.press("Enter");
            await check(1);
            await page.evaluate(async () => {
                const map = window.workspaceMap;
                const ready = map.once("idle");
                map.jumpTo({ center: [23.9036, 54.8985], zoom: 18 });
                await ready;
            });
            const camera = await readCamera(page);
            await filters.click();
            observers = 2;
            await page.getByRole("button", { name: "Close filters" }).press("Enter");
            await check(2);
            assert.ok(await filters.evaluate((el) => document.activeElement === el));
            assert.deepEqual(await readCamera(page), camera);

            await canvas.press("Enter");
            const cluster = page.getByRole("searchbox", { name: "Search cluster nodes" });
            await cluster.waitFor();
            observers = 1;
            await cluster.press("Escape");
            await check(3);
            assert.ok(await canvas.evaluate((el) => document.activeElement === el));
            assert.deepEqual(await readCamera(page), camera);

            await page.getByRole("button", { name: "Hide nodes" }).click();
            observers = 2;
            await row.press("Enter");
            await check(4);
            assert.deepEqual(await readCamera(page), camera);
            await panel.locator(".group-path").click();
            await page.getByRole("button", { name: "Map layers", exact: true }).click();
            const showAll = page.getByRole("button", { name: "Show all paths" });
            await showAll.waitFor();
            await check(4);
            await filters.click();
            observers = 1;
            await row.press("Enter");
            await check(5);
            assert.ok(await showAll.isVisible());
            assert.deepEqual(await readCamera(page), camera);
        },
        exposeWorkspaceMap,
        {
            search: { packetMode: "groups" },
            center: localCenter,
            readPage: () =>
                registryPage([
                    localRelay,
                    node(2, "Second relay", localCenter),
                    { ...remoteRelay, publicKey: mapReceptions[2].observer.publicKey },
                ]),
            readGroup,
        },
    );
});

function packetSender(socket, id) {
    return (node) =>
        socket.send(
            JSON.stringify({
                type: "next",
                id,
                payload: { data: { meshPacketReceptionProcessed: node } },
            }),
        );
}

test("Map keeps receiving packets through a pan, dock resize and zoom", async () => {
    let send;
    let sequence = 0;
    await withMap(
        { ...desktop, reducedMotion: "no-preference" },
        async (page) => {
            await page
                .getByRole("button", { name: "Live updates" })
                .getByText("Live", { exact: true })
                .waitFor();
            const grip = page.getByRole("separator", { name: "Resize incoming packets" });
            const start = await grip.boundingBox();
            const longitude = await page.evaluate(() => window.workspaceMap.getCenter().lng);
            const drag = async (x, y, dx, dy, whileDragging) => {
                await page.mouse.move(x, y);
                await page.mouse.down();
                for (let step = 1; step <= 12; step++) {
                    send({ ...mapReceptions[0], id: nodeId(++sequence + 30000) });
                    await page.mouse.move(x + (dx * step) / 12, y + (dy * step) / 12);
                    if (step === 6 || step === 12) await whileDragging?.(step);
                }
                await page.mouse.up();
                await page.locator(`[data-reception-id="${nodeId(sequence + 30000)}"]`).waitFor();
            };
            await drag(700, 300, 180, 0);
            await page.waitForFunction(
                (lng) =>
                    !window.workspaceMap.isMoving() && window.workspaceMap.getCenter().lng < lng,
                longitude,
            );
            const camera = await readCamera(page);
            const stage = page.locator(".map-preview-stage");
            const canvas = page.locator(".maplibregl-canvas");
            await addMapCredits(page);
            const credits = page.locator(".maplibregl-ctrl-attrib");
            await credits.waitFor();
            const edgeRelay = page.getByRole("option", { name: /Edge relay/ });
            await edgeRelay.waitFor();
            let midDragHeight;
            await drag(
                start.x + start.width / 2,
                start.y + start.height / 2,
                0,
                -120,
                async (step) => {
                    await page
                        .locator(`[data-reception-id="${nodeId(sequence + 30000)}"]`)
                        .waitFor();
                    assert.ok(Math.abs((await grip.boundingBox()).y - start.y + 10 * step) < 2);
                    const frame = await stage.boundingBox();
                    const surface = await canvas.boundingBox();
                    const attribution = await credits.boundingBox();
                    assert.ok(attribution.y + attribution.height <= frame.y + frame.height + 1);
                    assert.ok(surface.height >= frame.height - 1);
                    assert.ok(
                        Math.abs(surface.y + surface.height / 2 - frame.y - frame.height / 2) < 1,
                    );
                    midDragHeight ??= surface.height;
                    assert.equal(surface.height, midDragHeight, "dragging reuses the map canvas");
                    if (step === 12) await edgeRelay.waitFor({ state: "detached" });
                },
            );
            assert.ok(Math.abs((await grip.boundingBox()).y - start.y + 120) < 2);
            await waitForDockRelease(page);
            await edgeRelay.waitFor({ state: "detached" });
            assert.deepEqual(await readCamera(page), camera);
            const zoom = await page.evaluate(() => window.workspaceMap.getZoom());
            await page.getByRole("button", { name: "Zoom in", exact: true }).click();
            send({ ...mapReceptions[0], id: nodeId(31000) });
            await page.waitForFunction((z) => window.workspaceMap.getZoom() > z + 0.9, zoom);
            await page.locator(`[data-reception-id="${nodeId(31000)}"]`).waitFor();
        },
        exposeWorkspaceMap,
        {
            center: localCenter,
            readPage: () =>
                registryPage([
                    localRelay,
                    node(
                        2,
                        "Edge relay",
                        coordinates(localCenter.longitude, localCenter.latitude + 0.064),
                    ),
                ]),
            onPackets(socket, id) {
                send = packetSender(socket, id);
            },
        },
    );
});

test("Fit all nodes frames the visible map above the packet drawer during and after a drag", async () => {
    const nodes = [node(1, "North", coordinates(24, 56)), node(2, "South", coordinates(24, 54))];
    await withMap(
        desktop,
        async (page) => {
            await waitForMarkers(
                page,
                nodes.map(({ id }) => id),
            );
            const handle = page.getByRole("separator", { name: "Resize incoming packets" });
            const grip = await handle.boundingBox();
            const x = grip.x + grip.width / 2;
            const y = grip.y + grip.height / 2;
            const assertFramed = async () => {
                const { top, bottom, height } = await page.evaluate((nodes) => {
                    const map = window.workspaceMap;
                    const stage = document
                        .querySelector(".map-preview-stage")
                        .getBoundingClientRect();
                    const offset = map.getCanvas().getBoundingClientRect().top - stage.top;
                    const [north, south] = nodes.map(
                        ({ location }) =>
                            offset + map.project([location.longitude, location.latitude]).y,
                    );
                    return { top: north, bottom: stage.height - south, height: stage.height };
                }, nodes);
                assert.ok(
                    top > 15 && bottom > 15,
                    `marker clearance: ${top}px top, ${bottom}px bottom`,
                );
                assert.ok(top + bottom < height / 2, "fit uses the visible height");
            };
            await page.mouse.move(x, y);
            await page.mouse.down();
            await page.mouse.move(x, y - 280, { steps: 8 });
            assert.ok(Math.abs((await handle.boundingBox()).y - grip.y + 280) < 2);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref: "Fit all nodes", action: "press" }] });
            });
            assert.ok(result.ok, result.error?.message);
            assert.equal(await page.locator(".map-workspace-split[data-dragging]").count(), 1);
            await assertFramed();
            const duringDrag = await readCamera(page);
            await page.mouse.move(x, y - 440, { steps: 4 });
            await page.mouse.up();
            await page.getByRole("button", { name: "Fit all nodes", exact: true }).click();
            await waitForDockRelease(page);
            assert.ok((await readCamera(page)).zoom < duringDrag.zoom);
            await assertFramed();
            const fitted = await readCamera(page);
            const resized = await handle.boundingBox();
            await page.mouse.move(x, resized.y + resized.height / 2);
            await page.mouse.down();
            await page.mouse.move(x, y, { steps: 6 });
            assert.ok((await handle.boundingBox()).y > resized.y + 400);
            await page.keyboard.press("Escape");
            await waitForDockRelease(page);
            await page.mouse.up();
            assert.ok(Math.abs((await handle.boundingBox()).y - resized.y) < 2);
            assert.deepEqual(await readCamera(page), fitted);
            await assertFramed();
        },
        async (page) => {
            await enableMapAgent(page);
            await exposeWorkspaceMap(page);
        },
        { center: localCenter, readPage: () => registryPage(nodes) },
    );
});

test("enlarging the packet drawer near the north edge of the map does not shift the camera", async () => {
    await withMap(
        desktop,
        async (page) => {
            await page.evaluate(() => {
                window.workspaceMap.jumpTo({ center: [24, 74], zoom: 2 });
            });
            const before = await readCamera(page);
            const grip = await page
                .getByRole("separator", { name: "Resize incoming packets" })
                .boundingBox();
            const x = grip.x + grip.width / 2;
            await page.mouse.move(x, grip.y + grip.height / 2);
            await page.mouse.down();
            await page.mouse.move(x, grip.y - 120, { steps: 6 });
            assert.deepEqual(await readCamera(page), before);
            await page.mouse.up();
            await waitForDockRelease(page);
            assert.deepEqual(await readCamera(page), before);
        },
        exposeWorkspaceMap,
        { center: localCenter, readPage: () => registryPage([localRelay]) },
    );
});

test("Live draws only new packet routes, clears on pause and reports socket loss", async () => {
    let send, socket;
    const incoming = (n) => {
        const route = mapReceptions[4];
        return {
            ...route,
            id: nodeId(n),
            pathAssessment: {
                ...route.pathAssessment,
                hops: route.pathAssessment.hops.map((hop, i) => ({
                    ...hop,
                    outcome: n === 205 && i === 2 ? "AMBIGUOUS" : "RESOLVED",
                    selectedCandidate: { nodeId: nodeId([1, 37, 70][i]) },
                })),
            },
        };
    };
    await withMap(
        { ...desktop, reducedMotion: "no-preference" },
        async (page) => {
            const toggle = page.getByRole("button", { name: "Live updates" });
            await toggle.getByText("Live", { exact: true }).waitFor();
            const overlay = page.locator("canvas[data-live-flow]");
            await overlay.waitFor();
            const routes = () => page.evaluate(() => [...new Set(window.flow.map((f) => f.route))]);
            const waitForHead = (id) =>
                page.waitForFunction(
                    (route) => window.flow.find((f) => f.route === route && f.kind === "head"),
                    `${id}:0`,
                );
            const cleared = () => page.waitForFunction(() => window.flow.length === 0);
            await page.evaluate(() => {
                window.flow = [];
                document.addEventListener("map-live-flow-rendered", ({ detail }) => {
                    window.flow = detail;
                });
                const source = window.workspaceMap.getSource("preview-flow");
                const write = source.setData.bind(source);
                window.flowWrites = 0;
                source.setData = (...args) => {
                    window.flowWrites++;
                    return write(...args);
                };
            });
            send({ ...mapReceptions[0], id: nodeId(206) });
            send({ ...mapReceptions[1], id: nodeId(207) });
            send({ ...incoming(208), region: { code: "VNO" } });
            const excluded = incoming(209);
            excluded.pathAssessment.status = "POLICY_EXCLUDED";
            send(excluded);
            send(incoming(201));
            const head = await waitForHead(nodeId(201));
            assert.ok(!(await routes()).includes(`${nodeId(209)}:0`));
            await page.waitForFunction(
                ({ route, cx }) =>
                    window.flow.some((f) => f.route === route && f.kind === "head" && f.cx !== cx),
                head,
            );
            const zoomPaints = await overlay.evaluate(async (canvas) => {
                const map = window.workspaceMap;
                const frames = new Set();
                const ctx = canvas.getContext("2d");
                const drawImage = ctx.drawImage;
                let viewportCopies = 0;
                ctx.drawImage = function (source, ...args) {
                    if (
                        map.isZooming() &&
                        source.width === canvas.width &&
                        source.height === canvas.height
                    )
                        viewportCopies++;
                    return drawImage.call(this, source, ...args);
                };
                let paints = 0;
                const record = () => {
                    if (!map.isZooming()) return;
                    frames.add(document.timeline.currentTime);
                    paints++;
                };
                canvas.addEventListener("map-live-flow-rendered", record);
                const done = map.once("zoomend");
                map.zoomTo(map.getZoom() + 1, { duration: 400 });
                await done;
                canvas.removeEventListener("map-live-flow-rendered", record);
                ctx.drawImage = drawImage;
                return { paints, frames: frames.size, viewportCopies };
            });
            assert.ok(zoomPaints.frames > 1);
            assert.equal(
                zoomPaints.paints,
                zoomPaints.frames,
                "one live overlay paint per zoom frame",
            );
            assert.equal(zoomPaints.viewportCopies, 0, "no full-canvas mask copies while zooming");
            // Mouse moves can arrive less often than animation frames on a fast display.
            const pan = await page.evaluate(async () => {
                const map = window.workspaceMap;
                const canvas = map.getCanvas();
                const frame = () => new Promise(requestAnimationFrame);
                const mouse = (type, x, y) =>
                    canvas.dispatchEvent(
                        new MouseEvent(type, {
                            view: window,
                            bubbles: true,
                            clientX: x,
                            clientY: y,
                            buttons: type === "mouseup" ? 0 : 1,
                        }),
                    );
                let drags = 0;
                const count = () => drags++;
                const paints = [];
                const record = () => paints.push(document.timeline.currentTime);
                document.addEventListener("map-live-flow-rendered", record);
                map.on("drag", count);
                mouse("mousedown", 850, 300);
                const offsets = [];
                // Change both axes every frame, with occasional gaps between inputs.
                for (let step = 1; step <= 16; step++) {
                    if (step % 4 === 1) {
                        await frame();
                        await frame();
                    }
                    const angle = (step * Math.PI) / 8;
                    mouse("mousemove", 750 + 100 * Math.cos(angle), 300 + 100 * Math.sin(angle));
                    await frame();
                    const start = map.project([21.14, 55.71]);
                    const trail = window.flow.find((shape) => shape.kind === "trail");
                    offsets.push(Math.hypot(trail.x1 - start.x, trail.y1 - start.y));
                }
                const held = paints.length;
                for (let i = 0; i < 6; i++) await frame();
                document.removeEventListener("map-live-flow-rendered", record);
                mouse("mouseup", 850, 300);
                map.off("drag", count);
                return { drags, offsets, paints, held };
            });
            assert.ok(pan.drags > 1);
            assert.ok(Math.max(...pan.offsets) < 1, `Trail lagged behind drag: ${pan.offsets}`);
            assert.equal(pan.paints.length, new Set(pan.paints).size);
            assert.ok(pan.paints.length > pan.held + 1, "playback continues while holding still");
            send({ ...incoming(204), pathAssessment: null });
            await toggle.click();
            await page.getByRole("button", { name: /^Live updates/, pressed: false }).waitFor();
            await cleared();
            send(incoming(202));
            const raw = await page.evaluateHandle(
                async () => (await import("/src/receptions/live-receptions.ts")).liveReceptions,
            );
            await page.waitForFunction(({ raw, id }) => raw.getState().receptions[0]?.id === id, {
                raw,
                id: nodeId(202),
            });
            await toggle.click();
            await page.locator('[data-feed-status="resumed"]').waitFor();
            await page.locator('[data-feed-status="paused"]').waitFor();
            send(incoming(203));
            await waitForHead(nodeId(203));
            assert.deepEqual(await routes(), [`${nodeId(203)}:0`]);
            assert.equal(await page.locator(`[data-reception-id="${nodeId(202)}"]`).count(), 0);
            // Fill the renderer while the first packet is still travelling to Helsinki.
            for (let i = 0; i < 6; i++) send(incoming(210 + i));
            await page.waitForFunction((id) => {
                const target = window.workspaceMap.project([24.95, 60.17]);
                return window.flow.some(
                    ({ route, kind, cx, cy }) =>
                        route === `${id}:0` &&
                        kind === "arrival" &&
                        Math.hypot(cx - target.x, cy - target.y) < 1,
                );
            }, nodeId(203));
            const travelling = await routes();
            assert.equal(travelling.length, 6);
            assert.ok(!travelling.includes(`${nodeId(215)}:0`));
            send(incoming(216));
            await page.waitForFunction(({ raw, id }) => raw.getState().receptions[0]?.id === id, {
                raw,
                id: nodeId(216),
            });
            await page.emulateMedia({ reducedMotion: "reduce" });
            await cleared();
            send(incoming(205));
            await page.waitForFunction(() => window.flow.some((f) => f.kind === "trail"));
            assert.deepEqual(await routes(), [`${nodeId(205)}:0`]);
            assert.deepEqual(await page.evaluate(() => window.flow.map((f) => f.kind)), [
                "trail",
                "arrival",
            ]);
            await page.evaluate(() => {
                window.workspaceMap.jumpTo({ center: [23, 55], zoom: 7 });
            });
            await page.setViewportSize({ width: 1300, height: 900 });
            await page.waitForFunction(() => {
                const map = window.workspaceMap;
                const canvas = map.getCanvas();
                const overlay = document.querySelector("canvas[data-live-flow]");
                const target = map.project([23.9, 54.9]);
                const ring = window.flow.find((f) => f.kind === "arrival");
                return (
                    ring &&
                    overlay.width === canvas.width &&
                    overlay.height === canvas.height &&
                    Math.hypot(ring.cx - target.x, ring.cy - target.y) < 1
                );
            });
            const painted = () =>
                overlay.evaluate((canvas) =>
                    canvas
                        .getContext("2d")
                        .getImageData(0, 0, canvas.width, canvas.height)
                        .data.some((value) => value !== 0),
                );
            assert.equal(await painted(), true);
            // Zoom in until the start of the route is far outside the viewport.
            // Bound actual raster work, not the diagnostic route geometry.
            await overlay.evaluate((canvas) => {
                const ctx = canvas.getContext("2d");
                window.trailPoints = [];
                for (const name of ["moveTo", "lineTo"]) {
                    const draw = ctx[name].bind(ctx);
                    ctx[name] = (x, y) => {
                        window.trailPoints.push([x, y]);
                        draw(x, y);
                    };
                }
                window.workspaceMap.jumpTo({ center: [23.9, 54.9], zoom: 13 });
            });
            await page.waitForFunction(() => window.trailPoints.length >= 2);
            assert.ok(
                await overlay.evaluate((canvas) =>
                    window.trailPoints.every(
                        ([x, y]) =>
                            x >= -8 &&
                            x <= canvas.clientWidth + 8 &&
                            y >= -8 &&
                            y <= canvas.clientHeight + 8,
                    ),
                ),
            );
            assert.equal(await painted(), true);
            // Sample the middle of dashes and gaps back from the onscreen arrival.
            // The phase starts at the original, now offscreen, route origin.
            const dashPairs = await overlay.evaluate((canvas) => {
                const { x1, y1, x2, y2 } = window.flow.find((shape) => shape.kind === "trail");
                const length = Math.hypot(x2 - x1, y2 - y1);
                const { width, height } = canvas;
                const pixels = canvas.getContext("2d").getImageData(0, 0, width, height).data;
                const alpha = (distance) => {
                    const x = x1 + ((x2 - x1) * distance) / length;
                    const y = y1 + ((y2 - y1) * distance) / length;
                    const col = Math.floor((x * width) / canvas.clientWidth);
                    const row = Math.floor((y * height) / canvas.clientHeight);
                    return pixels[(row * width + col) * 4 + 3];
                };
                const end = Math.floor(length / 10.5);
                let pairs = 0;
                for (let i = end - 20; i < end - 10; i++) {
                    if (alpha(i * 10.5 + 3) > 100 && alpha(i * 10.5 + 8.25) < 40) pairs++;
                }
                return pairs;
            });
            assert.ok(dashPairs >= 9, `Expected aligned trail dashes, saw ${dashPairs}/10`);
            await socket.close({ code: 4000, reason: "Interrupted" });
            await page.getByRole("button", { name: /Live updates.*Disconnected/i }).waitFor();
            await cleared();
            assert.equal(await painted(), false);
            assert.equal(await page.evaluate(() => window.flowWrites), 0);
        },
        exposeWorkspaceMap,
        {
            search: { regionCodes: JSON.stringify(["KUN"]) },
            onPackets(connection, id) {
                socket = connection;
                send = packetSender(socket, id);
            },
        },
    );
});

test("Map publishes standalone packets and group hearings together and keeps admitted rows on pause", async (t) => {
    let send;
    const reads = [];
    const group = mapReceptions[2].sharedPayloadId;
    await withMap(
        desktop,
        async (page) => {
            const row = page.locator(`tr[data-reception-id="${group}"] time`);
            await row.waitFor();
            const live = await page.evaluateHandle(async () => {
                const { liveReceptions } = await import("/src/receptions/live-receptions.ts");
                return liveReceptions;
            });
            const hearing = async (index, standalone = false) => {
                const { id, arrivedAt } = mapReceptions[index];
                send(standalone ? mapReceptions[index] : { ...mapReceptions[2], id, arrivedAt });
                // Poll outside the paused browser clock so a missing event times out.
                await t.waitFor(async () =>
                    assert.equal(
                        await live.evaluate((store) => store.getState().receptions[0]?.id),
                        id,
                    ),
                );
            };
            const toggle = page.getByRole("button", { name: /^Live updates/ });
            await toggle.getByText("Live", { exact: true }).waitFor();
            await page.clock.pauseAt(new Date("2026-11-20T14:01:00Z"));
            // First delivery also opens the immediate live-status boundary.
            await hearing(2);
            await page.clock.runFor(200);
            const initial = await row.getAttribute("datetime");
            const standalone = (index) =>
                page.locator(`tr[data-reception-id="${mapReceptions[index].id}"]`);
            await hearing(5, true);
            await page.clock.runFor(50);
            assert.equal(await standalone(5).count(), 0);
            await page.clock.runFor(100);
            await standalone(5).waitFor();
            await hearing(7);
            await hearing(9);
            await hearing(6, true);
            await page.clock.runFor(50);
            assert.equal(await row.getAttribute("datetime"), initial);
            assert.equal(await standalone(6).count(), 0);
            await hearing(8);
            await page.clock.runFor(100);
            await standalone(6).waitFor();
            await page
                .locator(
                    `tr[data-reception-id="${group}"] time[datetime="${mapReceptions[9].arrivedAt}"]`,
                )
                .waitFor();
            await hearing(11);
            await hearing(10, true);
            await toggle.press("Enter");
            await page.locator('[data-feed-status="paused"]').waitFor();
            await hearing(12);
            await hearing(13, true);
            await page.clock.runFor(200);
            assert.equal(await row.getAttribute("datetime"), mapReceptions[11].arrivedAt);
            assert.equal(await standalone(10).count(), 1);
            assert.equal(await standalone(13).count(), 0);
            await toggle.press("Enter");
            await page.locator('[data-feed-status="resumed"]').waitFor();
            reads.length = 0;
            // Known groups update locally, even after the former reconciliation interval.
            for (const index of [14, 16, 17, 18]) {
                await hearing(index);
                await page.clock.runFor(800);
                assert.deepEqual(reads, []);
                assert.equal(await row.getAttribute("datetime"), mapReceptions[index].arrivedAt);
            }
            await hearing(19);
            await page.clock.runFor(1150);
            await hearing(15, true);
            await page.clock.runFor(100);
            await page.clock.fastForward(31000);
            await page.clock.runFor(1500);
            assert.deepEqual(reads, []);
            assert.equal(await row.getAttribute("datetime"), mapReceptions[19].arrivedAt);
            await standalone(15).waitFor();
            assert.equal(await standalone(13).count(), 0);
        },
        (page) => page.clock.install({ time: new Date("2026-11-20T14:00:00Z") }),
        {
            search: { packetMode: "groups" },
            center: localCenter,
            readPage: () => registryPage([localRelay]),
            readGroup(operation) {
                reads.push(operation);
            },
            onPackets(socket, id) {
                send = packetSender(socket, id);
            },
        },
    );
});

test("Map admits new groups locally and fetches evidence only on selection", async () => {
    const parent = mapReceptionResponse("PacketGroup", {}).meshPacketGroupById;
    const added = { ...parent, id: nodeId(820), displayAlias: "G-000820" };
    let send;
    const reads = [];
    await withMap(
        desktop,
        async (page) => {
            await page
                .getByRole("button", { name: /^Live updates/ })
                .getByText("Live", { exact: true })
                .waitFor();
            reads.length = 0;
            send(mapReceptions[3]);
            send({
                ...mapReceptions[2],
                sharedPayloadId: added.id,
                packet: { ...mapReceptions[2].packet, displayAlias: "WIRE", sharedPayload: added },
            });
            send({ ...mapReceptions[4], sharedPayloadId: added.id });
            const row = (id) => page.locator(`tr[data-reception-id="${id}"]`);
            send(mapReceptions[5]);
            send(mapReceptions[6]);
            await row(mapReceptions[6].id).waitFor();
            await row(added.id).getByText(added.displayAlias, { exact: true }).waitFor();
            assert.equal(
                await row(added.id).locator(".packet-group-observers").textContent(),
                "≥2",
            );
            assert.equal(await row(added.id).locator(".packet-group-paths").textContent(), "≥1");
            assert.deepEqual(reads, []);
            for (const id of [parent.id, added.id, mapReceptions[5].id, mapReceptions[6].id])
                assert.equal(await row(id).count(), 1);
            await row(added.id).press("Enter");
            await row(added.id)
                .locator(".packet-group-observers")
                .filter({ hasText: /^3$/ })
                .waitFor();
            await row(added.id).getByText(added.displayAlias).waitFor();
            assert.equal(reads.filter((name) => name === "GroupOverview").length, 1);
        },
        undefined,
        {
            search: { packetMode: "groups" },
            center: localCenter,
            readPage: () => registryPage([localRelay]),
            readGroup(operation, variables) {
                reads.push(operation);
                if (operation === "GroupOverview") {
                    const data = mapReceptionResponse(operation, variables);
                    return {
                        data: { meshPacketGroupById: { ...data.meshPacketGroupById, ...added } },
                    };
                }
            },
            onPackets(socket, id) {
                send = packetSender(socket, id);
            },
        },
    );
});

test("Map group browsing keeps the action bar, facts and sections in place while evidence loads", async () => {
    const first = mapReceptionResponse("PacketGroup", {}).meshPacketGroupById;
    const second = { ...first, id: nodeId(810), displayAlias: "G-000003" };
    const release = Promise.withResolvers();
    await withMap(
        { viewport: { width: 1440, height: 600 } },
        async (page) => {
            await page.locator(`[data-reception-id="${first.id}"]`).press("Enter");
            const inspector = page.locator("[data-overview-group]");
            await inspector.getByRole("button", { name: /KUN, 3 receptions/ }).waitFor();
            const geometry = () =>
                inspector.evaluate((element) => {
                    const top = (selector) =>
                        element.querySelector(selector)?.getBoundingClientRect().top;
                    return {
                        code: top(".packet-identity-line"),
                        regions: top(".group-regions"),
                        paths: top(".group-observations"),
                        scroll: element.scrollTop,
                    };
                });
            await inspector.evaluate((element) => {
                element.scrollTop = 24;
            });
            const before = await geometry();
            assert.equal(before.scroll, 24);
            const next = page.getByRole("button", { name: "Next", exact: true });
            const arrow = await next.boundingBox();
            try {
                await next.click();
                await page.locator(`[data-overview-group="${second.id}"]`).waitFor();
                assert.deepEqual(await next.boundingBox(), arrow);
                assert.deepEqual(await geometry(), before, "pending group");
            } finally {
                release.resolve();
            }
            await inspector.getByRole("button", { name: /KUN, 3 receptions/ }).waitFor();
            assert.deepEqual(await geometry(), before, "loaded group");
            await next.press("ArrowUp");
            await page.locator(`[data-overview-group="${first.id}"]`).waitFor();
            assert.deepEqual(await geometry(), before, "previous group");
            await page.getByRole("button", { name: "Back to node list" }).click();
            await page.getByRole("heading", { name: "Visible nodes", level: 2 }).waitFor();
            assert.equal(new URL(page.url()).searchParams.has("group"), false);
        },
        undefined,
        {
            search: { packetMode: "groups" },
            async readGroup(operation, variables) {
                if (operation === "PacketGroupHistory")
                    return { data: { meshPacketGroups: receptionConnection([first, second]) } };
                if (operation !== "GroupOverview" || variables.id !== second.id) return;
                await release.promise;
                const { evidence } = mapReceptionResponse(operation, variables).meshPacketGroupById;
                return { data: { meshPacketGroupById: { ...second, evidence } } };
            },
        },
    );
});

test("Map groups preserve segment provenance, bounded coverage, selection and camera across live updates", async () => {
    const relayNodes = [
        node(1, "A", coordinates(23, 54.1)),
        node(2, "B", coordinates(23.2, 54.2)),
        node(3, "C", coordinates(23.2, 54)),
        node(4, "D", coordinates(23.4, 54.1)),
    ];
    const groupId = mapReceptions[2].sharedPayloadId;
    const histories = ["ABD", "ABD", "ABD", "ABD", "ACD", "ACD", "ACD", "AB", "AB", "", ""].map(
        (key, i) => {
            const hops = [...key].map((prefix, position) => ({
                position,
                prefix,
                outcome: "RESOLVED",
                selectedCandidate: { nodeId: relayNodes.find((n) => n.name === prefix).id },
            }));
            const base = mapReceptions[2];
            return {
                pathKey: key || "empty",
                matchesSelection: i < 7,
                node: {
                    ...base,
                    id: mapReceptions[i + 2].id,
                    observer: { ...base.observer, name: `Listener ${i}` },
                    packet: { ...base.packet, pathHops: hops },
                    pathAssessment: { ...base.pathAssessment, hops },
                },
            };
        },
    );
    const calls = [];
    let fail = true;
    const readGroup = (operation, v) => {
        if (!operation.includes("Group")) return;
        calls.push({ operation, ...v });
        const base = mapReceptionResponse("PacketGroup", {}).meshPacketGroupById;
        const item = {
            ...base,
            summary: { ...base.summary, receptionCount: 7, pathCount: 2 },
            full: { ...base.full, receptionCount: histories.length, pathCount: 4 },
        };
        if (operation === "PacketGroupHistory")
            return { data: { meshPacketGroups: receptionConnection([item]) } };
        if (operation === "GroupMapAssessments") {
            if (fail && v.id === histories[0].node.id) {
                fail = false;
                return { errors: [{ message: "Temporary assessment failure" }] };
            }
            const find = (id) => histories.find((edge) => edge.node.id === id)?.node;
            return { data: { first: find(v.id), second: v.pair ? find(v.second) : undefined } };
        }
        const all = v.scope === "FULL";
        const rows = all ? histories : histories.slice(0, 7);
        const keys = [...new Set(rows.map((edge) => edge.pathKey))];
        const filtered = rows.filter(
            (edge) =>
                (!v.path || edge.pathKey === v.path) &&
                (!v.reception || edge.node.id === v.reception),
        );
        const more = operation === "GroupMapPage" && all && !v.path && !v.after;
        const evidence = {
            paths: receptionConnection(
                keys.map((key) => ({
                    key,
                    receptionCount: rows.filter((edge) => edge.pathKey === key).length,
                    possibleRepeatCount: 0,
                    path: {
                        kind: "FLOOD_HISTORY",
                        prefixWidth: "ONE_BYTE",
                        prefixes: key === "empty" ? [] : [...key],
                    },
                })),
            ),
            regions: receptionConnection([]),
            observers: receptionConnection([]),
            receptions: {
                edges: more ? filtered.slice(0, 7) : v.after ? filtered.slice(7) : filtered,
                pageInfo: { hasNextPage: more, endCursor: more ? "rest" : null },
            },
        };
        return { data: { meshPacketGroupById: { ...item, evidence } } };
    };
    await withMap(
        { ...desktop, colorScheme: "light" },
        async (page) => {
            await assertThreeRowDock(page);
            const row = page.locator(`[data-reception-id="${groupId}"]`);
            await row.press("Enter");
            const inspector = page.locator("[data-overview-group]");
            await inspector.getByText("Observations").waitFor();
            await inspector.getByRole("link", { name: "View in Packets" }).waitFor();
            assert.equal(
                await inspector.locator(".map-group-tools, .map-path-geography").count(),
                0,
            );
            const layers = page.getByRole("button", { name: "Map layers", exact: true });
            await layers.click();
            const panel = page.getByRole("region", { name: "Packet geography" });
            await panel.getByText("Couldn’t load map evidence.").waitFor();
            await panel.getByRole("button", { name: "Retry loading map evidence" }).click();
            assert.equal(
                await inspector.getByRole("radiogroup", { name: "Group evidence" }).count(),
                0,
            );
            await page.waitForFunction(() => window.renderedMap.strongPathIds.length === 4);
            const branchColors = () =>
                page.evaluate(() => {
                    const lines = window.workspaceMap.queryRenderedFeatures({
                        layers: ["preview-path", "preview-path-weak"],
                    });
                    return Object.fromEntries(
                        lines.map(({ properties, layer }) => [
                            properties.previewId,
                            layer.paint["line-color"],
                        ]),
                    );
                });
            const ab = `${nodeId(1)}>${nodeId(2)}`;
            const ac = `${nodeId(1)}>${nodeId(3)}`;
            const bd = `${nodeId(2)}>${nodeId(4)}`;
            const cd = `${nodeId(3)}>${nodeId(4)}`;
            const observations = inspector.locator(".group-path");
            const firstDot = observations.first().locator(".group-path-dot");
            assert.equal(await firstDot.getAttribute("aria-hidden"), "true");
            assert.equal((await firstDot.boundingBox()).width, 7);
            const dots = () =>
                observations
                    .locator(".group-path-dot")
                    .evaluateAll((nodes) =>
                        nodes.map((dot) => getComputedStyle(dot).backgroundColor),
                    );
            const rgb = ({ r, g, b }) =>
                `rgb(${[r, g, b].map((v) => Math.round(v * 255)).join(", ")})`;
            const blank = "rgba(0, 0, 0, 0)";
            const colors = await branchColors();
            assert.ok(colors[ab] && colors[ac]);
            assert.notDeepEqual(colors[ab], colors[ac], "diverging paths use distinct colors");
            assert.deepEqual(colors[ab], colors[bd]);
            assert.deepEqual(colors[ac], colors[cd]);
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            for (const theme of ["Dark", "Light"]) {
                await page.getByRole("radio", { name: theme, exact: true }).click();
                await page
                    .locator(`.map-preview[data-map-theme="${theme.toLowerCase()}"]`)
                    .waitFor();
                await page.evaluate(async () => {
                    const map = window.workspaceMap;
                    const ready = map.once("idle");
                    map.triggerRepaint();
                    await ready;
                });
                const themed = await branchColors();
                assert.ok(themed[ab] && themed[ac]);
                assert.notDeepEqual(themed[ab], themed[ac], `separate branches in ${theme}`);
                assert.deepEqual(await dots(), [rgb(themed[ab]), rgb(themed[ac]), blank, blank]);
                if (theme === "Light") assert.deepEqual(themed, colors);
            }
            await layers.click();
            await panel.getByText(/Partial map evidence.*7\/11/).waitFor();
            assert.ok(!calls.some((call) => call.after));
            await panel.getByText("Load more map evidence").click();
            await panel.getByText(/11\/11 Rx loaded/).waitFor();
            await page.waitForFunction(() =>
                window.workspaceMap
                    .queryRenderedFeatures({ layers: ["preview-path"] })
                    .some(({ properties }) => properties.branch === -1),
            );
            const loaded = await branchColors();
            assert.notDeepEqual(loaded[ab], colors[ab], "a newly shared trunk is neutral");
            assert.deepEqual(loaded[bd], colors[bd]);
            assert.deepEqual(loaded[ac], colors[ac]);
            const allDots = await dots();
            assert.deepEqual(allDots.slice(0, 2), [rgb(loaded[bd]), rgb(loaded[ac])]);
            assert.notEqual(allDots[2], blank);
            assert.equal(allDots[3], blank);
            await observations.nth(1).click();
            await page.waitForFunction(() => window.renderedMap.pathIds.length === 2);
            assert.deepEqual(await branchColors(), { [ac]: colors[ac], [cd]: colors[cd] });
            assert.deepEqual(await dots(), allDots);
            await observations.first().click();
            await page.waitForFunction((id) => window.renderedMap.pathIds.includes(id), ab);
            assert.deepEqual(await branchColors(), { [ab]: colors[ab], [bd]: colors[bd] });
            await observations.first().click();
            await page.waitForFunction(() => window.renderedMap.pathIds.length === 4);
            assert.deepEqual(await branchColors(), loaded);
            await panel.getByText("Segments", { exact: true }).click();
            const segment = panel.getByRole("button", { name: /A → B.*6 Rx/ });
            await segment.press("Enter");
            const supporters = panel.locator("button.group-reception");
            assert.equal(await supporters.count(), 6);
            await supporters.first().press("Enter");
            await page.locator(`[data-overview-reception="${histories[0].node.id}"]`).waitFor();
            const packetsLink = page.getByRole("link", { name: "View in Packets" });
            const destination = new URL(await packetsLink.getAttribute("href"), origin);
            assert.equal(destination.pathname, "/packets");
            assert.equal(destination.searchParams.get("group"), groupId);
            assert.equal(destination.searchParams.get("reception"), histories[0].node.id);
            assert.equal(destination.searchParams.get("inspect"), "reception");
            await page.getByRole("button", { name: "Back to group overview" }).press("Enter");
            await supporters.first().waitFor();
            assert.ok(await supporters.first().evaluate((el) => document.activeElement === el));
            await panel.getByText("Paths", { exact: true }).first().click();
            await page.waitForFunction(() => window.renderedMap.pathIds.length === 2);
            assert.deepEqual(await branchColors(), { [ab]: colors[ab], [bd]: colors[bd] });
            await page.evaluate(() => window.workspaceMap.jumpTo({ zoom: 3, center: [5, 60] }));
            await panel.getByRole("button", { name: "Fit", exact: true }).click();
            await page.waitForFunction(
                () => window.workspaceMap.getZoom() > 3 && !window.workspaceMap.isMoving(),
            );
            await page.evaluate(() =>
                window.workspaceMap.jumpTo({ zoom: 8, center: [23.12, 54.1] }),
            );
            const camera = await readCamera(page);
            const prior = calls.length;
            await page.evaluate(
                async (row) =>
                    (await import("/src/receptions/live-receptions.ts")).retainLiveReception(row),
                { ...mapReceptions[3], id: nodeId(301) },
            );
            await page.waitForTimeout(1500);
            await panel.getByText(/11\/11 Rx loaded/).waitFor();
            assert.deepEqual(await readCamera(page), camera);
            assert.equal(new URL(page.url()).searchParams.get("path"), "ABD");
            assert.deepEqual(calls.slice(prior), []);
            await page.setViewportSize({ width: 390, height: 844 });
            await panel.getByRole("button", { name: "Show all paths" }).waitFor();
            assert.ok(await panel.evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
            await inspector.waitFor({ state: "hidden" });
            const beforeReopen = calls.length;
            const reopened = page.waitForResponse(
                (response) =>
                    response.url() === `${origin}/graphql` &&
                    response.request().postDataJSON().operationName === "GroupOverview",
            );
            await page.getByRole("button", { name: "Show nodes" }).click();
            await reopened;
            await inspector.waitFor();
            await panel.waitFor({ state: "hidden" });
            assert.equal(
                calls.slice(beforeReopen).filter((call) => call.operation === "GroupOverview")
                    .length,
                1,
            );
            await inspector.getByRole("button", { name: /^Direct\b/ }).click();
            await page.waitForURL(
                (url) =>
                    url.searchParams.get("path") === "empty" && !url.searchParams.has("reception"),
            );
            await layers.click();
            await page.waitForFunction(() => window.renderedMap.pathIds.length === 0);
            await panel.getByText("Segments", { exact: true }).click();
            await panel.getByText("No mappable segments in the loaded evidence.").waitFor();
            await panel.getByText("Show all paths").click();
            await page.waitForURL(
                (url) => !url.searchParams.has("path") && !url.searchParams.has("reception"),
            );
            await page.waitForFunction(() => window.renderedMap.pathIds.length === 4);
            await segment.waitFor();
            const beforeInsert = calls.length;
            const extra = { ...histories[0], node: { ...histories[0].node, id: nodeId(302) } };
            histories.unshift(extra);
            await page.evaluate(
                async (row) =>
                    (await import("/src/receptions/live-receptions.ts")).retainLiveReception(row),
                extra.node,
            );
            await page.waitForTimeout(1500);
            assert.deepEqual(calls.slice(beforeInsert), []);
            await panel.getByText(/11\/11 Rx loaded/).waitFor();
            await page.getByRole("button", { name: "Show nodes" }).click();
            await layers.click();
            await panel.getByText(/12\/12 Rx loaded/).waitFor();
            assert.deepEqual(
                calls
                    .slice(beforeInsert)
                    .filter((call) => call.operation === "GroupMapAssessments")
                    .map((call) => [call.id, call.pair]),
                [[extra.node.id, false]],
            );
            await panel.getByText("Paths", { exact: true }).first().click();
            await page.getByRole("button", { name: "Show nodes" }).click();
            assert.equal(
                await inspector
                    .getByRole("button", { name: /^Direct\b/ })
                    .getAttribute("aria-expanded"),
                "false",
            );
            assert.ok(calls.filter((call) => call.scope).every((call) => call.scope === "FULL"));
            await page.waitForURL(
                (url) => !url.searchParams.has("path") && !url.searchParams.has("evidence"),
            );
            await page.waitForFunction(() => window.renderedMap.strongPathIds.length > 0);
        },
        exposeWorkspaceMap,
        {
            search: { packetMode: "groups" },
            readPage: () => registryPage(relayNodes),
            readGroup,
        },
    );
});

test("the Map diagnostics banner tracks zoom and center only when requested", async () => {
    await withMap(
        desktop,
        async (page) => {
            await page
                .getByText("Zoom: 11.00 · Center: 54.89850, 23.90360", { exact: true })
                .waitFor();
            await page.getByRole("button", { name: "Zoom in", exact: true }).press("Enter");
            await page
                .getByText("Zoom: 12.00 · Center: 54.89850, 23.90360", { exact: true })
                .waitFor();
            await page.evaluate(() => window.workspaceMap.setZoom(15.75));
            await page
                .getByText("Zoom: 15.75 · Center: 54.89850, 23.90360", { exact: true })
                .waitFor();
            await page.evaluate(() => window.workspaceMap.panTo([23.91234, 54.92345]));
            await page
                .getByText("Zoom: 15.75 · Center: 54.92345, 23.91234", { exact: true })
                .waitFor();

            await page.goto(`${origin}/map`);
            await page.locator('.map-preview[data-map-state="ready"]').waitFor();
            assert.equal(await page.getByText(/^Zoom: \d/).count(), 0);
        },
        exposeWorkspaceMap,
        { center: localCenter, readPage: () => registryPage([localRelay]) },
    );
});

for (const reducedMotion of ["reduce", "no-preference"]) {
    test(`low-zoom route stays geographic when fitting and panning (${reducedMotion})`, () =>
        checkLowZoomPacketRoute(reducedMotion));
}

async function checkLowZoomPacketRoute(reducedMotion) {
    const reception = mapReceptions[2];
    const nearby = node(2, "Nearby relay", coordinates(23.9176, 54.9));
    const last = node(3, "Last relay", coordinates(25, 55));
    await withMap(
        { ...desktop, reducedMotion },
        async (page) => {
            const canvas = page.getByLabel("Node map", { exact: true });
            const zoomOut = page.getByRole("button", { name: "Zoom out", exact: true });
            for (let zoom = 10; zoom >= 5; zoom--) {
                await zoomOut.click();
                await page.waitForFunction(
                    (zoom) =>
                        window.workspaceMap.getZoom() === zoom && !window.workspaceMap.isMoving(),
                    zoom,
                );
            }
            assert.equal(await page.locator(".map-overlap-stack").count(), 0);
            const camera = await readCamera(page);
            if (reducedMotion === "reduce")
                await page.getByRole("separator", { name: "Resize map sidebar" }).press("End");
            const trackOverlap = () =>
                page.evaluate((id) => {
                    const map = window.workspaceMap;
                    const states = [];
                    const zooms = new Set();
                    const sample = () => {
                        zooms.add(map.getZoom());
                        const stacked = Boolean(document.querySelector(".map-overlap-stack"));
                        const geographicHop = map
                            .queryRenderedFeatures({ layers: ["preview-hop-number"] })
                            .some(({ properties }) => properties.previewId === id);
                        const state = `${stacked ? "stack" : "no stack"}${geographicHop ? " + geographic hop" : ""}`;
                        if (states.at(-1) !== state) states.push(state);
                    };
                    const observer = new MutationObserver(sample);
                    observer.observe(map.getContainer().parentElement, {
                        childList: true,
                        subtree: true,
                    });
                    map.on("render", sample);
                    sample();
                    window.stopTrackingOverlap = () => {
                        observer.disconnect();
                        map.off("render", sample);
                        return { states, zooms: [...zooms] };
                    };
                }, localRelay.id);
            const readOverlap = () => page.evaluate(() => window.stopTrackingOverlap());

            await trackOverlap();
            const packetRow = page.locator(`[data-reception-id="${reception.id}"]`);
            if (reducedMotion === "no-preference") await packetRow.press("Enter");
            else await packetRow.click();
            await page.waitForFunction(
                (id) =>
                    !window.workspaceMap.isMoving() &&
                    window.renderedMap.strongPathIds.length === 2 &&
                    window.renderedMap.hopLabels[id] === "3",
                last.id,
            );
            const { states: selectionStates, zooms } = await readOverlap();
            const fittedZoom = (await readCamera(page)).zoom;
            assert.ok(fittedZoom > camera.zoom, "packet activation fits the route");
            assert.equal(
                zooms.some((zoom) => zoom > camera.zoom && zoom < fittedZoom),
                reducedMotion === "no-preference",
                "packet fit renders intermediate zoom levels only when motion is allowed",
            );
            const routeIsUnobscured = await page.evaluate(async () => {
                const map = window.workspaceMap;
                const bounds = map.getCanvas().getBoundingClientRect();
                const panel = document
                    .querySelector(".map-workspace-node-panel")
                    .getBoundingClientRect();
                const { features } = await map.getSource("paths").getData();
                return features
                    .flatMap(({ geometry }) => geometry.coordinates)
                    .every((position) => {
                        const { x, y } = map.project(position);
                        return (
                            x > panel.right - bounds.left &&
                            x < bounds.width &&
                            y > 0 &&
                            y < bounds.height
                        );
                    });
            });
            assert.ok(routeIsUnobscured, "the whole route fits beside the open node dock");

            await page.evaluate((camera) => window.workspaceMap.jumpTo(camera), camera);

            await trackOverlap();
            const { x, y, width, height } = await canvas.boundingBox();
            await page.mouse.move(x + width * 0.65, y + height / 2);
            await page.mouse.down();
            await page.mouse.move(x + width * 0.65 + 75, y + height / 2, { steps: 8 });
            await page.waitForFunction(() => window.workspaceMap.isMoving());
            await page.mouse.up();
            await page.waitForFunction(() => !window.workspaceMap.isMoving());
            const { states: panStates } = await readOverlap();
            assert.notDeepEqual((await readCamera(page)).center, camera.center);
            assert.deepEqual(
                { selectionStates, panStates },
                {
                    selectionStates: ["no stack", "no stack + geographic hop"],
                    panStates: ["no stack + geographic hop"],
                },
            );

            const pannedCamera = await readCamera(page);
            if (reducedMotion === "no-preference") await canvas.press("Escape");
            else await canvas.click({ position: { x: width * 0.75, y: height / 2 } });
            await page.waitForURL((url) => !url.searchParams.has("reception"));
            await page.waitForFunction(() => window.renderedMap.strongPathIds.length === 0);
            await page
                .getByRole("region", { name: "Packet overview", exact: true })
                .waitFor({ state: "hidden" });
            assert.deepEqual(await readCamera(page), pannedCamera);
        },
        exposeWorkspaceMap,
        {
            center: localCenter,
            readPage: () => registryPage([localRelay, nearby, last]),
            readOverview: (id) => {
                assert.equal(id, reception.id);
                return {
                    ...reception,
                    pathAssessment: {
                        ...reception.pathAssessment,
                        hops: [localRelay, nearby, last].map(({ id }, position) => ({
                            position,
                            prefix: id.slice(-6),
                            width: 3,
                            outcome: "RESOLVED",
                            selectedCandidate: { nodeId: id },
                        })),
                    },
                };
            },
        },
    );
}

test(
    "selected reception uses the Storybook supported-route encoding without bridging gaps",
    { timeout: 30_000 },
    async () => {
        const [first, second] = mapReceptions.slice(2, 4);
        const next = Promise.withResolvers();
        const subscription = Promise.withResolvers();
        const requests = [];
        const middleHop = node(38, "Middle hop", coordinates(23.871102, 54.908078));
        const unrelated = node(40, "Unrelated node", coordinates(23.91, 54.883));
        const resolved = (position, index) => ({
            position,
            prefix: nodeId(index).slice(-6),
            width: 3,
            outcome: "RESOLVED",
            selectedCandidate: { nodeId: nodeId(index) },
        });
        const assessment = (reception, hops) => ({
            ...reception,
            pathAssessment: { ...reception.pathAssessment, hops },
        });
        const waitForRoute = async (page, lines, hops) => {
            await page.waitForFunction(
                ({ lineCount, hops }) => {
                    const map = window.workspaceMap;
                    if (!map?.getSource("paths") || !map.getSource("markers")) return false;
                    const markedHops = map.queryRenderedFeatures({
                        layers: ["preview-hop-number"],
                    });
                    return (
                        new Set(
                            map
                                .queryRenderedFeatures({ layers: ["preview-path"] })
                                .map(({ properties }) => properties.previewId),
                        ).size === lineCount &&
                        JSON.stringify(
                            [
                                ...new Set(
                                    markedHops.map(({ properties }) =>
                                        JSON.stringify([
                                            properties.previewId,
                                            properties.hopLabel,
                                            properties.confidence,
                                        ]),
                                    ),
                                ),
                            ].sort(),
                        ) === JSON.stringify(hops.map((hop) => JSON.stringify(hop)).sort())
                    );
                },
                { lineCount: lines.length, hops },
            );
            const scene = await page.evaluate(async () => {
                const map = window.workspaceMap;
                const { features: paths } = await map.getSource("paths").getData();
                const { features: markers } = await map.getSource("markers").getData();
                return {
                    lines: paths.map(({ geometry, properties }) => ({
                        coordinates: geometry.coordinates,
                        confidence: properties.confidence,
                    })),
                    hasGap: markers.some(({ properties }) => properties.presentation === "gap"),
                };
            });
            assert.deepEqual(scene, { lines, hasGap: false });
        };
        await withMap(
            desktop,
            async (page) => {
                await page.waitForFunction(() => window.workspaceMap.getZoom() === 11);
                const camera = await readCamera(page);
                const reference = await page.evaluate(async () => {
                    const { mapCatalogue } = await import("/stories/map/map-catalogue.ts");
                    const { scene } = mapCatalogue.paths.find(({ id }) => id === "mixed");
                    return {
                        lines: scene.paths.map(({ coordinates, confidence }) => ({
                            coordinates,
                            confidence,
                        })),
                        markers: scene.markers.filter(({ confidence }) => confidence === "strong"),
                    };
                });
                const referenceHops = reference.markers.map(({ label, confidence }, index) => [
                    nodeId(37 + index),
                    label,
                    confidence,
                ]);
                const firstRow = page.locator(`[data-reception-id="${first.id}"]`);
                await firstRow.press("Space");
                await waitForRoute(page, reference.lines, referenceHops);
                assert.notDeepEqual(await readCamera(page), camera, "Space fits the route");
                assert.deepEqual(
                    await page.evaluate(() => {
                        const map = window.workspaceMap;
                        return {
                            strokeWidth: map.queryRenderedFeatures({ layers: ["preview-path"] })[0]
                                .layer.paint["line-width"],
                            haloWidth: map.queryRenderedFeatures({ layers: ["path-halo"] })[0].layer
                                .paint["line-width"],
                            cap: map.getLayoutProperty("preview-path", "line-cap"),
                        };
                    }),
                    { strokeWidth: 4, haloWidth: 8, cap: "round" },
                );
                await page.evaluate((camera) => window.workspaceMap.jumpTo(camera), camera);
                const [socket, id] = await subscription.promise;
                const upsert = (record) =>
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id,
                            payload: { data: { meshNodeChanged: record } },
                        }),
                    );
                await page.evaluate(async () => {
                    const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
                    const source = window.workspaceMap.getSource("paths");
                    const setData = source.setData.bind(source);
                    window.routeWrites = 0;
                    window.registryUpdates = 0;
                    source.setData = (data) => {
                        window.routeWrites++;
                        return setData(data);
                    };
                    nodeRegistryStore.subscribe((state, previous) => {
                        if (state.nodesById !== previous.nodesById) window.registryUpdates++;
                    });
                });
                const writes = () => page.evaluate(() => window.routeWrites);
                upsert({ ...unrelated, name: "Updated unrelated node" });
                await page.waitForFunction(async (id) => {
                    const { features } = await window.workspaceMap.getSource("markers").getData();
                    return features.some(
                        ({ properties }) =>
                            properties.previewId === id &&
                            properties.name === "Updated unrelated node",
                    );
                }, unrelated.id);
                await page.evaluate(
                    () =>
                        new Promise((resolve) =>
                            requestAnimationFrame(() => requestAnimationFrame(resolve)),
                        ),
                );
                assert.equal(await writes(), 0, "unrelated registry update rewrote the route");

                upsert(middleHop);
                // The next changed node confirms the socket has delivered the duplicate.
                upsert(unrelated);
                await page.waitForFunction(async ({ id, name }) => {
                    const { features } = await window.workspaceMap.getSource("markers").getData();
                    return features.some(
                        ({ properties }) => properties.previewId === id && properties.name === name,
                    );
                }, unrelated);
                assert.equal(await page.evaluate(() => window.registryUpdates), 2);
                await page.evaluate(
                    () =>
                        new Promise((resolve) =>
                            requestAnimationFrame(() => requestAnimationFrame(resolve)),
                        ),
                );
                assert.equal(await writes(), 0, "identical selected-hop upsert rewrote the route");
                await waitForRoute(page, reference.lines, referenceHops);
                assert.deepEqual(await readCamera(page), camera, "identical upsert did not refit");

                const moved = [23.875, 54.909];
                upsert({ ...middleHop, location: coordinates(...moved) });
                const movedLines = [
                    {
                        ...reference.lines[0],
                        coordinates: [reference.lines[0].coordinates[0], moved],
                    },
                    {
                        ...reference.lines[1],
                        coordinates: [moved, reference.lines[1].coordinates[1]],
                    },
                ];
                await page.waitForFunction(() => window.routeWrites === 1);
                await waitForRoute(page, movedLines, referenceHops);
                upsert({ ...middleHop, location: null });
                await waitForRoute(page, [], [referenceHops[0], referenceHops[2]]);
                upsert(middleHop);
                await waitForRoute(page, reference.lines, referenceHops);
                assert.deepEqual(await readCamera(page), camera, "registry updates did not refit");

                const historyLength = await page.evaluate(() => history.length);
                await firstRow.press("ArrowDown");
                try {
                    await page.waitForURL((url) => url.searchParams.get("reception") === second.id);
                    const secondRow = page.locator(`[data-reception-id="${second.id}"]`);
                    assert.ok(await secondRow.evaluate((row) => row === document.activeElement));
                    assert.equal(await page.evaluate(() => history.length), historyLength);
                    await waitForRoute(page, [], []);
                    assert.deepEqual(await readCamera(page), camera, "pending route did not refit");
                } finally {
                    next.resolve();
                }
                await waitForRoute(
                    page,
                    [reference.lines[1]],
                    [
                        [nodeId(37), "1, 8", "strong"],
                        [nodeId(38), "5", "strong"],
                        [nodeId(39), "3, 6", "strong"],
                    ],
                );
                assert.notDeepEqual(
                    await readCamera(page),
                    camera,
                    "Arrow Down fits the new route",
                );
                assert.deepEqual(requests, [first.id, second.id]);
                await page.getByRole("button", { name: "Back to node list" }).click();
                await waitForRoute(page, [], []);
            },
            exposeWorkspaceMap,
            {
                center: localCenter,
                onSubscription: (socket, id) => subscription.resolve([socket, id]),
                readPage: () =>
                    registryPage([
                        node(37, "Origin-side hop", coordinates(23.89257, 54.91074)),
                        middleHop,
                        node(39, "Last hop", coordinates(23.939816, 54.913632)),
                        registryNodes[70],
                        unrelated,
                    ]),
                readOverview: async (id) => {
                    requests.push(id);
                    if (id === first.id)
                        return assessment(first, [
                            resolved(0, 37),
                            resolved(1, 38),
                            resolved(2, 39),
                        ]);
                    assert.equal(id, second.id);
                    await next.promise;
                    return assessment(second, [
                        resolved(0, 37),
                        {
                            position: 1,
                            prefix: "ee0000",
                            width: 3,
                            outcome: "UNKNOWN",
                            selectedCandidate: null,
                        },
                        resolved(2, 39),
                        resolved(3, 71), // In the registry but unlocated.
                        resolved(4, 38),
                        resolved(5, 39),
                        resolved(7, 37), // Missing position 6, repeated candidate.
                    ]);
                },
            },
        );
    },
);

function waitForRegistry(page, state) {
    return page.waitForFunction(async (expected) => {
        const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
        const state = nodeRegistryStore.getState();
        return Object.entries(expected).every(([key, value]) => state[key] === value);
    }, state);
}

test(
    "original pagination can fit the map after the registry subscription goes stale",
    { timeout: 30_000 },
    async () => {
        const lastPage = Promise.withResolvers();
        const subscription = Promise.withResolvers();
        await withMap(
            desktop,
            async (page) => {
                await waitForMarkers(page, [localRelay.id]);
                const [socket, id] = await subscription.promise;
                socket.send(JSON.stringify({ type: "complete", id }));
                await waitForRegistry(page, { loadStatus: "loading", syncStatus: "stale" });
                assert.equal((await readCamera(page)).zoom, 11);
                lastPage.resolve(registryPage([remoteRelay]));
                await waitForRegistry(page, { loadStatus: "complete", syncStatus: "stale" });
                await page.waitForFunction(
                    () => window.workspaceMap.getZoom() < 10 && !window.workspaceMap.isMoving(),
                );
                assert.equal(
                    await page.evaluate(() =>
                        window.workspaceMap.getBounds().contains([-21.94, 64.15]),
                    ),
                    true,
                );
            },
            exposeWorkspaceMap,
            {
                readPage: (after) =>
                    after ? lastPage.promise : registryPage([localRelay], "next"),
                onSubscription: (socket, id) => subscription.resolve([socket, id]),
            },
        );
    },
);

test(
    "a reconnect during original pagination cannot trigger automatic fitting",
    { timeout: 30_000 },
    async () => {
        const lastPage = Promise.withResolvers();
        const originalPageRequested = Promise.withResolvers();
        const replacementPage = Promise.withResolvers();
        let reconnecting = false;
        await withMap(
            desktop,
            async (page) => {
                await originalPageRequested.promise;
                await waitForMarkers(page, [localRelay.id]);
                const camera = await readCamera(page);
                assert.equal(camera.zoom, 11);
                reconnecting = true;
                await page.evaluate(async () => {
                    const { reconnectNodeRegistry } =
                        await import("/src/nodes/node-registry-sync.ts");
                    reconnectNodeRegistry();
                });
                await waitForRegistry(page, { loadStatus: "loading" });
                lastPage.resolve(registryPage([node(4, "Abandoned relay", coordinates(0, 0))]));
                replacementPage.resolve(registryPage([localRelay, remoteRelay]));
                await waitForRegistry(page, { loadStatus: "complete" });
                await waitForMarkers(page, [localRelay.id, remoteRelay.id]);
                assert.deepEqual(await readCamera(page), camera);
            },
            exposeWorkspaceMap,
            {
                readPage: (after) => {
                    if (reconnecting) return replacementPage.promise;
                    if (!after) return registryPage([localRelay], "next");
                    originalPageRequested.resolve();
                    return lastPage.promise;
                },
            },
        );
    },
);

for (const interaction of ["canvas click", "keyboard cluster pick"]) {
    test(
        `${interaction} cancels automatic fitting before pagination completes`,
        { timeout: 30_000 },
        async () => {
            const secondRelay = node(2, "Second relay", localCenter);
            const lastPage = Promise.withResolvers();
            await withMap(
                desktop,
                async (page) => {
                    await waitForMarkers(page, [localRelay.id, secondRelay.id]);
                    const camera = await readCamera(page);
                    assert.equal(camera.zoom, 11);
                    const canvas = page.locator(".maplibregl-canvas");
                    if (interaction === "canvas click") {
                        await canvas.click({ position: { x: 500, y: 120 } });
                    } else {
                        await page
                            .getByRole("button", { name: "Map settings", exact: true })
                            .click();
                        await page
                            .getByRole("radiogroup", { name: "Clustering" })
                            .getByRole("radio", { name: "On", exact: true })
                            .click();
                        await page.keyboard.press("Escape");
                        await page.waitForFunction(() =>
                            window.renderedMap?.clusterCounts.includes(2),
                        );
                        await holdClusterPick(page);
                        await canvas.press("Enter");
                        await page.waitForFunction(() => Boolean(window.releaseClusterPick));
                    }
                    lastPage.resolve(registryPage([remoteRelay]));
                    await waitForRegistry(page, { loadStatus: "complete" });
                    await waitForMarkers(page, [localRelay.id, secondRelay.id, remoteRelay.id]);
                    assert.deepEqual(await readCamera(page), camera);
                    if (interaction === "keyboard cluster pick") await releaseClusterPick(page);
                },
                exposeWorkspaceMap,
                {
                    readPage: (after) =>
                        after ? lastPage.promise : registryPage([localRelay, secondRelay], "next"),
                },
            );
        },
    );
}

test(
    "stationary coordinate updates refresh Visible nodes without touching the map or path source",
    { timeout: 30_000 },
    async () => {
        const subscription = Promise.withResolvers();
        await withMap(
            desktop,
            async (page) => {
                const [socket, id] = await subscription.promise;
                const moved = page.getByRole("option", { name: /Remote relay/ });
                await page.getByRole("option", { name: /Local relay/ }).waitFor();
                assert.equal(await moved.count(), 0);
                const camera = await readCamera(page);
                await page.evaluate(() => {
                    const map = window.workspaceMap;
                    const markers = map.getSource("markers");
                    const paths = map.getSource("paths");
                    const writes = { markerUpdates: 0, markerReplacements: 0, pathWrites: 0 };
                    window.stationaryMap = { map, markers, paths, writes };
                    for (const [source, method, counter] of [
                        [markers, "updateData", "markerUpdates"],
                        [markers, "setData", "markerReplacements"],
                        [paths, "updateData", "pathWrites"],
                        [paths, "setData", "pathWrites"],
                    ]) {
                        const write = source[method].bind(source);
                        source[method] = (...args) => {
                            writes[counter]++;
                            return write(...args);
                        };
                    }
                });
                for (const [location, state] of [
                    [coordinates(23.95, 54.91), "visible"],
                    [remoteRelay.location, "detached"],
                ]) {
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id,
                            payload: { data: { meshNodeChanged: { ...remoteRelay, location } } },
                        }),
                    );
                    await moved.waitFor({ state });
                }
                assert.deepEqual(await readCamera(page), camera);
                assert.deepEqual(
                    await page.evaluate(() => {
                        const { map, markers, paths, writes } = window.stationaryMap;
                        return {
                            sameMap: map === window.workspaceMap,
                            sameMarkers: markers === map.getSource("markers"),
                            samePaths: paths === map.getSource("paths"),
                            ...writes,
                        };
                    }),
                    {
                        sameMap: true,
                        sameMarkers: true,
                        samePaths: true,
                        markerUpdates: 2,
                        markerReplacements: 0,
                        pathWrites: 0,
                    },
                );
            },
            exposeWorkspaceMap,
            {
                center: localCenter,
                readPage: () => registryPage([localRelay, remoteRelay]),
                onSubscription: (socket, id) => subscription.resolve([socket, id]),
            },
        );
    },
);

test(
    "configuration failure falls back and a later configuration lookup leaves the renderer alone",
    { timeout: 30_000 },
    async () => {
        const laterConfig = Promise.withResolvers();
        const laterRequested = Promise.withResolvers();
        let refreshing = false;
        await withMap(
            desktop,
            async (page) => {
                await waitForMarkers(page, [localRelay.id, remoteRelay.id]);
                const fallback = await readCamera(page);
                assert.equal(fallback.zoom, 11);
                assert.ok(Math.abs(fallback.center[0] - localCenter.longitude) < 0.00001);
                assert.ok(Math.abs(fallback.center[1] - localCenter.latitude) < 0.00001);
                refreshing = true;
                await page.evaluate(() => {
                    window.fallbackMap = window.workspaceMap;
                    window.refreshedConfig = window.mapQueryClient.resetQueries({
                        queryKey: ["initial-map-center"],
                    });
                });
                await laterRequested.promise;
                await page.locator(".maplibregl-canvas").waitFor();
                laterConfig.resolve({ data: { initialMapCenter: remoteRelay.location } });
                await page.evaluate(async () => {
                    await window.refreshedConfig;
                    await new Promise((resolve) =>
                        requestAnimationFrame(() => requestAnimationFrame(resolve)),
                    );
                    if (window.workspaceMap !== window.fallbackMap)
                        throw new Error("Map renderer was replaced");
                });
                assert.deepEqual(await readCamera(page), fallback);
            },
            async (page) => {
                await exposeWorkspaceMap(page);
                await page.route(/\/src\/main\.tsx(?:\?.*)?$/, async (route) => {
                    const response = await route.fetch();
                    const source = await response.text();
                    assert.ok(source.includes("new QueryClient()"));
                    await route.fulfill({
                        response,
                        body: source.replace(
                            "new QueryClient()",
                            "window.mapQueryClient = new QueryClient()",
                        ),
                    });
                });
            },
            {
                readPage: () => registryPage([localRelay, remoteRelay]),
                readCenter: () => {
                    if (!refreshing) return { errors: [{ message: "Configuration unavailable" }] };
                    laterRequested.resolve();
                    return laterConfig.promise;
                },
            },
        );
    },
);

test(
    "delayed cluster picks cannot replace a newer node, packet, clear, or finder action",
    { timeout: 45_000 },
    async () => {
        const secondRelay = node(2, "Second relay", localCenter);
        const selectableRelay = node(4, "Separate relay", coordinates(24.025, 54.8985));
        for (const action of ["node", "packet", "clear", "finder"]) {
            await withMap(
                desktop,
                async (page) => {
                    await waitForMarkers(page, [localRelay.id, secondRelay.id, selectableRelay.id]);
                    const panel = page.getByRole("region", { name: "What's active", exact: true });
                    const packet = page
                        .getByRole("table", { name: "Packet receptions", exact: true })
                        .locator("tr[data-reception-id] td")
                        .first();
                    if (action === "clear") {
                        await packet.click();
                        await panel.getByRole("region", { name: "Packet overview" }).waitFor();
                    }
                    await page.getByRole("button", { name: "Map settings", exact: true }).click();
                    await page
                        .getByRole("radiogroup", { name: "Clustering" })
                        .getByRole("radio", { name: "On", exact: true })
                        .click();
                    await page.keyboard.press("Escape");
                    await page.waitForFunction(() => window.renderedMap?.clusterCounts.includes(2));
                    await holdClusterPick(page);
                    await page.locator(".maplibregl-canvas").press("Enter");
                    await page.waitForFunction(() => Boolean(window.releaseClusterPick));
                    if (action === "node") {
                        await panel.getByRole("option", { name: /Separate relay/ }).click();
                        await page.waitForFunction(
                            () =>
                                window.workspaceMap.getZoom() >= 13 &&
                                !window.workspaceMap.isMoving(),
                        );
                    } else if (action === "packet") {
                        await packet.click();
                    } else if (action === "clear") {
                        await panel
                            .getByRole("button", { name: "Back to node list", exact: true })
                            .click();
                    } else {
                        await panel
                            .getByRole("button", { name: "Find node", exact: true })
                            .press("Enter");
                    }
                    const title = {
                        node: "Separate relay",
                        packet: "Reception details",
                        clear: "Visible nodes",
                        finder: "Find node",
                    }[action];
                    const heading = panel.getByRole("heading", {
                        name: title,
                        exact: true,
                        level: action === "node" || action === "packet" ? 3 : 2,
                    });
                    await heading.waitFor();
                    const camera = await readCamera(page);
                    await releaseClusterPick(page);
                    assert.equal(
                        await panel.getByRole("listbox", { name: "Nodes in cluster" }).count(),
                        0,
                        action,
                    );
                    assert.equal(await heading.isVisible(), true, action);
                    assert.deepEqual(await readCamera(page), camera, action);
                },
                exposeWorkspaceMap,
                {
                    center: localCenter,
                    readPage: () => registryPage([localRelay, secondRelay, selectableRelay]),
                },
            );
        }
    },
);

function holdClusterPick(page) {
    return page.evaluate(() => {
        const source = window.workspaceMap.getSource("markers");
        const getLeaves = source.getClusterLeaves.bind(source);
        source.getClusterLeaves = async (...args) => {
            const leaves = await getLeaves(...args);
            const held = Promise.withResolvers();
            window.releaseClusterPick = held.resolve;
            await held.promise;
            return leaves;
        };
        window.restoreClusterPicking = () => {
            source.getClusterLeaves = getLeaves;
        };
    });
}

function releaseClusterPick(page) {
    return page.evaluate(async () => {
        window.restoreClusterPicking();
        window.releaseClusterPick();
        await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    });
}

test(
    "Map follows progressive pages, live changes and completed reconciliation without reframing",
    { timeout: 45_000 },
    async () => {
        const start = node(1, "First relay", coordinates(23.9036, 54.8985));
        const unlocated = node(2, "Initially unlocated", null);
        const distant = node(3, "Distant relay", coordinates(24.95, 60.17));
        const invalid = node(4, "Invalid coordinates", coordinates(181, 54.9));
        const discovered = node(5, "Discovered relay", coordinates(23.91, 54.9));
        const pendingPage = Promise.withResolvers();
        const subscribed = Promise.withResolvers();
        const resubscribed = Promise.withResolvers();
        let reconnecting = false;
        await withMap(
            desktop,
            async (page) => {
                await waitForMarkers(page, [start.id]);
                const initialCamera = await readCamera(page);
                assert.ok(Math.abs(initialCamera.center[0] - 23.9036) < 0.00001);
                assert.equal(initialCamera.zoom, 11);
                const active = page.getByRole("region", { name: "What's active", exact: true });
                await active.getByRole("option", { name: /First relay/ }).waitFor();
                await active.getByRole("button", { name: "Find node", exact: true }).click();
                const search = active.getByRole("searchbox", { name: "Name or node ID" });
                await search.fill("Initially unlocated");
                await active.getByText("No matching nodes.", { exact: true }).first().waitFor();
                await search.fill("Invalid coordinates");
                await active.getByText("No matching nodes.", { exact: true }).first().waitFor();

                pendingPage.resolve(registryPage([distant]));
                await waitForMarkers(page, [start.id, distant.id]);
                await page.waitForFunction(() => window.workspaceMap.getZoom() < 10);
                const fittedCamera = await readCamera(page);
                const [socket, id] = await subscribed.promise;
                const publish = (record) =>
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id,
                            payload: { data: { meshNodeChanged: record } },
                        }),
                    );
                publish(discovered);
                publish({ ...unlocated, location: coordinates(23.92, 54.9), role: "RESERVED5" });
                await waitForMarkers(page, [start.id, distant.id, discovered.id, unlocated.id]);
                assert.deepEqual(await readCamera(page), fittedCamera);
                await search.fill(unlocated.id);
                await active.getByRole("option", { name: /Initially unlocated/ }).click();
                const overview = active.getByRole("region", { name: "Node overview" });
                await overview
                    .locator(".node-identity-line .ks-role-badge")
                    .filter({ hasText: "Unknown" })
                    .waitFor();
                await page.waitForFunction(
                    () => !window.workspaceMap.isMoving() && window.workspaceMap.getZoom() >= 13,
                );
                const selectedCamera = await readCamera(page);
                publish({
                    ...unlocated,
                    name: "Renamed relay",
                    location: coordinates(23.925, 54.901),
                });
                await active.getByRole("heading", { name: "Renamed relay" }).waitFor();
                await overview.getByText("54.90100, 23.92500").waitFor();
                await page.waitForFunction(async (id) => {
                    const map = window.workspaceMap;
                    const { features } = await map.getSource("markers").getData();
                    const [selected] = (await map.getSource("preview-chosen").getData()).features;
                    return (
                        features.some(
                            (feature) =>
                                feature.properties.previewId === id &&
                                feature.properties.name === "Renamed relay" &&
                                feature.geometry.coordinates[0] === 23.925,
                        ) && selected?.properties.name === "Renamed relay"
                    );
                }, unlocated.id);
                assert.deepEqual(await readCamera(page), selectedCamera);

                publish(unlocated);
                await waitForMarkers(page, [start.id, distant.id, discovered.id]);
                await overview
                    .locator('dt:text-is("Location") + dd')
                    .getByText("Unknown")
                    .waitFor();
                assert.equal(new URL(page.url()).searchParams.get("node"), unlocated.id);
                await active.getByRole("button", { name: "Back to node list" }).click();
                await active.getByRole("heading", { name: "Visible nodes", level: 2 }).waitFor();
                await active.getByRole("option", { name: /Discovered relay/ }).waitFor();
                assert.equal(await overview.count(), 0);
                assert.equal(
                    await page.evaluate(async (id) => {
                        const { getMeshNode } = await import("/src/nodes/node-registry.ts");
                        return getMeshNode(id)?.location === null;
                    }, unlocated.id),
                    true,
                );

                await active.getByRole("button", { name: "Find node", exact: true }).click();
                await search.fill(discovered.id);
                await active.getByRole("option", { name: /Discovered relay/ }).click();
                await page.waitForFunction(
                    () =>
                        !window.workspaceMap.isMoving() &&
                        Math.abs(window.workspaceMap.getCenter().lng - 23.91) < 0.00001,
                );
                const beforeReconnect = await readCamera(page);
                reconnecting = true;
                await page.evaluate(async () => {
                    const { reconnectNodeRegistry } =
                        await import("/src/nodes/node-registry-sync.ts");
                    reconnectNodeRegistry();
                });
                await resubscribed.promise;
                await waitForMarkers(page, [start.id, distant.id]);
                await active.getByRole("heading", { name: "Node unavailable" }).waitFor();
                assert.equal(new URL(page.url()).searchParams.get("node"), discovered.id);
                assert.deepEqual(await readCamera(page), beforeReconnect);
            },
            exposeWorkspaceMap,
            {
                readPage: (after) =>
                    reconnecting
                        ? registryPage([start, distant])
                        : after
                          ? pendingPage.promise
                          : registryPage([start, unlocated, invalid], "next"),
                onSubscription: (socket, id) =>
                    (reconnecting ? resubscribed : subscribed).resolve([socket, id]),
            },
        );
    },
);

test(
    "configured initial center wins over a late registry page; Fit all remains explicit",
    { timeout: 30_000 },
    async () => {
        const center = coordinates(24.1, 55.2);
        const pendingCenter = Promise.withResolvers();
        const pendingPage = Promise.withResolvers();
        const start = node(1, "Local relay", center);
        const remote = node(2, "Remote relay", coordinates(-21.94, 64.15));
        await withMap(
            desktop,
            async (page) => {
                await waitForMarkers(page, [start.id]);
                const camera = await readCamera(page);
                assert.ok(Math.abs(camera.center[0] - center.longitude) < 0.00001);
                assert.ok(Math.abs(camera.center[1] - center.latitude) < 0.00001);
                assert.equal(camera.zoom, 11);
                pendingPage.resolve(registryPage([remote]));
                await waitForMarkers(page, [start.id, remote.id]);
                assert.deepEqual(await readCamera(page), camera);
                await page.getByRole("button", { name: "Fit all nodes", exact: true }).click();
                await page.waitForFunction(() => window.workspaceMap.getZoom() < 10);
                assert.equal(
                    await page.evaluate(() =>
                        window.workspaceMap.getBounds().contains([-21.94, 64.15]),
                    ),
                    true,
                );
            },
            exposeWorkspaceMap,
            {
                center: pendingCenter.promise,
                beforeRender: async (page) => {
                    await page.waitForFunction(async (id) => {
                        const { getMeshNode } = await import("/src/nodes/node-registry.ts");
                        return Boolean(getMeshNode(id));
                    }, start.id);
                    assert.equal(await page.locator(".maplibregl-canvas").count(), 0);
                    pendingCenter.resolve(center);
                },
                readPage: (after) => (after ? pendingPage.promise : registryPage([start], "next")),
            },
        );
    },
);

test(
    "user zoom before registry completion prevents automatic initial fitting",
    { timeout: 30_000 },
    async () => {
        const pendingPage = Promise.withResolvers();
        const start = node(1, "Local relay", coordinates(23.9036, 54.8985));
        const remote = node(2, "Remote relay", coordinates(-21.94, 64.15));
        await withMap(
            desktop,
            async (page) => {
                await waitForMarkers(page, [start.id]);
                await page.getByRole("button", { name: "Zoom in", exact: true }).click();
                await page.waitForFunction(
                    () => window.workspaceMap.getZoom() >= 12 && !window.workspaceMap.isMoving(),
                );
                const camera = await readCamera(page);
                pendingPage.resolve(registryPage([remote]));
                await waitForMarkers(page, [start.id, remote.id]);
                assert.deepEqual(await readCamera(page), camera);
            },
            exposeWorkspaceMap,
            {
                readPage: (after) => (after ? pendingPage.promise : registryPage([start], "next")),
            },
        );
    },
);

test(
    "an open cluster drops unavailable candidates and returns to Visible nodes when empty",
    { timeout: 30_000 },
    async () => {
        const center = coordinates(21.14, 55.71);
        const a = node(1, "Cluster A", center);
        const b = node(2, "Cluster B", center);
        const subscribed = Promise.withResolvers();
        await withMap(
            desktop,
            async (page) => {
                await waitForMarkers(page, [a.id, b.id]);
                await page.getByRole("button", { name: "Map settings", exact: true }).click();
                await page
                    .getByRole("radiogroup", { name: "Clustering" })
                    .getByRole("radio", { name: "On", exact: true })
                    .click();
                await page.keyboard.press("Escape");
                await page.waitForFunction(() => window.renderedMap?.clusterCounts.includes(2));
                const [socket, id] = await subscribed.promise;
                const publish = (record) =>
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id,
                            payload: { data: { meshNodeChanged: record } },
                        }),
                    );
                await holdClusterPick(page);
                const canvas = page.locator(".maplibregl-canvas");
                await canvas.press("Enter");
                await page.waitForFunction(() => Boolean(window.releaseClusterPick));
                publish({ ...a, location: null });
                await waitForMarkers(page, [b.id]);
                await releaseClusterPick(page);
                const list = page.getByRole("listbox", { name: "Nodes in cluster" });
                assert.equal(await list.count(), 0);
                assert.equal(await page.getByRole("region", { name: "Node overview" }).count(), 0);

                publish(a);
                await waitForMarkers(page, [a.id, b.id]);
                await page.waitForFunction(() => window.renderedMap?.clusterCounts.includes(2));
                await canvas.press("Enter");
                await list.getByRole("option", { name: /Cluster A/ }).waitFor();
                publish({ ...a, location: null });
                await list
                    .getByRole("option", { name: /Cluster A/ })
                    .waitFor({ state: "detached" });
                await list.getByRole("option", { name: /Cluster B/ }).waitFor();
                publish({ ...b, location: null });
                await page.getByRole("heading", { name: "Visible nodes", level: 2 }).waitFor();
                await waitForMarkers(page, []);
                assert.equal(await list.count(), 0);
            },
            exposeWorkspaceMap,
            {
                center,
                readPage: () => registryPage([a, b]),
                onSubscription: (socket, id) => subscribed.resolve([socket, id]),
            },
        );
    },
);

test("map route uses the full viewport and a real map in both application themes", async () => {
    for (const colorScheme of ["light", "dark"]) {
        await withMap({ viewport: { width: 1440, height: 1000 }, colorScheme }, async (page) => {
            assert.equal(await page.getByRole("main").count(), 1);
            assert.doesNotMatch(await page.getByRole("main").innerText(), /fixture/i);
            const canvas = await page.locator(".maplibregl-canvas").boundingBox();
            assert.ok(
                canvas.width >= 1000 && canvas.height >= 450,
                "map fills the working area rather than a specimen card",
            );
            assert.equal(
                await page.evaluate(() => document.documentElement.scrollWidth > innerWidth),
                false,
            );
            assert.equal(
                await page.evaluate(() => document.documentElement.scrollHeight > innerHeight + 1),
                false,
            );
            assert.equal(
                await page.locator(".map-preview").getAttribute("data-map-state"),
                "ready",
            );
            assert.equal(
                await page.locator(".map-preview").getAttribute("data-map-theme"),
                colorScheme,
            );
            assert.doesNotMatch(await page.getByRole("main").innerText(), /Live packets/);
            await page.getByRole("button", { name: "Zoom in", exact: true }).click();
            await page.getByRole("button", { name: "Fit all nodes", exact: true }).click();
            assert.equal(
                await page.getByRole("region", { name: "Map settings", exact: true }).count(),
                0,
                "fit is available without opening settings",
            );
        });
    }
});

test("node search selects a node by registry UUID on the actual map", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        await page.getByRole("button", { name: "Find node", exact: true }).click();
        const finder = page.getByRole("region", { name: "What's active", exact: true });
        await finder
            .getByRole("searchbox", { name: "Name or node ID", exact: true })
            .fill(firstNodeId);
        await finder.getByRole("option", { name: /Klaipėda 0001/ }).click();
        await page.waitForFunction(
            (id) => window.renderedMap?.selectedNameplateIds?.includes(id),
            firstNodeId,
        );
        await finder.getByRole("region", { name: "Node overview", exact: true }).waitFor();
        await finder
            .getByRole("heading", { name: "Klaipėda 0001", exact: true, level: 3 })
            .waitFor();
        const facts = finder.locator(".node-facts dt");
        assert.ok((await facts.allTextContents()).includes("Location"));
        assert.equal(await facts.filter({ hasText: /Node ID|Coordinates/ }).count(), 0);
        assert.equal(
            await finder.getByRole("button", { name: /Hide details|Close node overview/ }).count(),
            0,
        );
        await finder.getByRole("button", { name: "Back to node list", exact: true }).click();
        await page.waitForFunction(
            (id) => !window.renderedMap?.selectedNameplateIds?.includes(id),
            firstNodeId,
        );
    });
});

test("renderer retry seeds the new marker source from the current registry", async () => {
    await withMap(
        desktop,
        async (page) => {
            const ids = registryNodes.filter(({ location }) => location).map(({ id }) => id);
            await waitForMarkers(page, ids);
            await page.waitForFunction(() => window.workspaceMap.loaded());
            await page.evaluate(() => {
                window.failedWorkspaceMap = window.workspaceMap;
                window.workspaceMap.fire("webglcontextlost");
            });
            await page.getByRole("button", { name: "Retry map", exact: true }).press("Enter");
            await page.waitForFunction(() => window.workspaceMap !== window.failedWorkspaceMap);
            await waitForMarkers(page, ids);
            await page.locator('.map-preview[data-map-state="ready"]').waitFor();
        },
        exposeWorkspaceMap,
    );
});

test("workspace has no document scrolling while packet and node panels change state", async () => {
    for (const colorScheme of ["light", "dark"]) {
        for (const width of [1440, 320]) {
            await withMap(
                {
                    viewport: { width, height: 900 },
                    colorScheme,
                    ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
                },
                async (page) => {
                    const assertNoScroll = async () => {
                        const geometry = await page.evaluate(() => {
                            window.scrollTo(100, 100);
                            return {
                                x: scrollX,
                                y: scrollY,
                                width: document.documentElement.scrollWidth,
                                height: document.documentElement.scrollHeight,
                                viewportWidth: innerWidth,
                                viewportHeight: innerHeight,
                            };
                        });
                        assert.deepEqual(
                            [geometry.x, geometry.y],
                            [0, 0],
                            JSON.stringify(geometry),
                        );
                        assert.equal(geometry.height, geometry.viewportHeight);
                        assert.equal(geometry.width, geometry.viewportWidth);
                    };
                    await assertNoScroll();
                    await page.getByRole("button", { name: "Hide packets", exact: true }).click();
                    await assertNoScroll();
                    await page.getByRole("button", { name: "Show packets", exact: true }).click();
                    const handle = page.getByRole("separator", {
                        name: "Resize incoming packets",
                        exact: true,
                    });
                    await handle.focus();
                    await page.keyboard.press("ArrowUp");
                    await assertNoScroll();
                    const showNodes = page.getByRole("button", { name: "Show nodes", exact: true });
                    if (await showNodes.isVisible()) await showNodes.click();
                    await page
                        .getByRole("listbox", { name: "Nodes in view", exact: true })
                        .waitFor();
                    await assertNoScroll();
                },
            );
        }
    }
});

test("active-panel actions are accessible ghost icon buttons on desktop and touch screens", async () => {
    for (const width of [1440, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const show = page.getByRole("button", { name: "Show nodes", exact: true });
                if (await show.isVisible()) await show.click();
                const panel = page.getByRole("region", { name: "What's active", exact: true });
                const headings = () =>
                    panel.getByRole("heading").evaluateAll((nodes) =>
                        nodes
                            .filter((node) => !node.classList.contains("ks-visually-hidden"))
                            .map((node) =>
                                [...node.childNodes]
                                    .filter((child) => child.nodeType === Node.TEXT_NODE)
                                    .map((child) => child.textContent)
                                    .join(""),
                            ),
                    );
                assert.deepEqual(await headings(), ["Visible nodes"]);
                for (const name of ["Find node", "Clear selection"]) {
                    const button = panel.getByRole("button", { name, exact: true });
                    assert.equal(await button.innerText(), "");
                    assert.equal(await button.getAttribute("title"), name);
                    assert.ok(await button.locator('svg[aria-hidden="true"]').isVisible());
                    await page.mouse.move(width - 1, 899);
                    await button.evaluate((node) => node.blur());
                    const style = await button.evaluate((node) => {
                        const computed = getComputedStyle(node);
                        return {
                            background: computed.backgroundColor,
                            border: computed.borderTopColor,
                        };
                    });
                    assert.equal(style.background, "rgba(0, 0, 0, 0)");
                    assert.equal(style.border, "rgba(0, 0, 0, 0)");
                    const bounds = await button.boundingBox();
                    const toggle = await page
                        .getByRole("button", { name: "Hide nodes", exact: true })
                        .boundingBox();
                    assert.equal(
                        bounds.width,
                        toggle.width,
                        `${name} matches the panel toggle width`,
                    );
                    const header = await panel.locator(".map-active-header").boundingBox();
                    assert.ok(
                        Math.abs(toggle.y - header.y) < 1,
                        "edge tab starts at the titlebar top",
                    );
                    assert.ok(
                        Math.abs(toggle.height - header.height) < 1,
                        "edge tab fills the titlebar height",
                    );
                    const icon = await button.locator("svg").boundingBox();
                    const toggleIcon = await page
                        .getByRole("button", { name: "Hide nodes", exact: true })
                        .locator("svg")
                        .boundingBox();
                    assert.equal(icon.width, toggleIcon.width);
                    assert.equal(icon.height, toggleIcon.height);
                    assert.deepEqual(await headings(), [
                        name === "Find node" ? "Visible nodes" : "Find node",
                    ]);
                    if (width < 500) {
                        assert.ok(bounds.width >= 44 && bounds.height >= 44);
                    }
                    await button.click();
                    if (name === "Find node")
                        assert.ok(
                            await panel
                                .getByRole("searchbox", { name: "Name or node ID" })
                                .evaluate((node) => node === document.activeElement),
                        );
                }
                await panel.getByRole("listbox", { name: "Nodes in view", exact: true }).waitFor();
                assert.equal(await panel.getByRole("searchbox").count(), 0);
                await panel.getByRole("option").first().click();
                await panel.getByRole("region", { name: "Node overview", exact: true }).waitFor();
                const title = panel.getByRole("heading", { level: 2 });
                assert.equal(
                    await title.evaluate((node) => getComputedStyle(node).outlineStyle),
                    "none",
                    "pointer selection does not outline the title",
                );
                await panel.getByRole("button", { name: "Back to node list", exact: true }).click();
                const list = panel.getByRole("listbox", { name: "Nodes in view", exact: true });
                await list.waitFor();
                assert.ok(
                    await list.evaluate((element) => element.contains(document.activeElement)),
                );
                await page.keyboard.press("Home");
                await page.keyboard.press("Enter");
                await panel.getByRole("region", { name: "Node overview", exact: true }).waitFor();
                assert.ok(
                    await title.evaluate(
                        (node) =>
                            node === document.activeElement &&
                            getComputedStyle(node).outlineStyle !== "none",
                    ),
                    "keyboard selection keeps visible title focus",
                );
                for (const fontSize of [16, 24]) {
                    await page.evaluate((size) => {
                        document.documentElement.style.fontSize = `${size}px`;
                    }, fontSize);
                    await page.waitForFunction(() => {
                        const header = document
                            .querySelector(".map-active-header")
                            .getBoundingClientRect();
                        const toggle = document
                            .querySelector(".map-workspace-node-toggle")
                            .getBoundingClientRect();
                        return (
                            Math.abs(toggle.y - header.y) < 1 &&
                            Math.abs(toggle.height - header.height) < 1
                        );
                    });
                }
            },
        );
    }
});

test("workspace starts with individual nodes rather than clusters", async () => {
    for (const colorScheme of ["light", "dark"]) {
        await withMap(
            { viewport: { width: 1440, height: 900 }, colorScheme },
            async (page) => {
                const state = await page.evaluate(() => ({
                    clustered: window.workspaceMap.getSource("markers").getClusterOptions().cluster,
                    clusters: window.workspaceMap.queryRenderedFeatures({
                        layers: ["preview-cluster"],
                    }).length,
                    nodes: window.workspaceMap.queryRenderedFeatures({ layers: ["preview-marker"] })
                        .length,
                }));
                assert.equal(state.clustered, false);
                assert.equal(state.clusters, 0);
                assert.ok(state.nodes > 0);
            },
            async (page) => {
                await page.route(
                    /\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/,
                    async (route) => {
                        const response = await route.fetch();
                        const source = await response.text();
                        assert.ok(source.includes("map = new MapLibre("));
                        await route.fulfill({
                            response,
                            body: source.replace(
                                "map = new MapLibre(",
                                "map = window.workspaceMap = new MapLibre(",
                            ),
                        });
                    },
                );
            },
        );
    }
});

test("the first role icons are prepared offscreen without changing dot picks", async () => {
    await withMap(
        desktop,
        async (page) => {
            await page.waitForFunction(() => window.preparedIcons?.removed);
            const result = await page.evaluate(async () => {
                const map = window.workspaceMap;
                const before = window.renderedMap;
                const idle = map.once("idle");
                map.jumpTo({ center: [23.9, 54.9], zoom: 9.5 });
                await idle;
                return {
                    ...window.preparedIcons,
                    resized: window.resizedDuringPreparation,
                    dots: before.markerIds.length,
                    early: before.roleIds,
                    roles: window.renderedMap.roleIds.length,
                };
            });
            assert.equal(result.resized, true);
            assert.ok(result.dots > 0);
            assert.deepEqual(result.early, []);
            assert.equal(result.picks, 0);
            assert.ok(result.roles > 0);
        },
        async (page) => {
            await exposeWorkspaceMap(page);
            await page.addInitScript(() => {
                function observeIcons() {
                    const map = window.workspaceMap;
                    const id = "preview-role-warmup";
                    // The initial dock resize can land between adding the layer and its first draw.
                    map.on("idle", () => {
                        queueMicrotask(() => {
                            if (!window.resizedDuringPreparation && map.getLayer(id)) {
                                window.resizedDuringPreparation = true;
                                map.resize();
                            }
                        });
                    });
                    const check = () => {
                        if (map.getLayer(id)) {
                            window.preparedIcons ??= { picks: 0, removed: false };
                            window.preparedIcons.picks += map.queryRenderedFeatures({
                                layers: [id],
                            }).length;
                        } else if (window.preparedIcons) {
                            window.preparedIcons.removed = true;
                            map.off("render", check);
                        }
                    };
                    map.on("render", check);
                }
                document.addEventListener("map-preview-rendered", observeIcons, { once: true });
            });
        },
    );
});

test("zooming out with a node selected never paints the other nodes' hit areas", async () => {
    const neighbor = node(2, "Nearby relay", coordinates(24.0336, localCenter.latitude));
    await withMap(
        { ...desktop, colorScheme: "dark", reducedMotion: "no-preference" },
        async (page) => {
            await waitForMarkers(page, [firstNodeId, neighbor.id]);
            const point = await page.evaluate(async ({ longitude, latitude }) => {
                const map = window.workspaceMap;
                const idle = map.once("idle");
                map.jumpTo({ center: [longitude, latitude], zoom: 10 });
                await idle;
                const box = map.getCanvas().getBoundingClientRect();
                return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
            }, localCenter);
            await page.mouse.click(point.x, point.y);
            await page.waitForFunction(
                (id) =>
                    !window.workspaceMap.isMoving() &&
                    window.renderedMap.selectedNameplateIds.includes(id),
                firstNodeId,
            );
            const frames = await page.evaluate(async ({ longitude, latitude }) => {
                const map = window.workspaceMap;
                const gl = map.getCanvas().getContext("webgl2");
                const pixels = new Uint8Array(16 * 4);
                const frames = [];
                // Sample during rendering: the oversized circle disappears before idle.
                const sample = () => {
                    const { x, y } = map.project([longitude, latitude]);
                    gl.readPixels(
                        Math.round(x),
                        gl.drawingBufferHeight - Math.round(y),
                        16,
                        1,
                        gl.RGBA,
                        gl.UNSIGNED_BYTE,
                        pixels,
                    );
                    frames.push({ zoom: map.getZoom(), center: pixels[3], outside: pixels[63] });
                };
                map.on("render", sample);
                for (const zoom of [9.5, 9.01, 8.99, 8.5, 9.01, 8.99]) {
                    const idle = map.once("idle");
                    map.jumpTo({ zoom });
                    await idle;
                }
                map.off("render", sample);
                return frames;
            }, neighbor.location);
            assert.ok(frames.some((frame) => frame.zoom < 9 && frame.center > 0));
            assert.ok(frames.some((frame) => frame.zoom >= 9 && frame.center > 0));
            assert.deepEqual(
                frames.filter((frame) => frame.outside > 0),
                [],
            );
            assert.deepEqual(await page.evaluate(() => window.renderedMap.raisedIds), [
                firstNodeId,
            ]);
        },
        exposeWorkspaceMap,
        { center: localCenter, readPage: () => registryPage([localRelay, neighbor]) },
    );
});

test("dark node dots use subdued role colors and dark outlines, and theme switching restores light markers", async () => {
    await withMap(
        { viewport: { width: 1440, height: 900 }, colorScheme: "dark" },
        async (page) => {
            const paint = () =>
                page.evaluate(() => ({
                    fill: window.workspaceMap.getPaintProperty("preview-dot", "circle-color"),
                    edge: window.workspaceMap.getPaintProperty(
                        "preview-dot",
                        "circle-stroke-color",
                    ),
                    width: window.workspaceMap.getPaintProperty(
                        "preview-dot",
                        "circle-stroke-width",
                    ),
                }));
            const dark = await paint();
            assert.equal(dark.edge, "#1f1f1f");
            assert.ok(
                JSON.stringify(dark.fill).includes("interpolate"),
                "dark dots blend ink with their darker role fill",
            );
            assert.ok(JSON.stringify(dark.fill).includes("roleDarkFill"));
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            await page.getByRole("radio", { name: "Light", exact: true }).click();
            await page.waitForFunction(
                () => document.querySelector(".map-preview").dataset.mapTheme === "light",
            );
            const light = await paint();
            assert.equal(light.edge, "#fff");
            assert.equal(JSON.stringify(light.fill).includes("interpolate"), false);
            assert.deepEqual(light.width, dark.width, "theme does not change marker geometry");
            await page.getByRole("radio", { name: "Dark", exact: true }).click();
            await page.waitForFunction(
                () => document.querySelector(".map-preview").dataset.mapTheme === "dark",
            );
            assert.deepEqual(await paint(), dark);
        },
        async (page) => {
            await page.route(
                /\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/,
                async (route) => {
                    const response = await route.fetch();
                    const source = await response.text();
                    assert.ok(source.includes("map = new MapLibre("));
                    await route.fulfill({
                        response,
                        body: source.replace(
                            "map = new MapLibre(",
                            "map = window.workspaceMap = new MapLibre(",
                        ),
                    });
                },
            );
        },
    );
});

test("map framing and labels use shared neutrals while interactive clusters use the brand accent", async () => {
    for (const colorScheme of ["light", "dark"]) {
        await withMap(
            { viewport: { width: 1440, height: 900 }, colorScheme },
            async (page) => {
                const colors = await page.evaluate(() => {
                    const map = window.workspaceMap;
                    const preview = document.querySelector(".map-preview");
                    const probe = document.createElement("span");
                    preview.append(probe);
                    const resolve = (value) => {
                        probe.style.color = value;
                        return getComputedStyle(probe).color;
                    };
                    const result = {
                        ground: getComputedStyle(document.querySelector(".map-preview-stage"))
                            .backgroundColor,
                        sharedGround: resolve("var(--ks-ground)"),
                        label: resolve(map.getPaintProperty("preview-name", "text-color")),
                        sharedInk: resolve("var(--ks-ink)"),
                        halo: resolve(map.getPaintProperty("preview-name", "text-halo-color")),
                        sharedPaper: resolve("var(--ks-paper)"),
                        cluster: resolve(map.getPaintProperty("preview-cluster", "circle-color")),
                        accent: resolve("var(--ks-accent)"),
                        grid: resolve("var(--map-grid)"),
                        brand: getComputedStyle(document.querySelector(".app-brand .ks-mesh-mark"))
                            .color,
                        selectedNavigation: getComputedStyle(
                            document.querySelector('.app-nav-link[aria-current="page"]'),
                        ).color,
                    };
                    probe.remove();
                    return result;
                });
                assert.equal(
                    colors.ground,
                    colors.sharedGround,
                    "fallback ground belongs to the shared surface palette",
                );
                assert.equal(
                    colors.label,
                    colors.sharedInk,
                    "map names use ordinary text, not a green status color",
                );
                assert.equal(colors.halo, colors.sharedPaper);
                for (const color of [colors.cluster, colors.brand, colors.selectedNavigation])
                    assert.equal(color, colors.accent);
                for (const color of [colors.ground, colors.label, colors.grid]) {
                    const [r, g, b] = color
                        .match(/[\d.]+/g)
                        .slice(0, 3)
                        .map(Number);
                    assert.ok(
                        Math.max(r, g, b) - Math.min(r, g, b) <= 13,
                        `${colorScheme}: neutral framing must not become a chromatic surface`,
                    );
                    assert.ok(
                        b >= g && g >= r,
                        `${colorScheme}: neutral framing must not have a green cast`,
                    );
                }
            },
            async (page) => {
                await page.route(
                    /\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/,
                    async (route) => {
                        const response = await route.fetch();
                        const source = await response.text();
                        assert.ok(source.includes("map = new MapLibre("));
                        await route.fulfill({
                            response,
                            body: source.replace(
                                "map = new MapLibre(",
                                "map = window.workspaceMap = new MapLibre(",
                            ),
                        });
                    },
                );
            },
        );
    }
});

for (const [input, options] of [
    ["keyboard", desktop],
    ["touch", { viewport: { width: 390, height: 900 }, isMobile: true, hasTouch: true }],
]) {
    test(`overlapping nodes at maximum zoom use the finder for ${input} selection`, async () => {
        const secondRelay = node(2, "Second relay", coordinates(23.903635, 54.8985));
        await withMap(
            options,
            async (page) => {
                const panel = page.getByRole("region", { name: "What's active", exact: true });
                const canvas = page.locator(".maplibregl-canvas");
                const hide = page.getByRole("button", { name: "Hide nodes", exact: true });
                if (await hide.isVisible()) await hide.click();
                await page.evaluate(
                    () =>
                        new Promise((resolve) => {
                            const map = window.workspaceMap;
                            map.once("idle", resolve);
                            map.setZoom(18);
                        }),
                );
                assert.equal(await page.locator(".map-overlap-stack").count(), 0);
                const camera = await readCamera(page);
                assert.equal(camera.zoom, 18);
                if (input === "keyboard") await canvas.press("Enter");
                else await canvas.tap();
                const list = panel.getByRole("listbox", { name: "Nodes in cluster", exact: true });
                await list.waitFor();
                assert.equal(await list.getByRole("option").count(), 2);
                assert.equal(
                    await page.getByRole("dialog", { name: /overlapping nodes/ }).count(),
                    0,
                );
                assert.deepEqual(await readCamera(page), camera);
                if (input === "keyboard") {
                    await panel
                        .getByRole("searchbox", { name: "Search cluster nodes" })
                        .fill("Second relay");
                    await list.getByRole("option", { name: /^Second relay/ }).waitFor();
                    await list.press("Home");
                    await list.press("Enter");
                } else {
                    await list.getByRole("option", { name: /^Second relay/ }).tap();
                }
                await panel.getByRole("heading", { name: secondRelay.name, exact: true }).waitFor();
                assert.equal(new URL(page.url()).searchParams.get("node"), secondRelay.id);
                assert.equal(
                    await page.getByRole("button", { name: "Spiderfy", exact: true }).count(),
                    0,
                );
            },
            exposeWorkspaceMap,
            {
                center: localCenter,
                readPage: () => registryPage([localRelay, secondRelay]),
            },
        );
    });
}

test("overlapping nodes use a readable finder and return to global search with keyboard focus", async () => {
    for (const width of [1440, 390, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const hide = page.getByRole("button", { name: "Hide nodes", exact: true });
                if (await hide.isVisible()) await hide.click();
                await page.evaluate(
                    () =>
                        new Promise((resolve) => {
                            const map = window.workspaceMap;
                            map.once("idle", resolve);
                            map.jumpTo({ center: [21.14, 55.71], zoom: 8 });
                        }),
                );
                const canvas = page.locator(".maplibregl-canvas");
                await canvas.focus();
                await page.keyboard.press("Enter");
                const finder = page.getByRole("region", { name: "What's active", exact: true });
                const search = finder.getByRole("searchbox");
                await search.waitFor();
                assert.ok(await search.evaluate((node) => node === document.activeElement));
                const all = finder.getByRole("button", { name: "Clear selection", exact: true });
                await all.waitFor();
                await search.press("Escape");
                assert.ok(await canvas.evaluate((node) => node === document.activeElement));
                await page.keyboard.press("Enter");
                await all.waitFor();
                const results = finder.getByRole("listbox", {
                    name: "Nodes in cluster",
                    exact: true,
                });
                const readRows = () =>
                    results.evaluate((list) =>
                        [...list.querySelectorAll('[role="option"]')].map((row) =>
                            row.getBoundingClientRect().toJSON(),
                        ),
                    );
                const clusterSize = 36;
                assert.ok((await results.getByRole("option").count()) > 0);
                assert.equal(
                    Number(await results.getByRole("option").first().getAttribute("aria-setsize")),
                    clusterSize,
                );
                const resultBounds = await results.boundingBox();
                const rows = await readRows();
                assert.ok(
                    rows.filter(
                        (row) =>
                            row.width > 0 &&
                            row.height > 0 &&
                            row.y >= resultBounds.y &&
                            row.y + row.height <= resultBounds.y + resultBounds.height,
                    ).length >= 3,
                    "at least three complete candidates fit without scrolling",
                );
                const searchBounds = await search.boundingBox();
                await results.evaluate((node) => {
                    node.scrollTop = node.scrollHeight;
                });
                // Wait for virtualization to render the new range; evaluateAll can measure rows after they detach.
                const lastCandidate = results.locator(
                    `[role="option"][aria-posinset="${clusterSize}"]`,
                );
                await lastCandidate.waitFor();
                const lastBounds = await lastCandidate.boundingBox();
                assert.ok(
                    lastBounds.y >= resultBounds.y &&
                        lastBounds.y + lastBounds.height <=
                            resultBounds.y + resultBounds.height + 1,
                    "scrolling to the bottom exposes the last candidate",
                );
                assert.ok(
                    await results.evaluate((node) => node.scrollTop > 0),
                    "the results list actually scrolled",
                );
                assert.deepEqual(
                    await search.boundingBox(),
                    searchBounds,
                    "results scroll without moving the search field",
                );
                assert.ok(
                    await search.evaluate((node) => node === document.activeElement),
                    "scrolling keeps focus in the search field",
                );
                const panel = await page.locator(".map-workspace-node-panel").boundingBox();
                for (const control of [search, all]) {
                    const bounds = await control.boundingBox();
                    assert.ok(
                        bounds.x >= panel.x && bounds.x + bounds.width <= panel.x + panel.width + 1,
                    );
                }
                const renderedRows = await readRows();
                assert.ok(
                    renderedRows.length > 0 &&
                        renderedRows.every(
                            (bounds) =>
                                bounds.width > 0 &&
                                bounds.height > 0 &&
                                bounds.x >= panel.x &&
                                bounds.x + bounds.width <= panel.x + panel.width + 1,
                        ),
                    JSON.stringify({ width, panel, renderedRows }),
                );
                assert.equal(
                    await finder.evaluate((node) => node.scrollWidth > node.clientWidth),
                    false,
                );
                await all.click();
                assert.equal(await finder.getByRole("searchbox").count(), 0);
                await finder
                    .getByRole("listbox", { name: "Nodes in view", exact: true })
                    .getByRole("option", { name: /Klaipėda 0001/ })
                    .click();
                await page.waitForFunction(
                    (id) => window.renderedMap?.selectedNameplateIds?.includes(id),
                    firstNodeId,
                );
            },
            async (page) => {
                await page.route(
                    /\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/,
                    async (route) => {
                        const response = await route.fetch();
                        await route.fulfill({
                            response,
                            body: (await response.text()).replace(
                                "map = new MapLibre(",
                                "map = window.workspaceMap = new MapLibre(",
                            ),
                        });
                    },
                );
            },
        );
    }
});

test("visible nodes show public keys, regions and independent observer and prefix indicators", async () => {
    const advert = (record, actsAsObserver, advertPathPrefixWidth, regionCode) => ({
        ...record,
        hasAcceptedAdvert: true,
        actsAsObserver,
        advertPathPrefixWidth,
        regionCode,
    });
    const nodes = [
        advert(node(1, "Room", localCenter, "ROOM_SERVER"), true, "ONE_BYTE", "SQQ"),
        advert(node(2, "Relay", localCenter), false, "ONE_BYTE", "KUN"),
        advert(node(3, "Field", localCenter, "CLIENT"), true, "TWO_BYTES", "VNO"),
        advert(node(4, null, localCenter), false, null, null),
    ];
    await withMap(
        desktop,
        async (page) => {
            const list = page.getByRole("listbox", { name: "Nodes in view" });
            const room = list.getByRole("option", { name: /Room server.*Observer.*Warning/ });
            await room.getByText("SQQ", { exact: true }).waitFor();
            assert.equal(await list.locator(".ks-role-badge").count(), 0);
            const avatar = room.locator(".ks-avatar");
            await avatar.locator(".ks-avatar-face svg").waitFor();
            await avatar.locator(".ks-avatar-observer svg").waitFor();
            await avatar.locator(".ks-avatar-warning svg").waitFor();
            const key = room.getByText("000000..000001", { exact: true });
            assert.equal(await key.getAttribute("title"), nodes[0].publicKey);
            assert.doesNotMatch(await list.textContent(), /00000000-0000-4000-8000-/);
            assert.ok(!(await room.getAttribute("title"))?.includes(firstNodeId));
            const relay = list.getByRole("option", { name: /Relay.*Warning/ });
            await relay.locator(".ks-avatar-warning").waitFor();
            assert.equal(await relay.locator(".ks-avatar-observer").count(), 0);
            const field = list.getByRole("option", { name: /Field.*Observer/ });
            await field.locator(".ks-avatar-observer").waitFor();
            assert.equal(await field.locator(".ks-avatar-warning").count(), 0);
            const unnamed = list.getByRole("option", { name: /Unnamed node/ });
            assert.equal(await unnamed.locator(".ks-map-visible-region").innerText(), "—");
            assert.equal(await unnamed.locator(".ks-avatar-mark").count(), 0);
            const grip = page.getByRole("separator", { name: "Resize map sidebar" });
            for (const bound of ["Home", "End"]) {
                await grip.press(bound);
                assert.ok(await list.evaluate((el) => el.scrollWidth <= el.clientWidth));
                assert.ok(await key.evaluate((el) => el.scrollWidth <= el.clientWidth));
            }
        },
        undefined,
        { center: localCenter, readPage: () => registryPage(nodes) },
    );
});

test("visible nodes advance the registry age on a live verified advert without a metadata change", async () => {
    const lastReceivedAt = new Date(Date.now() - 7_200_000).toISOString();
    const relay = {
        ...node(10, "LT-KM Panerys C14A 🦗", localCenter),
        regionCode: "KUN",
        lastReceivedAt,
    };
    const observer = node(11, "Station with a name wider than the narrow sidebar", localCenter);
    const packets = Promise.withResolvers();
    await withMap(
        desktop,
        async (page) => {
            const list = page.getByRole("listbox", { name: "Nodes in view" });
            const row = list.getByRole("option", { name: /Panerys/ });
            const station = list.getByRole("option", { name: /Station/ });
            const age = row.locator("time");
            assert.equal(await age.getAttribute("datetime"), lastReceivedAt);
            assert.match(await age.innerText(), /^2\s*h/);
            assert.match(await age.getAttribute("title"), /verified advert received/i);
            const grip = page.getByRole("separator", { name: "Resize map sidebar" });
            await grip.press("Home");
            await page.evaluate(() => document.fonts.ready);
            const truncated = (option) =>
                option.locator("strong").evaluate((el) => el.scrollWidth > el.clientWidth);
            assert.equal(await truncated(row), false, "The example name fits beside the age");
            assert.equal(await truncated(station), true, "Long names still truncate");
            assert.ok(await list.evaluate((el) => el.scrollWidth <= el.clientWidth));
            const [region, time] = await Promise.all([
                row.getByText("KUN", { exact: true }).boundingBox(),
                age.boundingBox(),
            ]);
            assert.ok(time.y >= region.y + region.height);
            assert.ok(await age.evaluate((el) => el.scrollWidth <= el.clientWidth));
            const send = await packets.promise;
            const arrivedAt = new Date(Date.now() - 210_000).toISOString();
            send({
                ...mapReceptions[0],
                id: nodeId(30001),
                arrivedAt,
                observer,
                packet: {
                    ...mapReceptions[0].packet,
                    payload: {
                        __typename: "AdvertPayload",
                        type: 4,
                        publicKey: relay.publicKey.toUpperCase(),
                        signatureStatus: "VERIFIED",
                    },
                },
            });
            await row.locator(`time[datetime="${arrivedAt}"]`).waitFor();
            assert.match(await age.innerText(), /^3\s*m/);
            await station.getByTitle(/verified advert arrival unknown/i).waitFor();
            assert.equal(await station.locator("time").count(), 0);
        },
        undefined,
        {
            center: localCenter,
            readPage: () => registryPage([relay, observer]),
            onPackets: (socket, id) => packets.resolve(packetSender(socket, id)),
        },
    );
});

test("node overview keeps roles and ages compact in the resized map sidebar", async () => {
    const relay = {
        ...node(1, "LT-KM Panerys C14A 🦗", localCenter),
        advertPathPrefixWidth: "ONE_BYTE",
        hasAcceptedAdvert: true,
    };
    const neighbor = {
        ...node(2, "LT-KM Vilijampolė FF", localCenter),
        publicKey: "cde0d3".padEnd(64, "0"),
        advertPathPrefixWidth: "THREE_BYTES",
        hasAcceptedAdvert: true,
    };
    const ago = (hours) => new Date(Date.now() - hours * 3_600_000).toISOString();
    const activity = {
        firstSeenAt: ago(73),
        lastReceivedAt: ago(2.5),
        lastAdvertAt: ago(3.5),
        heardIn: [{ regionCode: "VNO", lastReceivedAt: ago(4.5) }],
        neighbors: [{ id: neighbor.id, outgoing: 9, incoming: 2, observations: 11 }],
    };
    await withMap(
        desktop,
        async (page) => {
            await page.getByRole("option", { name: /Panerys/ }).click();
            const overview = page.getByRole("region", { name: "Node overview" });
            const header = overview.locator(".node-identity-line");
            const row = overview.locator(".node-neighbor");
            await row.getByText("cde0d3").waitFor();
            const grip = page.getByRole("separator", { name: "Resize map sidebar" });
            await grip.press("Home");
            await page.evaluate(() => document.fonts.ready);
            for (const line of [header, row]) {
                const badge = line.locator(".ks-role-badge");
                await badge.locator("svg").first().waitFor();
                assert.ok((await badge.boundingBox()).width < 40, "icon-only role");
                const name = line.locator("bdi, strong").first();
                const [a, b] = await Promise.all([name.boundingBox(), badge.boundingBox()]);
                assert.ok(Math.abs(a.y + a.height / 2 - b.y - b.height / 2) < 2);
                assert.ok(a.x + a.width <= b.x, "name does not overlap the role");
                assert.ok(await line.evaluate((el) => el.scrollWidth <= el.clientWidth));
            }
            assert.ok(
                await row.locator("strong").evaluate((name) => {
                    const clipped = name.scrollWidth > name.clientWidth;
                    return clipped && getComputedStyle(name).textOverflow === "ellipsis";
                }),
            );
            await header.getByRole("button", { name: /Prefix warning/ }).waitFor();
            await overview.getByRole("button", { name: /Vilijampolė FF.*Repeater.*11/ }).waitFor();
            const times = overview.locator(".node-activity time, .node-region time");
            assert.deepEqual(await times.allInnerTexts(), ["3d ago", "2h ago", "3h ago", "4h ago"]);
            assert.equal(
                await times.last().getAttribute("datetime"),
                activity.heardIn[0].lastReceivedAt,
            );
            await times.last().hover();
            await page
                .getByRole("tooltip")
                .filter({ hasText: /Last received in VNO: .*GMT/ })
                .waitFor();
            await page.keyboard.press("Escape");
            await grip.press("End");
            for (const line of [header, row]) {
                assert.ok((await line.locator(".ks-role-badge").boundingBox()).width > 40);
                assert.match(await line.innerText(), /Repeater/);
            }
        },
        undefined,
        { center: localCenter, readPage: () => registryPage([relay, neighbor]), activity },
    );
});

test("active panel switches from visible nodes to node overview and back on desktop and touch screens", async () => {
    for (const width of [1440, 390, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const showNodes = page.getByRole("button", { name: "Show nodes", exact: true });
                if (await showNodes.isVisible()) await showNodes.click();
                const panel = page.getByRole("region", { name: "What's active", exact: true });
                const list = panel.getByRole("listbox", { name: "Nodes in view", exact: true });
                await list.waitFor();
                const name = await list.getByRole("option").first().locator("strong").innerText();
                await list.focus();
                await page.keyboard.press("Home");
                await page.keyboard.press("Enter");
                const overview = panel.getByRole("region", { name: "Node overview", exact: true });
                await overview.waitFor();
                assert.equal(await panel.locator(".node-identity-line h3 bdi").innerText(), name);
                assert.equal(await panel.getByRole("listbox").count(), 0);
                await panel.getByRole("button", { name: "Back to node list", exact: true }).click();
                await list.waitFor();
                assert.equal(await overview.count(), 0);
                assert.equal(
                    await panel.evaluate((node) => node.scrollWidth > node.clientWidth),
                    false,
                );
            },
        );
    }
});

test("actual clustered map clicks list the complete cluster and individual map clicks show node overview", async () => {
    await withMap(
        { viewport: { width: 1440, height: 1000 } },
        async (page) => {
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            await page
                .getByRole("radiogroup", { name: "Clustering", exact: true })
                .getByRole("radio", { name: "On", exact: true })
                .click();
            await page.keyboard.press("Escape");
            await page.evaluate(
                () =>
                    new Promise((resolve) => {
                        const map = window.workspaceMap;
                        map.once("idle", resolve);
                        map.jumpTo({ center: [21.14, 55.71], zoom: 8 });
                    }),
            );
            const canvas = page.locator(".maplibregl-canvas");
            await canvas.focus();
            await page.keyboard.press("Enter");
            const list = page.getByRole("listbox", { name: "Nodes in cluster", exact: true });
            await list.waitFor();
            assert.equal(await page.getByRole("dialog", { name: /overlapping nodes/ }).count(), 0);
            assert.equal(
                Number(await list.getByRole("option").first().getAttribute("aria-setsize")),
                36,
            );
            await list.focus();
            await page.keyboard.press("End");
            const candidateKey = await list.evaluate(
                (element) =>
                    document
                        .getElementById(element.getAttribute("aria-activedescendant"))
                        ?.querySelector("code")?.title,
            );
            const candidateId = registryNodes.find(
                ({ publicKey }) => publicKey === candidateKey,
            )?.id;
            assert.ok(candidateId, "the active cluster candidate is rendered before selecting it");
            await page.keyboard.press("Enter");
            const node = page.getByRole("region", { name: "Node overview", exact: true });
            await node.waitFor();
            assert.ok(
                await page
                    .getByRole("region", { name: "What's active", exact: true })
                    .getByRole("heading", { level: 2 })
                    .evaluate((element) => element === document.activeElement),
                "selection moves focus to the context heading rather than a detached list",
            );
            const selectedUrl = page.url();
            assert.equal(new URL(selectedUrl).searchParams.get("node"), candidateId);
            await page.evaluate(async () => {
                const map = window.workspaceMap;
                const settled = map.once("idle");
                map.jumpTo({ center: [21.14, 55.71], zoom: 8 });
                await settled;
            });
            const clusterCamera = await readCamera(page);
            await canvas.press("Enter");
            await list.waitFor();
            assert.equal(page.url(), selectedUrl);
            await page.getByRole("searchbox", { name: "Search cluster nodes" }).press("Escape");
            await node.waitFor();
            assert.equal(page.url(), selectedUrl);
            assert.deepEqual(await readCamera(page), clusterCamera);
            await page.getByRole("button", { name: "Back to node list", exact: true }).click();
            await page.waitForURL((url) => !url.searchParams.has("node"));
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            await page
                .getByRole("radiogroup", { name: "Clustering", exact: true })
                .getByRole("radio", { name: "Off", exact: true })
                .click();
            await page.keyboard.press("Escape");
            await page.evaluate(async () => {
                const map = window.workspaceMap;
                const { features } = await map.getSource("markers").getData();
                const node = features.find((feature) =>
                    feature.properties.name.startsWith("Kaunas"),
                );
                await new Promise((resolve) => {
                    map.once("idle", resolve);
                    map.jumpTo({ center: node.geometry.coordinates, zoom: 18 });
                });
            });
            const point = await page.evaluate(() => {
                const map = window.workspaceMap;
                const feature = map.queryRenderedFeatures({ layers: ["preview-marker"] })[0];
                const p = map.project(feature.geometry.coordinates);
                return { x: p.x, y: p.y };
            });
            const bounds = await canvas.boundingBox();
            await page.mouse.click(bounds.x + point.x, bounds.y + point.y);
            await node.waitFor();
            await page.waitForFunction(() => !window.workspaceMap.isMoving());
            const packetCamera = await readCamera(page);
            const routeSource = await page.evaluate(async () => {
                window.packetRouteSource = window.workspaceMap.getSource("paths");
                return window.packetRouteSource.getData();
            });
            assert.deepEqual(routeSource.features, []);
            await page
                .getByRole("table", { name: "Packet receptions" })
                .locator("tr[data-reception-id]")
                .first()
                .locator("td")
                .first()
                .click();
            await page.getByRole("region", { name: "Packet overview", exact: true }).waitFor();
            assert.equal(await node.count(), 0, "packet replaces node context");
            assert.equal(await page.getByRole("listbox", { name: "Nodes in cluster" }).count(), 0);
            assert.deepEqual(await readCamera(page), packetCamera);
            assert.deepEqual(
                await page.evaluate(async () => ({
                    sameSource: window.workspaceMap.getSource("paths") === window.packetRouteSource,
                    data: await window.packetRouteSource.getData(),
                })),
                { sameSource: true, data: routeSource },
            );
        },
        async (page) => {
            await page.route(
                /\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/,
                async (route) => {
                    const response = await route.fetch();
                    await route.fulfill({
                        response,
                        body: (await response.text()).replace(
                            "map = new MapLibre(",
                            "map = window.workspaceMap = new MapLibre(",
                        ),
                    });
                },
            );
        },
    );
});

test("workspace settings preserve map controls and shell theme sync", async () => {
    await withMap(
        { viewport: { width: 1024, height: 900 }, colorScheme: "light" },
        async (page) => {
            const settings = page.getByRole("button", { name: "Map settings", exact: true });
            await settings.press("Enter");
            const clusters = page.getByRole("radiogroup", { name: "Clustering", exact: true });
            assert.equal(
                await clusters
                    .getByRole("radio", { name: "Off", exact: true })
                    .getAttribute("aria-checked"),
                "true",
            );
            await clusters.getByRole("radio", { name: "On", exact: true }).press("Space");
            assert.equal(
                await clusters
                    .getByRole("radio", { name: "On", exact: true })
                    .getAttribute("aria-checked"),
                "true",
            );
            await clusters.getByRole("radio", { name: "Off", exact: true }).press("Space");
            const themes = page.getByRole("radiogroup", { name: "Map theme", exact: true });
            await themes.getByRole("radio", { name: "Dark", exact: true }).press("Space");
            await page.waitForFunction(
                () =>
                    document.querySelector(".map-preview")?.getAttribute("data-map-theme") ===
                    "dark",
            );
            await themes.getByRole("radio", { name: "Light", exact: true }).press("Space");
            await page.waitForFunction(
                () =>
                    document.querySelector(".map-preview")?.getAttribute("data-map-theme") ===
                    "light",
            );
            const initialZoom = await page.evaluate(() => window.renderedMap.zoom);
            await page.getByRole("button", { name: "Zoom in", exact: true }).click();
            await page.waitForFunction(
                (zoom) => window.renderedMap.zoom >= zoom + 0.9,
                initialZoom,
            );
            await page.getByRole("button", { name: "Zoom out", exact: true }).click();
            await page.waitForFunction(
                (zoom) => Math.abs(window.renderedMap.zoom - zoom) < 0.05,
                initialZoom,
            );
            await page.getByRole("button", { name: "Zoom in", exact: true }).click();
            await page.waitForFunction(
                (zoom) => window.renderedMap.zoom >= zoom + 0.9,
                initialZoom,
            );
            const beforeFit = await page.evaluate(() => window.renderedMap.zoom);
            await page.getByRole("button", { name: "Fit all nodes", exact: true }).click();
            await page.waitForFunction((zoom) => window.renderedMap.zoom < zoom - 0.5, beforeFit);
            assert.ok(
                await page.evaluate(async () => {
                    const map = window.workspaceMap;
                    const bounds = map.getBounds();
                    const { features } = await map.getSource("markers").getData();
                    return features.every((feature) =>
                        bounds.contains(feature.geometry.coordinates),
                    );
                }),
                "Fit all nodes frames the complete located registry dataset",
            );
            await themes.getByRole("radio", { name: "Light", exact: true }).focus();
            await page.keyboard.press("Escape");
            assert.ok(await settings.evaluate((node) => node === document.activeElement));
            await page.getByRole("button", { name: "Personalization", exact: true }).click();
            await page.getByRole("radio", { name: "Dark", exact: true }).click();
            await page.waitForFunction(
                () =>
                    document.querySelector(".map-preview")?.getAttribute("data-map-theme") ===
                    "dark",
            );
        },
        async (page) => {
            await page.route(
                /\/src\/components\/map\/map-preview\.tsx(?:\?.*)?$/,
                async (route) => {
                    const response = await route.fetch();
                    await route.fulfill({
                        response,
                        body: (await response.text()).replace(
                            "map = new MapLibre(",
                            "map = window.workspaceMap = new MapLibre(",
                        ),
                    });
                },
            );
        },
    );
});

test("settings use an icon rail and concise nonmodal panel that follows the packet dock", async () => {
    for (const width of [1440, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const settings = page.getByRole("button", { name: "Map settings", exact: true });
                const layers = page.getByRole("button", { name: "Map layers", exact: true });
                assert.ok(
                    await layers.isEnabled(),
                    "layers opens a panel even while its source is unavailable",
                );
                assert.equal(
                    await layers.innerText(),
                    "",
                    "layers uses an accessible icon-only button",
                );
                const layersBounds = await layers.boundingBox();
                const settingsBounds = await settings.boundingBox();
                assert.ok(
                    layersBounds.y + layersBounds.height <= settingsBounds.y,
                    "layers sits above settings",
                );
                assert.ok(Math.abs(layersBounds.x - settingsBounds.x) < 1);
                const zoomIn = page.getByRole("button", { name: "Zoom in", exact: true });
                const zoomOut = page.getByRole("button", { name: "Zoom out", exact: true });
                const fit = page.getByRole("button", { name: "Fit all nodes", exact: true });
                const rail = await Promise.all(
                    [settings, zoomIn, zoomOut, fit].map((control) => control.boundingBox()),
                );
                assert.ok(
                    rail[0].y + rail[0].height <= rail[1].y &&
                        rail[1].y + rail[1].height <= rail[2].y + 1,
                );
                assert.ok(
                    rail[2].y + rail[2].height < rail[3].y,
                    "fit is a separate action below the zoom pair",
                );
                assert.ok(
                    rail.every((box) => Math.abs(box.x - rail[0].x) < 1),
                    "settings, zoom and fit share a vertical axis",
                );
                assert.equal(await settings.innerText(), "", "settings trigger is icon-only");
                assert.equal(await fit.innerText(), "", "fit uses an icon with an accessible name");
                await fit.click();
                assert.ok(await zoomIn.isEnabled());
                assert.ok(await zoomOut.isEnabled());
                if (width < 500)
                    assert.ok(rail.every((box) => box.width >= 44 && box.height >= 44));
                await settings.click();
                const panel = page.getByRole("region", { name: "Map settings", exact: true });
                await panel.waitFor();
                assert.equal(await settings.getAttribute("aria-expanded"), "true");
                const panelControls = await panel.getByRole("radio").evaluateAll((nodes) =>
                    nodes.map((node) => {
                        const bounds = node.getBoundingClientRect();
                        const group = node.closest('[role="radiogroup"]');
                        return {
                            name: node.textContent,
                            width: bounds.width,
                            groupWidth: group.getBoundingClientRect().width,
                            choices: group.querySelectorAll('[role="radio"]').length,
                            clipped: node.scrollWidth > node.clientWidth,
                        };
                    }),
                );
                assert.ok(
                    panelControls.every(
                        ({ width, groupWidth, choices, clipped }) =>
                            width >= groupWidth * (choices === 3 ? 0.2 : 0.4) && !clipped,
                    ),
                    `panel choices must fill their segments without clipped labels: ${JSON.stringify(panelControls)}`,
                );
                assert.equal(await page.getByRole("dialog").count(), 0);
                assert.equal(
                    (await panel.innerText()).toLowerCase().replace(/\s+/g, " "),
                    "map settings map theme light dark clustering on off scope areas on off neighbors on selected off",
                );
                const labelTypography = await panel.locator("legend").evaluateAll((nodes) =>
                    nodes.map((node) => {
                        const style = getComputedStyle(node);
                        return {
                            family: style.fontFamily,
                            size: style.fontSize,
                            weight: style.fontWeight,
                            transform: style.textTransform,
                            spacing: style.letterSpacing,
                        };
                    }),
                );
                const expectedLabel = await page.evaluate(() => ({
                    family: getComputedStyle(document.documentElement)
                        .getPropertyValue("--ks-sans")
                        .trim(),
                }));
                assert.ok(
                    labelTypography.every(
                        (style) =>
                            style.transform === "none" &&
                            style.spacing === "normal" &&
                            style.weight === "400" &&
                            style.size === "12px" &&
                            style.family === expectedLabel.family,
                    ),
                    JSON.stringify(labelTypography),
                );
                assert.equal(
                    await panel.getByRole("button", { name: "Fit all nodes", exact: true }).count(),
                    0,
                );
                const nodes = page.getByRole("region", { name: "What's active", exact: true });
                assert.equal(
                    await nodes.isVisible(),
                    width >= 768,
                    "desktop keeps both panels; mobile shows one at a time",
                );
                const assertPanelBounds = async () => {
                    const bounds = await panel.boundingBox();
                    const view = await page.locator(".map-preview-stage").boundingBox();
                    assert.ok(Math.abs(bounds.y - view.y - 8) < 2);
                    assert.ok(
                        Math.abs(bounds.y + bounds.height - (view.y + view.height - 8)) < 2,
                        "settings fills available map height",
                    );
                    assert.ok(bounds.x >= 0 && bounds.x + bounds.width <= width);
                    assert.equal(
                        await page.evaluate(() => document.documentElement.scrollHeight),
                        900,
                    );
                    assert.equal(
                        await page.evaluate(() => document.documentElement.scrollWidth),
                        width,
                    );
                };
                await assertPanelBounds();
                const initialHeight = (await panel.boundingBox()).height;
                const handle = page.getByRole("separator", {
                    name: "Resize incoming packets",
                    exact: true,
                });
                await handle.focus();
                await page.keyboard.press("Home");
                assert.ok((await panel.boundingBox()).height < initialHeight);
                await assertPanelBounds();
                await page.evaluate(() => {
                    document.documentElement.style.fontSize = "24px";
                });
                const readableChoices = await panel.getByRole("radio").evaluateAll((nodes) =>
                    nodes.map((node) => {
                        const range = document.createRange();
                        range.selectNodeContents(node);
                        const text = range.getBoundingClientRect();
                        const bounds = node.getBoundingClientRect();
                        return (
                            text.width <= bounds.width &&
                            text.height <= parseFloat(getComputedStyle(node).lineHeight) + 1
                        );
                    }),
                );
                assert.ok(
                    readableChoices.every(Boolean),
                    "enlarged mobile labels remain single-line within their controls",
                );
                const body = panel.locator(".map-preview-settings-body");
                assert.ok(
                    await body.evaluate((node) => node.scrollHeight > node.clientHeight),
                    "short settings body scrolls internally at enlarged text",
                );
                await panel
                    .getByRole("radiogroup", { name: "Neighbors" })
                    .getByRole("radio", { name: "Off", exact: true })
                    .focus();
                await page.keyboard.press("Escape");
                await panel.waitFor({ state: "hidden" });
                assert.ok(await settings.evaluate((node) => node === document.activeElement));
                await page.evaluate(() => {
                    document.documentElement.style.fontSize = "";
                });
                await settings.press("Enter");
                await panel
                    .getByRole("button", { name: "Close map settings", exact: true })
                    .click();
                assert.ok(await settings.evaluate((node) => node === document.activeElement));
                await settings.click();
                const canvas = page.locator(".maplibregl-canvas");
                await canvas.click({
                    position: { x: 3, y: (await canvas.boundingBox()).height / 2 },
                });
                assert.ok(
                    await panel.isVisible(),
                    "nonmodal settings does not dismiss on map interaction",
                );
                if (width < 500) {
                    await page.getByRole("button", { name: "Show nodes", exact: true }).click();
                    assert.equal(await panel.isVisible(), false);
                    assert.ok(await nodes.isVisible());
                    await settings.click();
                    await page
                        .getByRole("table", { name: "Packet receptions" })
                        .locator("tr[data-reception-id]")
                        .first()
                        .locator("td")
                        .first()
                        .click();
                    assert.equal(await panel.isVisible(), false);
                    await nodes
                        .getByRole("region", { name: "Packet overview", exact: true })
                        .waitFor();
                } else {
                    await page.setViewportSize({ width: 600, height: 900 });
                    await nodes.waitFor({ state: "hidden" });
                    assert.equal(
                        await nodes.isVisible(),
                        false,
                        "resizing narrow resolves simultaneous panels",
                    );
                    assert.ok(await panel.isVisible());
                }
            },
        );
    }
});

test("layers opens a panel with a disabled MeshMapper control and coordinates with other panels", async () => {
    for (const width of [1440, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const layers = page.getByRole("button", { name: "Map layers", exact: true });
                const settings = page.getByRole("button", { name: "Map settings", exact: true });
                const panel = page.getByRole("region", { name: "Map layers", exact: true });
                const settingsPanel = page.getByRole("region", {
                    name: "Map settings",
                    exact: true,
                });
                const nodes = page.getByRole("region", { name: "What's active", exact: true });
                await layers.press("Enter");
                await panel.waitFor();
                assert.equal(await layers.getAttribute("aria-expanded"), "true");
                assert.equal(
                    (await panel.innerText()).replace(/\s+/g, " "),
                    "Map layers MeshMapper",
                );
                const meshMapper = panel.getByRole("switch", { name: "MeshMapper", exact: true });
                assert.ok(await meshMapper.isDisabled());
                assert.equal(await meshMapper.getAttribute("aria-checked"), "false");
                await meshMapper.dispatchEvent("click");
                assert.equal(
                    await meshMapper.getAttribute("aria-checked"),
                    "false",
                    "disabled control cannot enable a layer",
                );
                assert.equal(await nodes.isVisible(), width >= 768);
                const bounds = await panel.boundingBox();
                const view = await page.locator(".map-preview-stage").boundingBox();
                assert.ok(Math.abs(bounds.height - view.height + 16) < 2);
                assert.ok(bounds.x >= 0 && bounds.x + bounds.width <= width);
                await page.keyboard.press("Escape");
                await panel.waitFor({ state: "hidden" });
                assert.ok(await layers.evaluate((node) => node === document.activeElement));
                await layers.click();
                await panel.getByRole("button", { name: "Close map layers", exact: true }).click();
                assert.ok(await layers.evaluate((node) => node === document.activeElement));
                await settings.click();
                await layers.click();
                assert.equal(await settingsPanel.isVisible(), false);
                assert.ok(await panel.isVisible());
                await settings.click();
                assert.equal(await panel.isVisible(), false);
                assert.ok(await settingsPanel.isVisible());
                await layers.click();
                if (width < 500) {
                    await page.getByRole("button", { name: "Show nodes", exact: true }).click();
                    assert.equal(await panel.isVisible(), false);
                    assert.ok(await nodes.isVisible());
                } else {
                    await page.setViewportSize({ width: 600, height: 900 });
                    await nodes.waitFor({ state: "hidden" });
                    assert.ok(await panel.isVisible());
                }
                assert.equal(await page.evaluate(() => document.documentElement.scrollHeight), 900);
            },
        );
    }
});

test("rail actions remain fully reachable with enlarged touch text and maximum packet height", async () => {
    await withMap(
        { viewport: { width: 320, height: 900 }, isMobile: true, hasTouch: true },
        async (page) => {
            await page.evaluate(() => {
                document.documentElement.style.fontSize = "24px";
            });
            const handle = page.getByRole("separator", {
                name: "Resize incoming packets",
                exact: true,
            });
            for (const state of ["closed", "settings", "layers", "nodes"]) {
                if (state === "settings")
                    await page.getByRole("button", { name: "Map settings", exact: true }).click();
                if (state === "layers")
                    await page.getByRole("button", { name: "Map layers", exact: true }).click();
                if (state === "nodes")
                    await page.getByRole("button", { name: "Show nodes", exact: true }).click();
                await handle.focus();
                await page.keyboard.press("Home");
                for (const name of [
                    "Map layers",
                    "Map settings",
                    "Zoom in",
                    "Zoom out",
                    "Fit all nodes",
                ]) {
                    const control = page.getByRole("button", { name, exact: true });
                    await control.focus();
                    const visible = await control.evaluate((node) => {
                        const bounds = node.getBoundingClientRect();
                        const rail = node
                            .closest(".map-preview-workspace-rail")
                            .getBoundingClientRect();
                        return (
                            bounds.top >= rail.top - 1 &&
                            bounds.bottom <= rail.bottom + 1 &&
                            bounds.height >= 44
                        );
                    });
                    assert.ok(visible, `${name} is fully exposed in ${state} state`);
                }
                assert.equal(await page.evaluate(() => document.documentElement.scrollHeight), 900);
                assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 320);
            }
        },
    );
});

test("incoming packet drawer opens directly to the table without search or filtering chrome", async () => {
    for (const width of [1440, 1024, 390, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const body = page.locator(".map-workspace-packet-body");
                const table = body.getByRole("table", { name: "Packet receptions", exact: true });
                const assertTableOnly = async () => {
                    await table.waitFor();
                    await assertThreeRowDock(page);
                    const filters = page.getByRole("button", { name: "Show filters" });
                    assert.equal((await filters.innerText()).trim(), "Filters");
                    assert.equal(await filters.locator("svg").count(), 0);
                    assert.equal(
                        await page.getByText("Not map-filtered", { exact: true }).count(),
                        0,
                    );
                    assert.equal(await body.getByRole("searchbox").count(), 0);
                    assert.equal(
                        await body
                            .locator(".ks-traffic-filters, .ks-traffic-overview, .time-histogram")
                            .count(),
                        0,
                    );
                    assert.equal(await body.getByRole("button", { name: /filters/i }).count(), 0);
                    const bounds = await table.boundingBox();
                    const header = await page.locator(".map-workspace-packet-header").boundingBox();
                    await assertPacketControls(page);
                    assert.ok(
                        Math.abs(bounds.y - header.y - header.height) < 3,
                        "table starts directly below dock header",
                    );
                    const scroller = await body.locator("[data-packet-table-scroll]").boundingBox();
                    const content = await body.boundingBox();
                    assert.ok(
                        Math.abs(scroller.height - content.height) < 3,
                        "table fills available dock height",
                    );
                };
                await assertTableOnly();
                await page.getByRole("button", { name: "Hide packets", exact: true }).click();
                await page.getByRole("button", { name: "Show packets", exact: true }).click();
                await assertTableOnly();
                if (width < 500) {
                    const scroller = body.locator("[data-packet-table-scroll]");
                    await scroller.evaluate((node) => {
                        node.scrollTop = node.scrollHeight;
                    });
                    await page.waitForFunction(
                        (node) => Number(node.getAttribute("aria-rowcount")) > 32,
                        await table.elementHandle(),
                    );
                }
            },
        );
    }
});

test("ordinary mouse-wheel scrolling zooms the workspace map without a modifier", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const initial = await page.evaluate(() => window.renderedMap.zoom);
        const canvas = await page.locator(".maplibregl-canvas").boundingBox();
        await page.mouse.move(canvas.x + canvas.width * 0.65, canvas.y + canvas.height * 0.5);
        await page.mouse.wheel(0, -450);
        await page.waitForFunction((zoom) => window.renderedMap.zoom > zoom + 0.1, initial);
        assert.equal(await page.evaluate(() => scrollY), 0);
        assert.equal(
            await page.locator(".maplibregl-cooperative-gesture-screen").isVisible(),
            false,
        );
    });
});

test("the visible-node list scrolls independently of the map", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const list = page.getByRole("listbox", { name: "Nodes in view", exact: true });
        await list.waitFor();
        const initialZoom = await page.evaluate(() => window.renderedMap.zoom);
        const header = page.locator(".map-active-header");
        const headerBounds = await header.boundingBox();
        assert.equal(
            await page
                .getByRole("region", { name: "What's active", exact: true })
                .getByRole("searchbox")
                .count(),
            0,
        );
        const count = header.locator(".map-active-count");
        assert.equal(
            Number((await count.innerText()).replaceAll(",", "")),
            Number(await list.getByRole("option").first().getAttribute("aria-setsize")),
        );
        const panel = page.locator(".map-workspace-node-panel");
        const thumb = panel.locator('[data-slot="scroll-area-thumb"]');
        const row = list.getByRole("option").first();
        const before = await row.boundingBox();
        await list.hover();
        await panel.locator('[data-slot="scroll-area-scrollbar"][data-visible]').waitFor();
        assert.deepEqual(await row.boundingBox(), before, "showing the thumb does not move rows");
        const box = await thumb.boundingBox();
        const region = await row.locator(".ks-map-visible-region").boundingBox();
        assert.ok(box.x >= region.x + region.width, "the thumb clears the region and time");
        assert.ok(box.x + box.width <= before.x + before.width + 1, "thumb overlays the row");
        const x = box.x + box.width / 2;
        const y = box.y + box.height / 2;
        await page.mouse.move(x, y);
        await page.mouse.down();
        await page.mouse.move(x + 24, y + 60, { steps: 6 });
        await page.mouse.up();
        const dragged = await list.evaluate((node) => node.scrollTop);
        assert.ok(dragged > 0, "dragging the thumb scrolls the list");
        assert.deepEqual(await header.boundingBox(), headerBounds, "scrolling does not resize");
        await list.hover();
        await page.mouse.wheel(0, 800);
        await page.waitForFunction(
            ([node, top]) => node.scrollTop > top,
            [await list.elementHandle(), dragged],
        );
        assert.deepEqual(await header.boundingBox(), headerBounds);
        assert.equal(await page.evaluate(() => window.renderedMap.zoom), initialZoom);
        assert.equal(await page.evaluate(() => scrollY), 0);
    });
});

test("Map sidebar starts at the Packets width and resizes without moving the map", async () => {
    await withMap(
        desktop,
        async (page) => {
            const panel = page.locator(".map-workspace-node-panel");
            const width = async () => (await panel.boundingBox()).width;
            const handle = page.getByRole("separator", { name: "Resize map sidebar" });
            const grip = handle.locator("svg");
            const canvas = page.locator(".maplibregl-canvas");
            const stage = await canvas.boundingBox();
            const camera = await readCamera(page);
            assert.equal(await width(), 320);
            const list = page.getByRole("listbox", { name: "Nodes in view", exact: true });
            const bounds = await panel.boundingBox();
            const lip = await grip.boundingBox();
            assert.ok(lip.x >= bounds.x + bounds.width - 1, "grip sits outside the panel");
            assert.ok(Math.abs(lip.y + lip.height / 2 - (bounds.y + bounds.height / 2)) < 1);
            const packets = page.getByRole("separator", { name: "Resize incoming packets" });
            const gripSize = (divider) =>
                divider.evaluate((el) => {
                    const { width, height } = getComputedStyle(el, "::before");
                    return [width, height];
                });
            assert.deepEqual(await gripSize(handle), (await gripSize(packets)).reverse());
            const scrollTop = await list.evaluate((node) => node.scrollTop);
            const drag = async (delta) => {
                const before = await width();
                const box = await grip.boundingBox();
                assert.ok(box.width > 0 && box.height > 0);
                const x = box.x + box.width / 2;
                const y = box.y + box.height / 2;
                await page.mouse.move(x, y);
                assert.deepEqual(await grip.boundingBox(), box, "hover keeps the grip in place");
                await page.mouse.down();
                await page.mouse.move(x + delta, y, { steps: 6 });
                await page.mouse.up();
                assert.ok(Math.abs((await width()) - before - delta) < 1);
            };
            await drag(96);
            await drag(-48);
            assert.equal(await list.evaluate((node) => node.scrollTop), scrollTop);
            const resized = await width();
            assert.deepEqual(await canvas.boundingBox(), stage);
            assert.deepEqual(await readCamera(page), camera);

            const overview = await openOverview(page, mapReceptions[2].id);
            assert.equal(await width(), resized);
            await handle.press("ArrowLeft");
            assert.ok((await width()) < resized);
            await handle.press("ArrowRight");
            assert.equal(await width(), resized);
            await page.getByRole("button", { name: "Hide nodes", exact: true }).click();
            await handle.waitFor({ state: "hidden" });
            await page.getByRole("button", { name: "Show nodes", exact: true }).click();
            await overview.waitFor();
            assert.equal(await width(), resized);
            for (const key of ["Home", "End"]) {
                await handle.press(key);
                const limit = await width();
                assert.ok(key === "Home" ? limit < 320 : limit > resized);
                await handle.press(key === "Home" ? "ArrowLeft" : "ArrowRight");
                assert.equal(await width(), limit);
                assert.ok(await overview.evaluate((el) => el.scrollWidth <= el.clientWidth));
                assert.equal(
                    new URL(page.url()).searchParams.get("reception"),
                    mapReceptions[2].id,
                );
            }
        },
        exposeWorkspaceMap,
    );
});

test("active panel fills the map height with spacing and follows packet dock resizing", async () => {
    for (const width of [1440, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const show = page.getByRole("button", { name: "Show nodes", exact: true });
                if (await show.isVisible()) await show.click();
                const geometry = async () => {
                    const stage = await page.locator(".map-preview-stage").boundingBox();
                    const panel = await page.locator(".map-workspace-node-panel").boundingBox();
                    assert.ok(Math.abs(panel.y - stage.y - 8) < 1, "small top inset");
                    assert.ok(
                        Math.abs(stage.y + stage.height - panel.y - panel.height - 8) < 1,
                        "small bottom inset",
                    );
                    return panel;
                };
                const initial = await geometry();
                if (width === 320) {
                    assert.equal(initial.width, 260);
                    assert.equal(
                        await page.getByRole("separator", { name: "Resize map sidebar" }).count(),
                        0,
                    );
                }
                const handle = page.getByRole("separator", {
                    name: "Resize incoming packets",
                    exact: true,
                });
                await handle.focus();
                await page.keyboard.press("ArrowUp");
                assert.ok((await geometry()).height < initial.height);
                await page.getByRole("button", { name: "Hide packets", exact: true }).click();
                assert.ok((await geometry()).height > initial.height);
                await page.getByRole("button", { name: "Show packets", exact: true }).click();
                await geometry();
            },
        );
    }
});

async function mapGeography() {
    const file = new URL("../../../geography/lithuania.geojson", import.meta.url);
    return {
        ...JSON.parse(await readFile(file, "utf8")),
        associations: {
            scopes: { "#lt": "LT", "#kun": "KUN", "#ka": "KA", "#km": "KM", "#vm": "VM" },
            territories: { KUN: "KUN" },
        },
    };
}

async function checkScopeBanner(page, name, scope) {
    const banner = page.locator(".map-intended-area");
    await banner.getByText(name, { exact: true }).waitFor();
    await banner.getByText(scope, { exact: true }).waitFor();
    assert.doesNotMatch(await banner.innerText(), /Not reception coverage/);
    const stage = await page.locator(".map-preview-stage").boundingBox();
    const box = await banner.boundingBox();
    assert.ok(box.y > stage.y + stage.height / 2 && box.y + box.height <= stage.y + stage.height);
    assert.ok(box.x >= stage.x && box.x + box.width <= stage.x + stage.width);
}

test("Map draws only the selected packet's intended area, independent of where it was heard", async () => {
    const rows = ["#kun", "#ka", "#km", "#unknown", null].map((scopeName, index) => {
        const row = mapReceptions[index];
        return {
            ...row,
            sharedPayloadId: null,
            packet: { ...row.packet, routeType: "TRANSPORT_FLOOD", scopeName },
        };
    });
    await withMap(
        desktop,
        async (page) => {
            const select = (index) =>
                page.locator(`tr[data-reception-id="${rows[index].id}"]`).press("Enter");
            const fit = page.getByRole("button", { name: "Fit area", exact: true });
            const checkOverlay = async (area) => {
                await page.waitForFunction((name) => {
                    const map = window.workspaceMap;
                    if (map.isMoving() || !map.isSourceLoaded("intended-area")) return false;
                    return ["intended-area-fill", "intended-area-outline"].every((layer) => {
                        const actual = map.queryRenderedFeatures({ layers: [layer] });
                        return name
                            ? actual.length && actual.every((item) => item.properties.name === name)
                            : !actual.length;
                    });
                }, area);
                if (!area) return page.locator(".map-intended-area").waitFor({ state: "hidden" });
                await page.locator(".map-intended-area").getByText(area, { exact: true }).waitFor();
            };
            await checkOverlay();
            for (const [index, name] of ["Pietų Lietuva", "Kauno apskritis", "Kaunas"].entries()) {
                await select(index);
                await checkScopeBanner(page, name, rows[index].packet.scopeName);
                if (index === 0) {
                    const toggle = page.getByRole("switch", { name: "Scope areas" });
                    const off = await page.evaluate(async () => {
                        const { agent } = await import("/tests/app-agent.mjs");
                        return agent.act({ steps: [{ ref: "Scope areas", action: "toggle" }] });
                    });
                    assert.ok(off.ok, off.error?.message);
                    assert.ok(!(await toggle.isChecked()));
                    await toggle.press("Space");
                    assert.ok(await toggle.isChecked());
                    const result = await page.evaluate(async () => {
                        const { agent } = await import("/tests/app-agent.mjs");
                        return agent.act({ steps: [{ ref: "Fit area", action: "press" }] });
                    });
                    assert.equal(result.ok, true, result.error?.message);
                } else await fit.press("Enter");
                await checkOverlay(name);
            }
            await select(3);
            await checkOverlay();
            await select(2);
            await checkOverlay("Kaunas");
            await select(4);
            await checkOverlay();
            await select(2);
            await checkOverlay("Kaunas");
            await page.getByRole("button", { name: "Back to node list", exact: true }).click();
            await checkOverlay();
        },
        async (page) => {
            await exposeWorkspaceMap(page);
            await enableMapAgent(page);
        },
        {
            geography: await mapGeography(),
            center: localCenter,
            readPage: () => registryPage([localRelay]),
            readHistory: () => receptionConnection(rows),
            readOverview: (id) => rows.find((row) => row.id === id),
        },
    );
});

test("Scope areas follows the inspected reception and restores the group's #lt outline", async () => {
    const reception = mapReceptions[2];
    const group = reception.sharedPayloadId;
    await withMap(
        desktop,
        async (page) => {
            const area = page.locator(".map-intended-area");
            await checkScopeBanner(page, "Kaunas", "#km");
            await page.getByRole("button", { name: "Back to group overview" }).click();
            await checkScopeBanner(page, "Lietuva", "#lt");
            const resize = page.getByRole("separator", { name: "Resize map sidebar" });
            await resize.press("End");
            const panel = await page.locator(".map-workspace-node-panel").boundingBox();
            assert.ok((await area.boundingBox()).x > panel.x + panel.width);
            const check = (visible) =>
                page.waitForFunction(async (visible) => {
                    const source = window.workspaceMap.getSource("intended-area");
                    const data = await source.getData();
                    return visible ? data.id === "LT" : data.features?.length === 0;
                }, visible);
            await check(true);
            const toggle = area.getByRole("switch", { name: "Scope areas" });
            const fit = area.getByRole("button", { name: "Fit area", exact: true });
            assert.ok(await toggle.isChecked());
            await toggle.click();
            await check(false);
            assert.ok(await fit.isDisabled());
            await checkScopeBanner(page, "Lietuva", "#lt");
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            const options = page.getByRole("radiogroup", { name: "Scope areas" });
            const on = options.getByRole("radio", { name: "On", exact: true });
            assert.ok(await options.getByRole("radio", { name: "Off", exact: true }).isChecked());
            await on.click();
            await check(true);
            assert.ok(await toggle.isChecked());
            assert.ok(await fit.isEnabled());
            await checkScopeBanner(page, "Lietuva", "#lt");
            assert.equal(new URL(page.url()).searchParams.get("group"), group);
        },
        exposeWorkspaceMap,
        {
            geography: await mapGeography(),
            search: { packetMode: "groups", group, reception: reception.id, inspect: "reception" },
            readPage: () => registryPage([localRelay]),
            readOverview: () => ({
                ...reception,
                packet: { ...reception.packet, routeType: "TRANSPORT_FLOOD", scopeName: "#km" },
            }),
            readGroup(operation, variables) {
                if (!operation.includes("Group") || operation === "GroupMapAssessments") return;
                const data = structuredClone(mapReceptionResponse(operation, variables));
                const item = data.meshPacketGroupById ?? data.meshPacketGroups.edges[0].node;
                item.scopeName = "#lt";
                return { data };
            },
        },
    );
});

test("Fit area reveals the selected group's intended area on mobile", async () => {
    const group = mapReceptions[2].sharedPayloadId;
    await withMap(
        {
            viewport: { width: 360, height: 800 },
            isMobile: true,
            hasTouch: true,
            colorScheme: "dark",
        },
        async (page) => {
            await page.locator(`tr[data-reception-id="${group}"] td`).first().tap();
            await checkScopeBanner(page, "Vilnius", "#vm");
            await page.getByRole("button", { name: "Fit area", exact: true }).tap();
            await page.getByRole("button", { name: "Show nodes", exact: true }).waitFor();
            await page.waitForFunction(() => {
                const map = window.workspaceMap;
                return (
                    !map.isMoving() &&
                    map
                        .queryRenderedFeatures({ layers: ["intended-area-outline"] })
                        .some(({ properties }) => properties.name === "Vilnius")
                );
            });
            await addMapCredits(page);
            const credits = page.locator(".maplibregl-ctrl-attrib");
            const link = credits.locator("a");
            await link.waitFor({ state: "attached" });
            if (!(await link.isVisible())) await credits.locator("summary").tap();
            await link.waitFor();
            const banner = await page.locator(".map-intended-area").boundingBox();
            const stage = await page.locator(".map-preview-stage").boundingBox();
            assert.ok(banner.y + banner.height <= (await credits.boundingBox()).y);
            assert.ok(Math.abs(banner.x + banner.width / 2 - (stage.x + stage.width / 2)) < 2);
            assert.equal(await page.evaluate(() => document.body.scrollWidth), 360);
        },
        exposeWorkspaceMap,
        {
            geography: await mapGeography(),
            center: localCenter,
            readPage: () => registryPage([localRelay]),
            search: { packetMode: "groups" },
            readGroup(operation, variables) {
                if (!operation.includes("Group") || operation === "GroupMapAssessments") return;
                const data = structuredClone(mapReceptionResponse(operation, variables));
                const item = data.meshPacketGroupById ?? data.meshPacketGroups.edges[0].node;
                item.scopeName = "#vm";
                return { data };
            },
        },
    );
});

test("incoming receptions activate packet overview in the side panel and clear stale node context", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const table = page.getByRole("table", { name: "Packet receptions", exact: true });
        await table.waitFor();
        const first = table.locator("tr[data-reception-id]").first();
        const id = await first.getAttribute("data-reception-id");
        await first.locator("td").first().click();
        const panel = page.getByRole("region", { name: "What's active", exact: true });
        const details = panel.getByRole("region", { name: "Packet overview", exact: true });
        await details.waitFor();
        await panel
            .getByRole("heading", { name: "Reception details", level: 3, exact: true })
            .waitFor();
        assert.equal(
            await details.getByRole("heading", { name: "Packet overview", exact: true }).count(),
            0,
            "packet overview has no duplicate body title",
        );
        for (const name of ["Server arrival", "Heard by observer"])
            await details.getByText(name, { exact: true }).waitFor();
        assert.equal(await details.getByText("Other hearings").count(), 0);
        assert.equal(
            await table.locator("tr[data-selected]").getAttribute("data-reception-id"),
            id,
        );
        const code = await first.locator("td").first().innerText();
        assert.ok((await details.innerText()).includes(code));
        assert.equal(
            await page.getByRole("region", { name: "Reception details", exact: true }).count(),
            0,
        );
        await first.focus();
        await page.keyboard.press("ArrowDown");
        const second = table.locator("tr[data-selected]");
        assert.notEqual(await second.getAttribute("data-reception-id"), id);
        assert.ok(
            await second.evaluate((node) => node === document.activeElement),
            "packet browsing keeps focus in the table",
        );
        assert.ok(
            (await details.innerText()).includes(await second.locator("td").first().innerText()),
        );
        await panel.getByRole("button", { name: "Back to node list", exact: true }).click();
        await details.waitFor({ state: "hidden" });
        const scroller = page.locator("[data-packet-table-scroll]");
        await scroller.evaluate((node) => {
            node.scrollTop = node.scrollHeight;
        });
        await page.waitForFunction(
            (node) => Number(node.getAttribute("aria-rowcount")) > 32,
            await table.elementHandle(),
        );
        await page.getByRole("button", { name: "Hide packets", exact: true }).click();
        await table.waitFor({ state: "hidden" });
        await page.getByRole("button", { name: "Show packets", exact: true }).click();
        await table.waitFor();
        assert.match(await page.getByRole("main").innerText(), /not filtered by map position/i);
    });
});

async function overviewExamples(page) {
    const ids = await page
        .locator("tr[data-reception-id]")
        .evaluateAll((rows) => rows.map((row) => row.dataset.receptionId));
    return mapReceptions.filter((row) => ids.includes(row.id)).map(mapOverviewExample);
}

async function openOverview(page, id) {
    await page
        .getByRole("table", { name: "Packet receptions", exact: true })
        .locator(`tr[data-reception-id="${id}"] td`)
        .first()
        .click();
    const overview = page.getByRole("region", { name: "Packet overview", exact: true });
    await overview.waitFor();
    await page.locator(`[data-overview-reception="${id}"]`).waitFor();
    const example = mapOverviewExample(mapReceptions.find((row) => row.id === id));
    if (example.otherHearings.length)
        await overview.getByRole("button", { name: "View packet group" }).waitFor();
    else assert.equal(await overview.getByText("View packet group").count(), 0);
    return overview;
}

test("Map browsing keeps the packet facts and scroll position stable through a delayed read", async () => {
    const [first, second] = mapReceptions.slice(2, 4);
    const release = Promise.withResolvers();
    await withMap(
        { viewport: { width: 1440, height: 760 } },
        async (page) => {
            const overview = await openOverview(page, first.id);
            const next = page.getByRole("button", { name: "Next", exact: true });
            const geometry = () =>
                page.locator(".map-active-panel").evaluate((root) => {
                    const position = (selector) => {
                        const box = root.querySelector(selector)?.getBoundingClientRect();
                        return box && [box.x, box.y];
                    };
                    return {
                        next: position('[aria-label="Next"]'),
                        code: position(".packet-identity-line"),
                        arrival: position(".group-arrivals"),
                        signal: position(".group-arrivals dt:nth-of-type(4)"),
                        summary: position('[aria-label="Summary"]'),
                    };
                });
            await overview.evaluate((element) => {
                element.scrollTop = 64;
            });
            assert.equal(await overview.evaluate((element) => element.scrollTop), 64);
            const before = await geometry();
            assert.ok(before.signal && before.summary);
            try {
                await next.click();
                await page.waitForURL((url) => url.searchParams.get("reception") === second.id);
                await page.locator(".ks-reception-details-scroll").waitFor();
                assert.deepEqual(await geometry(), before, "pending reception");
            } finally {
                release.resolve();
            }
            await page.locator(`[data-overview-reception="${second.id}"]`).waitFor();
            assert.deepEqual(await geometry(), before, "loaded reception");
            assert.ok(await next.evaluate((button) => document.activeElement === button));
            await page.getByRole("button", { name: "Previous", exact: true }).click();
            await page.locator(`[data-overview-reception="${first.id}"]`).waitFor();
            assert.deepEqual(await geometry(), before, "return to cached reception");
        },
        undefined,
        {
            async readOverview(id) {
                if (id === second.id) await release.promise;
                return mapReceptions.find((row) => row.id === id);
            },
        },
    );
});

test("Map shows assessment evidence and switches reception and exact packet together", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const examples = await overviewExamples(page);
        const example = examples.find(
            (item) =>
                item.packet?.path.hops.length === 3 &&
                item.otherHearings.some((other) => other.samePacket) &&
                item.otherHearings.some((other) => !other.samePacket),
        );
        assert.ok(
            example,
            "visible mock receptions cover candidate evidence and both hearing relationships",
        );
        const overview = await openOverview(page, example.reception.row.id);
        assert.equal(
            await overview
                .locator("dt")
                .filter({ hasText: /^(Reception|Packet|Payload) ID$/ })
                .count(),
            0,
            "internal IDs are not overview facts",
        );
        assert.doesNotMatch(await overview.innerText(), /feb10000-0000-4000-8000-/);
        assert.equal(await overview.getByText("Synthetic fixture", { exact: true }).count(), 0);
        assert.doesNotMatch(
            await overview.innerText(),
            /not a combined path|Shared payload does not mean|Open a hearing to inspect/,
        );
        const exact = overview.locator(".packet-reception-code");
        const originalPacket = await exact.innerText();
        const triggers = overview.getByRole("button", { name: /^Inspect hop/ });
        assert.equal(await triggers.count(), 3);
        await triggers.nth(0).press("Enter");
        const picker = page.getByRole("dialog", { name: /^Hop / });
        await picker.getByRole("button", { name: "Evidence", exact: true }).click();
        await picker.getByText("Assessment pick", { exact: true }).waitFor();
        assert.match(await picker.innerText(), /Neighbour support/);
        await page.keyboard.press("Escape");
        await triggers.nth(1).press("Space");
        await picker.getByRole("radio").nth(1).waitFor();
        assert.equal(await picker.getByRole("radio").count(), 2);
        await page.keyboard.press("Escape");
        await triggers.nth(2).click();
        await picker.getByText(/No candidates for this prefix/).waitFor();
        assert.equal(await picker.getByRole("radio").count(), 0);
        assert.equal(await picker.getByRole("link").count(), 0);
        await page.keyboard.press("Escape");
        await overview.getByRole("button", { name: "View packet group" }).press("Enter");
        const group = page.locator("[data-overview-group]");
        await group.getByRole("button", { name: /KUN, 3 receptions/ }).waitFor();
        const same = example.otherHearings.find((other) => other.samePacket);
        const sameButton = group
            .locator("button.group-reception")
            .filter({ hasText: same.observer });
        await sameButton.focus();
        const top = await group.evaluate((node) => node.scrollTop);
        await sameButton.press("Enter");
        await page.waitForFunction(
            (id) =>
                document.querySelector("[data-overview-reception]")?.dataset.overviewReception ===
                id,
            same.row.id,
        );
        assert.equal(
            await exact.innerText(),
            originalPacket,
            "another reception of identical bytes retains exact packet facts",
        );
        const back = page.getByRole("button", { name: /Back to group/ });
        await back.press("Enter");
        await sameButton.waitFor();
        assert.ok(await sameButton.evaluate((node) => node === document.activeElement));
        assert.equal(await group.evaluate((node) => node.scrollTop), top);
        const different = example.otherHearings.find((other) => !other.samePacket);
        const differentButton = group
            .locator("button.group-reception")
            .filter({ hasText: different.observer });
        await differentButton.click();
        await page.waitForFunction(
            (id) =>
                document.querySelector("[data-overview-reception]")?.dataset.overviewReception ===
                id,
            different.row.id,
        );
        assert.notEqual(await exact.innerText(), originalPacket);
        assert.equal(new URL(page.url()).searchParams.get("reception"), different.row.id);
    });
});

test("overview distinguishes unknown reception, missing decode, empty history, missing assessment and TRACE", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const examples = await overviewExamples(page);
        for (const kind of [
            "signal",
            "decode",
            "empty",
            "assessment",
            "trace",
            "direct",
            "flood",
        ]) {
            const example = examples.find((item) =>
                kind === "signal"
                    ? item.reception.rssi === null
                    : kind === "decode"
                      ? item.packet === null
                      : kind === "empty"
                        ? item.packet?.path.status === "Empty"
                        : kind === "assessment"
                          ? item.packet?.path.kind !== "trace" &&
                            item.packet?.path.status === "Unavailable"
                          : item.packet?.path.kind === kind,
            );
            assert.ok(example, `visible mock receptions include ${kind}`);
            const overview = await openOverview(page, example.reception.row.id);
            const text = await overview.innerText();
            assert.doesNotMatch(text, /\b(Partial|Empty|Assessed)\b|No assessment recorded/);
            if (kind === "signal") assert.match(text, /RSSI\s+Unknown\s+SNR\s+Unknown/);
            if (kind === "decode") {
                assert.match(text, /Packet decode failed/);
                assert.equal(
                    await overview.getByRole("button", { name: /^Inspect hop/ }).count(),
                    0,
                );
            }
            if (kind === "empty") assert.match(text, /no hops/i);
            if (kind === "assessment") assert.doesNotMatch(text, /no hops|not supported/i);
            if (kind === "trace") {
                assert.match(text, /SNR samples, not a node path/);
                assert.equal(
                    await overview.getByRole("button", { name: /^Inspect hop/ }).count(),
                    0,
                );
            }
            if (kind === "direct") assert.match(text, /Remaining route/);
            if (kind === "flood") assert.match(text, /Flood[\s\S]*Path[\s\S]*Prefix width/i);
        }
    });
});

test("Vertical path pins focus the source and observer only when located", async () => {
    const source = node(1, "Alytus", coordinates(24.05, 54.4));
    const observer = node(2, "Utena", coordinates(25.6, 55.5));
    const missing = node(3, "Unlocated", null);
    const rows = [source, missing].map((sender, index) => {
        const row = mapReceptions[9 + index];
        return {
            ...row,
            observer: { ...row.observer, publicKey: observer.publicKey },
            packet: {
                ...row.packet,
                payload: {
                    __typename: "AnonymousRequestPayload",
                    type: 7,
                    publicKey: sender.publicKey,
                },
            },
        };
    });
    await withMap(
        desktop,
        async (page) => {
            const overview = await openOverview(page, rows[0].id);
            await overview.getByLabel("Vertical path", { exact: true }).click();
            const focused = (target) =>
                page.waitForFunction(({ longitude, latitude }) => {
                    const map = window.workspaceMap;
                    const point = map.project([longitude, latitude]);
                    const stage = map.getContainer().getBoundingClientRect();
                    const sidebar = document
                        .querySelector(".map-sidebar-resize")
                        .getBoundingClientRect();
                    const centerX = (stage.right + sidebar.right) / 2 - stage.left;
                    return (
                        !map.isMoving() &&
                        Math.abs(point.x - centerX) < 2 &&
                        Math.abs(point.y - stage.height / 2) < 2
                    );
                }, target.location);
            await overview
                .getByRole("button", { name: "Focus source on map: Alytus" })
                .press("Enter");
            await focused(source);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({
                    steps: [{ ref: "Focus observer on map: Utena", action: "press" }],
                });
            });
            assert.ok(result.ok, result.error?.message);
            await focused(observer);
            assert.equal(new URL(page.url()).searchParams.get("reception"), rows[0].id);
            await openOverview(page, rows[1].id);
            await overview.getByText("Unlocated · No location", { exact: true }).waitFor();
            assert.equal(
                await overview.getByRole("button", { name: /Focus source on map/ }).count(),
                0,
            );
            await overview.getByRole("button", { name: "Focus observer on map: Utena" }).waitFor();
        },
        async (page) => {
            await exposeWorkspaceMap(page);
            await enableMapAgent(page);
        },
        {
            center: localCenter,
            readPage: () => registryPage([source, observer, missing]),
            readHistory: () => receptionConnection(rows),
            readOverview: (id) => rows.find((row) => row.id === id),
        },
    );
});

test("unsupported direct routes keep their recorded prefixes in the map overview", async () => {
    const direct = mapReceptions.find((item) => item.packet.routeType === "TRANSPORT_DIRECT");
    await withMap(
        desktop,
        async (page) => {
            const overview = await openOverview(page, direct.id);
            await overview.getByText(/not supported/i).waitFor();
            assert.doesNotMatch(await overview.innerText(), /Assessed|No remaining hops/);
            for (const [index, hop] of direct.packet.pathHops.entries()) {
                const trigger = overview.getByRole("button", {
                    name: new RegExp(`^Inspect hop ${index + 1}: ${hop.prefix}\\b`, "i"),
                });
                await trigger.waitFor();
            }
        },
        undefined,
        {
            readOverview: (id) => {
                assert.equal(id, direct.id);
                return {
                    ...direct,
                    pathAssessment: {
                        ...direct.pathAssessment,
                        status: "UNSUPPORTED_DIRECT_ASSESSMENT",
                        hops: [],
                    },
                };
            },
        },
    );
});

test("overview scrolls internally with readable evidence at narrow and enlarged text in both themes", async () => {
    for (const colorScheme of ["light", "dark"])
        for (const width of [1440, 320]) {
            await withMap(
                {
                    viewport: { width, height: 900 },
                    colorScheme,
                    ...(width === 320 ? { isMobile: true, hasTouch: true } : {}),
                },
                async (page) => {
                    await page.evaluate(() => {
                        document.documentElement.style.fontSize = "24px";
                    });
                    const example = (await overviewExamples(page)).find(
                        (item) => item.packet?.path.hops.length === 3 && item.otherHearings.length,
                    );
                    assert.ok(example);
                    const overview = await openOverview(page, example.reception.row.id);
                    await overview.getByRole("button", { name: /^Inspect hop 2:/ }).press("Enter");
                    await page.getByRole("dialog", { name: /^Hop 2/ }).waitFor();
                    await page.keyboard.press("Escape");
                    const bounds = await overview.evaluate((node) => ({
                        width: node.clientWidth,
                        scrollWidth: node.scrollWidth,
                        height: node.clientHeight,
                        scrollHeight: node.scrollHeight,
                    }));
                    assert.equal(
                        bounds.scrollWidth,
                        bounds.width,
                        "overview has no horizontal scrolling",
                    );
                    assert.ok(
                        bounds.scrollHeight > bounds.height,
                        "content scrolls inside the overview",
                    );
                    const actions = overview.getByRole("button", { name: "View packet group" });
                    await actions.last().focus();
                    assert.ok(
                        await actions.last().evaluate((node) => {
                            const rect = node.getBoundingClientRect();
                            const frame = node
                                .closest("[data-overview-reception]")
                                .getBoundingClientRect();
                            return (
                                rect.top >= frame.top - 1 &&
                                rect.bottom <= frame.bottom + 1 &&
                                rect.height >= 44
                            );
                        }),
                        "parent group remains reachable by keyboard",
                    );
                    assert.deepEqual(
                        await page.evaluate(() => [
                            document.documentElement.scrollWidth,
                            document.documentElement.scrollHeight,
                        ]),
                        [width, 900],
                    );
                    assert.ok(
                        await page
                            .getByRole("button", { name: "Zoom in", exact: true })
                            .isVisible(),
                    );
                    assert.ok(
                        await page
                            .getByRole("button", { name: "Hide packets", exact: true })
                            .isVisible(),
                    );
                    assert.ok(
                        await page
                            .getByRole("navigation", { name: "Main navigation", exact: true })
                            .isVisible(),
                    );
                },
            );
        }
});

test("SDK agents discover prefix evidence and parent group by their accessible names", async () => {
    await withMap(
        { viewport: { width: 1440, height: 1000 } },
        async (page) => {
            const example = (await overviewExamples(page)).find(
                (item) => item.packet?.path.hops.length === 3 && item.otherHearings.length,
            );
            await openOverview(page, example.reception.row.id);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const snapshot = () =>
                    agent
                        .snapshot()
                        .filter((entry) => !entry.offPage && entry.component !== "more");
                const controls = snapshot();
                const evidence = controls.find(
                    (entry) =>
                        entry.component === "button" && entry.label?.startsWith("Inspect hop 1:"),
                );
                const browse = controls.find((entry) => entry.label === "View packet group");
                const opened = await agent.act({
                    steps: [
                        {
                            ref: evidence.ref,
                            action: "press",
                        },
                    ],
                });
                return {
                    unnamed: controls
                        .filter((entry) => !entry.label)
                        .map((entry) => entry.component),
                    opened,
                    evidence,
                    browse,
                };
            });
            assert.deepEqual(result.unnamed, []);
            assert.ok(result.evidence);
            assert.ok(result.browse);
            assert.equal(result.opened.ok, true, result.opened.error?.message);
            await page.getByRole("button", { name: "Evidence", exact: true }).click();
            assert.ok(
                await page.getByText("Assessment pick", { exact: true }).isVisible(),
                "the hop discovered by the agent exposes assessment evidence",
            );
            await page.keyboard.press("Escape");
            const switched = await page.evaluate(async (ref) => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref, action: "press" }] });
            }, result.browse.ref);
            assert.equal(switched.ok, true, switched.error?.message);
            await page.locator('[data-overview-group] [aria-current="true"]').waitFor();
            assert.equal(
                new URL(page.url()).searchParams.get("reception"),
                example.reception.row.id,
            );
        },
        enableMapAgent,
    );
});

test("mobile map and dock fit above the bottom navigation in both themes", async () => {
    for (const width of [320, 390])
        for (const colorScheme of ["light", "dark"]) {
            await withMap(
                { viewport: { width, height: 844 }, colorScheme, isMobile: true, hasTouch: true },
                async (page) => {
                    assert.equal(
                        await page.evaluate(
                            () => document.documentElement.scrollWidth > innerWidth,
                        ),
                        false,
                    );
                    assert.equal(
                        await page.evaluate(
                            () => document.documentElement.scrollHeight > innerHeight + 1,
                        ),
                        false,
                    );
                    const canvas = await page.locator(".maplibregl-canvas").boundingBox();
                    assert.ok(canvas.width >= width - 4 && canvas.height >= 250);
                    assert.ok(canvas.y + canvas.height <= 844, "map fits the viewport");
                    const nav = page.getByRole("navigation", {
                        name: "Main navigation",
                        exact: true,
                    });
                    assert.ok(await nav.isVisible());
                    const navBounds = await nav.boundingBox();
                    assert.ok(Math.abs(navBounds.y + navBounds.height - 844) < 1);
                    assert.equal(
                        await nav
                            .getByRole("link", { name: "Map", exact: true })
                            .getAttribute("aria-current"),
                        "page",
                    );
                    const dockBounds = await page.locator(".map-workspace-packets").boundingBox();
                    assert.ok(
                        dockBounds.y + dockBounds.height <= navBounds.y + 1,
                        "navigation never covers packet rows",
                    );
                    for (const label of ["Packets", "Channels", "Map", "Nodes", "More"]) {
                        const item = nav.getByRole(label === "More" ? "button" : "link", {
                            name: label,
                            exact: true,
                        });
                        assert.ok(
                            await item.locator("span").isVisible(),
                            `${label} keeps its visible label`,
                        );
                        assert.ok((await item.boundingBox()).height >= 44);
                    }
                    const zoom = page.getByRole("button", { name: "Zoom in", exact: true });
                    assert.ok(await zoom.isVisible());
                    await zoom.tap();
                    assert.equal(await page.locator(".map-workspace-fixture").count(), 0);
                    assert.ok(
                        await page
                            .getByRole("button", { name: "Retry basemap", exact: true })
                            .isVisible(),
                        "failed basemap retains recovery",
                    );
                    const headers = await page
                        .getByRole("table", { name: "Packet receptions", exact: true })
                        .getByRole("columnheader")
                        .evaluateAll((nodes) =>
                            nodes
                                .filter((node) => node.checkVisibility())
                                .map((node) => node.textContent),
                        );
                    assert.ok(
                        headers.some((header) => header.includes("Summary")),
                        "mobile table includes a readable summary",
                    );
                    assert.ok(headers.length <= 4, "mobile receptions use compact columns");
                },
            );
        }
});

test("incoming packets resize by pointer and keyboard and retain size when hidden", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const handle = page.getByRole("separator", {
            name: "Resize incoming packets",
            exact: true,
        });
        const pane = page.locator(".map-workspace-packets");
        const initial = await pane.boundingBox();
        const grip = await handle.boundingBox();
        await page.mouse.move(grip.x + grip.width / 2, grip.y + grip.height / 2);
        await page.mouse.down();
        await page.mouse.move(grip.x + grip.width / 2, grip.y - 100, { steps: 8 });
        await page.mouse.up();
        const dragged = await pane.boundingBox();
        assert.ok(dragged.height > initial.height + 75);
        await handle.focus();
        const value = Number(await handle.getAttribute("aria-valuenow"));
        await page.keyboard.press("ArrowUp");
        assert.ok(Number(await handle.getAttribute("aria-valuenow")) < value);
        assert.ok((await pane.boundingBox()).height > dragged.height);
        const expanded = await pane.boundingBox();
        await page.getByRole("button", { name: "Hide packets", exact: true }).click();
        assert.ok((await pane.boundingBox()).height < 65);
        await page.getByRole("button", { name: "Show packets", exact: true }).click();
        assert.ok(Math.abs((await pane.boundingBox()).height - expanded.height) < 2);
        await page.getByRole("radio", { name: "Groups", exact: true }).click();
        await pane.getByText("G-000002", { exact: true }).waitFor();
        assert.ok(Math.abs((await pane.boundingBox()).height - expanded.height) < 2);
        await handle.focus();
        await page.keyboard.press("Home");
        const maximized = await pane.boundingBox();
        assert.ok(maximized.height <= 750 && maximized.height > expanded.height);
        await page.keyboard.press("End");
        assert.ok((await pane.boundingBox()).height < maximized.height);
        assert.equal(
            await page.evaluate(() => document.documentElement.scrollHeight > innerHeight + 1),
            false,
        );
    });
});

test("packet toggle is a centered ghost chevron when open and closed with keyboard activation", async () => {
    for (const width of [1440, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                const toggle = page.locator(".map-workspace-packet-toggle");
                const initialPane = await page.locator(".map-workspace-packets").boundingBox();
                const paths = [];
                for (const expanded of [true, false]) {
                    assert.equal(await toggle.getAttribute("aria-expanded"), String(expanded));
                    assert.equal(
                        await toggle.getAttribute("aria-label"),
                        expanded ? "Hide packets" : "Show packets",
                    );
                    assert.equal(await toggle.innerText(), "");
                    await page.mouse.move(width - 1, 0);
                    const style = await toggle.evaluate((node) => {
                        const style = getComputedStyle(node);
                        return { background: style.backgroundColor, border: style.borderTopColor };
                    });
                    assert.deepEqual(style, {
                        background: "rgba(0, 0, 0, 0)",
                        border: "rgba(0, 0, 0, 0)",
                    });
                    const button = await toggle.boundingBox();
                    const icon = await toggle.locator("svg").boundingBox();
                    assert.equal(icon.width, 20);
                    assert.equal(icon.height, 20);
                    assert.ok(
                        Math.abs(button.x + button.width / 2 - icon.x - icon.width / 2) < 0.5,
                    );
                    assert.ok(
                        Math.abs(button.y + button.height / 2 - icon.y - icon.height / 2) < 0.5,
                    );
                    if (width < 500) assert.ok(button.width >= 44 && button.height >= 44);
                    paths.push(await toggle.locator("path").getAttribute("d"));
                    await toggle.focus();
                    await page.keyboard.press(expanded ? "Enter" : "Space");
                    assert.ok(await toggle.evaluate((node) => node === document.activeElement));
                    assert.equal(await toggle.getAttribute("aria-expanded"), String(!expanded));
                    assert.equal(
                        await page.locator("#incoming-packets-body").isVisible(),
                        !expanded,
                    );
                }
                assert.notEqual(paths[0], paths[1]);
                assert.ok(
                    Math.abs(
                        (await page.locator(".map-workspace-packets").boundingBox()).height -
                            initialPane.height,
                    ) < 2,
                );
            },
        );
    }
});

test("packet dock shrinks to one reception row before snapping closed and restores its size", async () => {
    for (const width of [1440, 320]) {
        for (const fontSize of [16, 24]) {
            const history = Promise.withResolvers();
            await withMap(
                {
                    viewport: { width, height: 900 },
                    ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
                },
                async (page) => {
                    await page.evaluate((size) => {
                        document.documentElement.style.fontSize = `${size}px`;
                    }, fontSize);
                    // Keep scrollbar allocation stable so it cannot accidentally trigger row measurement.
                    await page.locator("[data-packet-table-scroll]").evaluate((scroller) => {
                        scroller.style.overflowY = "scroll";
                    });
                    await page.evaluate(
                        () =>
                            new Promise((resolve) =>
                                requestAnimationFrame(() => requestAnimationFrame(resolve)),
                            ),
                    );
                    assert.equal(await page.locator("[data-reception-id]").count(), 0);
                    history.resolve(
                        receptionConnection(mapReceptions.slice(0, 32), "next-receptions"),
                    );
                    await page.locator("[data-reception-id]").first().waitFor();
                    await assertThreeRowDock(page);
                    const pane = page.locator(".map-workspace-packets");
                    const handle = page.getByRole("separator", {
                        name: "Resize incoming packets",
                        exact: true,
                    });
                    const expected = await pane.evaluate((node) => {
                        const scroller = node.querySelector("[data-packet-table-scroll]");
                        const row = scroller.querySelector("[data-reception-id]");
                        return {
                            collapsed: node
                                .querySelector(".map-workspace-packet-header")
                                .getBoundingClientRect().height,
                            minimum:
                                node
                                    .querySelector(".map-workspace-packet-header")
                                    .getBoundingClientRect().height +
                                scroller.querySelector("thead").getBoundingClientRect().height +
                                row.getBoundingClientRect().height +
                                scroller.offsetHeight -
                                scroller.clientHeight,
                        };
                    });
                    const resizeTo = async (height, steps = 6) => {
                        const grip = await handle.boundingBox();
                        const current = await pane.boundingBox();
                        const x = grip.x + grip.width / 2;
                        const y = grip.y + grip.height / 2;
                        const target = y + current.height - height;
                        if (width < 500) {
                            const session = await page.context().newCDPSession(page);
                            await session.send("Input.dispatchTouchEvent", {
                                type: "touchStart",
                                touchPoints: [{ x, y }],
                            });
                            await session.send("Input.dispatchTouchEvent", {
                                type: "touchMove",
                                touchPoints: [{ x, y: target }],
                            });
                            await session.send("Input.dispatchTouchEvent", {
                                type: "touchEnd",
                                touchPoints: [],
                            });
                            await session.detach();
                        } else {
                            await page.mouse.move(x, y);
                            await page.mouse.down();
                            await page.mouse.move(x, target, { steps });
                            await page.mouse.up();
                        }
                    };
                    await resizeTo((expected.minimum + expected.collapsed) / 2 - 5, 1);
                    assert.notEqual(
                        await pane.getAttribute("data-collapsed"),
                        null,
                        "the first resize after delayed history uses the one-row snap threshold",
                    );
                    await page.getByRole("button", { name: "Show packets", exact: true }).click();
                    await resizeTo(expected.minimum - 2);
                    assert.equal(await pane.getAttribute("data-collapsed"), null);
                    const minimum = await pane.boundingBox();
                    assert.ok(
                        Math.abs(minimum.height - expected.minimum) < 2,
                        JSON.stringify({ width, fontSize, expected, minimum }),
                    );
                    const scroller = pane.locator("[data-packet-table-scroll]");
                    const capacity = await scroller.evaluate((node) => {
                        const row = node.querySelector("[data-reception-id]");
                        const header = node.querySelector("thead").getBoundingClientRect();
                        const rowBounds = row.getBoundingClientRect();
                        const visibleBody = node.clientHeight - header.height;
                        node.scrollTop += rowBounds.y - header.bottom;
                        return { visibleBody, rowHeight: rowBounds.height };
                    });
                    assert.ok(
                        Math.abs(capacity.visibleBody - capacity.rowHeight) < 2,
                        "table body has space for exactly one row, not a status row plus a reception",
                    );
                    const row = await pane.locator("[data-reception-id]").first().boundingBox();
                    assert.ok(
                        row.y + row.height <= minimum.y + minimum.height + 1,
                        "one reception fits after scrolling past the feed-status marker",
                    );
                    await resizeTo((expected.minimum + expected.collapsed) / 2 - 5);
                    assert.notEqual(await pane.getAttribute("data-collapsed"), null);
                    assert.ok(Math.abs((await pane.boundingBox()).height - expected.collapsed) < 2);
                    await page.getByRole("button", { name: "Show packets", exact: true }).click();
                    assert.ok(
                        Math.abs((await pane.boundingBox()).height - minimum.height) < 2,
                        "reopening restores the one-row size",
                    );
                    await handle.focus();
                    await page.keyboard.press("ArrowUp");
                    const enlarged = await pane.boundingBox();
                    assert.ok(enlarged.height > minimum.height);
                    await page.keyboard.press("Enter");
                    assert.notEqual(await pane.getAttribute("data-collapsed"), null);
                    await page.keyboard.press("Enter");
                    assert.ok(Math.abs((await pane.boundingBox()).height - enlarged.height) < 2);
                    assert.equal(
                        await page.evaluate(() => document.documentElement.scrollHeight),
                        900,
                    );
                },
                undefined,
                { readHistory: () => history.promise },
            );
        }
    }
});

async function addMapCredits(page) {
    await page.evaluate(() => {
        const map = window.workspaceMap;
        map.addSource("credits", {
            type: "geojson",
            data: { type: "FeatureCollection", features: [] },
            attribution:
                'OpenFreeMap © <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>',
        });
        map.addLayer({ id: "credits", type: "circle", source: "credits" });
    });
}

test("Map attribution text and links follow the map theme, including the collapsed info control", async () => {
    await withMap(
        { ...desktop, colorScheme: "light" },
        async (page) => {
            await addMapCredits(page);
            const credits = page.locator(".maplibregl-ctrl-attrib");
            const link = credits.getByRole("link", { name: "OpenStreetMap" });
            const info = credits.locator("summary");
            await link.waitFor();
            const colors = () =>
                credits.evaluate((element) => ({
                    background: getComputedStyle(element).backgroundColor,
                    text: getComputedStyle(element).color,
                    link: getComputedStyle(element.querySelector("a")).color,
                }));
            const light = await colors();
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            const theme = page.getByRole("radiogroup", { name: "Map theme" });
            await theme.getByRole("radio", { name: "Dark" }).click();
            await page.locator('.map-preview[data-map-theme="dark"]').waitFor();
            const dark = await colors();
            const luminance = (color) => {
                const [r, g, b] = color.match(/\d+/g).map((value) => {
                    const c = Number(value) / 255;
                    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
                });
                return 0.2126 * r + 0.7152 * g + 0.0722 * b;
            };
            for (const color of [dark.text, dark.link])
                assert.ok((luminance(color) + 0.05) / (luminance(dark.background) + 0.05) >= 4.5);
            await link.press("Escape");
            await link.waitFor({ state: "hidden" });
            assert.equal((await colors()).background, dark.background);
            assert.ok(await info.evaluate((element) => element.matches(":focus-visible")));
            await page.getByRole("button", { name: "Close map settings" }).click();
            await info.hover();
            await link.waitFor();
            assert.equal(
                await link.getAttribute("href"),
                "https://www.openstreetmap.org/copyright",
            );
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            await theme.getByRole("radio", { name: "Light" }).click();
            await page.locator('.map-preview[data-map-theme="light"]').waitFor();
            assert.deepEqual(await colors(), light);
        },
        exposeWorkspaceMap,
    );
});

test("ready workspace omits metadata chrome and collapsed packets fit their header", async () => {
    for (const width of [1440, 320]) {
        await withMap(
            {
                viewport: { width, height: 900 },
                ...(width < 500 ? { isMobile: true, hasTouch: true } : {}),
            },
            async (page) => {
                await page.goto(`${origin}/map`);
                await page.locator('.map-preview[data-basemap-state="ready"]').waitFor();
                assert.equal(await page.locator(".map-preview-map-meta").count(), 0);
                assert.equal(await page.locator(".map-workspace-fixture").count(), 0);
                await page.getByRole("button", { name: "Hide packets", exact: true }).click();
                const header = await page.locator(".map-workspace-packet-header").boundingBox();
                const pane = await page.locator(".map-workspace-packets").boundingBox();
                assert.ok(
                    Math.abs(header.height - pane.height) < 2,
                    "collapsed dock has no empty residual strip",
                );
                const nav = page.getByRole("navigation", { name: "Main navigation" });
                assert.ok(
                    Math.abs(
                        pane.y + pane.height - (width < 500 ? (await nav.boundingBox()).y : 900),
                    ) < 2,
                );
            },
            async (page) => {
                await page.context().route("https://tiles.openfreemap.org/**", (route) => {
                    const url = new URL(route.request().url());
                    if (url.pathname.startsWith("/styles/"))
                        return route.fulfill({
                            headers: { "access-control-allow-origin": "*" },
                            json: {
                                version: 8,
                                sources: {},
                                layers: [
                                    {
                                        id: "background",
                                        type: "background",
                                        paint: { "background-color": "#edf3ef" },
                                    },
                                ],
                            },
                        });
                    if (url.pathname === "/planet")
                        return route.fulfill({
                            headers: { "access-control-allow-origin": "*" },
                            json: { tilejson: "3.0.0", tiles: [], minzoom: 0, maxzoom: 14 },
                        });
                    return route.abort();
                });
            },
        );
    }
});

test("small node edge toggle hides the panel without moving or reframing the map", async () => {
    await withMap({ viewport: { width: 1440, height: 1000 } }, async (page) => {
        const canvas = page.locator(".maplibregl-canvas");
        const initial = await canvas.boundingBox();
        const zoom = await page.evaluate(() => window.renderedMap.zoom);
        const toggle = page.getByRole("button", { name: "Hide nodes", exact: true });
        const bounds = await toggle.boundingBox();
        const header = await page.locator(".map-active-header").boundingBox();
        const panel = page.locator(".map-workspace-node-panel");
        assert.equal(
            await panel.evaluate((node) => getComputedStyle(node).borderTopRightRadius),
            "0px",
        );
        assert.equal(
            await toggle.evaluate((node) => getComputedStyle(node).borderLeftWidth),
            "0px",
        );
        assert.ok(bounds.width <= 32, "desktop edge tab stays narrow");
        assert.ok(
            Math.abs(bounds.height - header.height) < 1,
            "open tab matches the titlebar height",
        );
        await toggle.click();
        await page
            .getByRole("listbox", { name: "Nodes in view", exact: true })
            .waitFor({ state: "hidden" });
        const show = page.getByRole("button", { name: "Show nodes", exact: true });
        assert.ok(
            await show.evaluate((node) => parseFloat(getComputedStyle(node).borderLeftWidth) > 0),
        );
        assert.ok((await show.boundingBox()).x < 20);
        assert.ok(
            (await show.boundingBox()).height <= 32,
            "collapsed tab retains compact control height",
        );
        assert.deepEqual(await canvas.boundingBox(), initial);
        assert.equal(await page.evaluate(() => window.renderedMap.zoom), zoom);
        await show.press("Enter");
        await page.getByRole("listbox", { name: "Nodes in view", exact: true }).waitFor();
        assert.deepEqual(await canvas.boundingBox(), initial);
    });
});

test("mobile incoming packets support touch resizing and activate the shared overview without a modal", async () => {
    await withMap(
        { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            const handle = page.getByRole("separator", {
                name: "Resize incoming packets",
                exact: true,
            });
            const pane = page.locator(".map-workspace-packets");
            const initial = await pane.boundingBox();
            const grip = await handle.boundingBox();
            const session = await page.context().newCDPSession(page);
            const x = Math.round(grip.x + grip.width / 2),
                y = Math.round(grip.y + grip.height / 2);
            await session.send("Input.dispatchTouchEvent", {
                type: "touchStart",
                touchPoints: [{ x, y }],
            });
            await session.send("Input.dispatchTouchEvent", {
                type: "touchMove",
                touchPoints: [{ x, y: y - 100 }],
            });
            await session.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
            assert.ok((await pane.boundingBox()).height > initial.height + 75);
            const resized = await handle.boundingBox();
            const top = Math.round(resized.y + resized.height / 2);
            await session.send("Input.dispatchTouchEvent", {
                type: "touchStart",
                touchPoints: [{ x, y: top }],
            });
            await session.send("Input.dispatchTouchEvent", {
                type: "touchMove",
                touchPoints: [{ x, y: top + 60 }],
            });
            await page.locator(".map-workspace-split[data-dragging]").waitFor();
            await session.send("Input.dispatchTouchEvent", {
                type: "touchCancel",
                touchPoints: [],
            });
            await waitForDockRelease(page);
            const table = page.getByRole("table", { name: "Packet receptions", exact: true });
            await table.locator("tr[data-reception-id]").first().locator("td").first().tap();
            const panel = page.getByRole("region", { name: "What's active", exact: true });
            const overview = panel.getByRole("region", { name: "Packet overview", exact: true });
            await overview.waitFor();
            const bounds = await panel.boundingBox();
            assert.ok(bounds.x >= 0 && bounds.x + bounds.width <= 390);
            assert.equal(
                await page.getByRole("dialog", { name: "Reception details", exact: true }).count(),
                0,
            );
            await panel.getByRole("button", { name: "Back to node list", exact: true }).tap();
            await overview.waitFor({ state: "hidden" });
            assert.equal(
                await page.evaluate(() => document.documentElement.scrollWidth > innerWidth),
                false,
            );
        },
    );
});

async function enableMapAgent(page) {
    await page.route(`${origin}/map?mapDiagnostics&packetMode=receptions`, async (route) => {
        const response = await route.fetch();
        const html = await response.text();
        const body = html.replace(
            /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
            'src="/tests/app-agent.mjs"',
        );
        assert.notEqual(body, html);
        await route.fulfill({ response, body });
    });
}

test("SDK agents can discover and operate the map workspace controls", async () => {
    await withMap(
        { viewport: { width: 1440, height: 1000 } },
        async (page) => {
            await page.getByRole("button", { name: "Find node", exact: true }).click();
            const result = await page.evaluate(async (id) => {
                const { agent } = await import("/tests/app-agent.mjs");
                const controls = agent
                    .snapshot()
                    .filter((entry) => !entry.offPage && entry.component !== "more");
                const unnamed = controls
                    .filter((entry) => !entry.label)
                    .map((entry) => entry.component);
                const find = (label) => {
                    const entry = controls.find((entry) => entry.label === label);
                    if (!entry) throw new Error(`Missing SDK control: ${label}`);
                    return entry.ref;
                };
                const changed = await agent.act({
                    steps: [
                        {
                            ref: find("Name or node ID"),
                            action: "setValue",
                            args: [id],
                        },
                    ],
                });
                return {
                    unnamed,
                    ok: changed.ok,
                    error: changed.error?.message,
                    resize: controls.find((entry) => entry.label === "Resize incoming packets")
                        ?.component,
                    sidebar: controls.find((entry) => entry.label === "Map sidebar layout")
                        ?.component,
                };
            }, firstNodeId);
            assert.deepEqual(result.unnamed, []);
            assert.equal(result.ok, true, result.error);
            assert.ok(result.resize, "resize handle is exposed to the SDK agent");
            assert.equal(
                result.sidebar,
                result.resize,
                "both resize handles are exposed to the SDK agent",
            );
            await page.getByRole("option", { name: /Klaipėda 0001/ }).waitFor();
            await page.getByRole("button", { name: "Map settings", exact: true }).click();
            const settingsResult = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const controls = agent
                    .snapshot()
                    .filter((entry) => !entry.offPage && entry.component !== "more");
                const required = [
                    "Map settings",
                    "Close map settings",
                    "Show filters",
                    "Map theme",
                    "Clustering",
                    "Scope areas",
                    "Neighbors",
                    "Fit all nodes",
                    "Zoom in",
                    "Zoom out",
                ];
                const missing = required.filter(
                    (label) => !controls.some((entry) => entry.label === label),
                );
                const steps = [
                    { label: "Map theme", action: "setValue", args: ["dark"] },
                    { label: "Clustering", action: "setValue", args: ["on"] },
                    { label: "Scope areas", action: "setValue", args: ["off"] },
                    { label: "Neighbors", action: "setValue", args: ["off"] },
                    { label: "Zoom in", action: "press" },
                    { label: "Zoom out", action: "press" },
                    { label: "Fit all nodes", action: "press" },
                ].map(({ label, ...step }) => ({
                    ref: controls.find((entry) => entry.label === label)?.ref,
                    ...step,
                }));
                const changed = missing.length ? null : await agent.act({ steps });
                return {
                    missing,
                    unnamed: controls
                        .filter((entry) => !entry.label)
                        .map((entry) => entry.component),
                    ok: changed?.ok,
                    error: changed?.error?.message,
                };
            });
            assert.deepEqual(settingsResult.missing, []);
            assert.deepEqual(settingsResult.unnamed, []);
            assert.equal(settingsResult.ok, true, settingsResult.error);
            assert.ok(
                await page
                    .getByRole("radiogroup", { name: "Neighbors" })
                    .getByRole("radio", { name: "Off", exact: true })
                    .isChecked(),
            );
            await page.waitForFunction(
                () =>
                    document.querySelector(".map-preview")?.getAttribute("data-map-theme") ===
                    "dark",
            );
            assert.equal(
                await page
                    .getByRole("radiogroup", { name: "Clustering", exact: true })
                    .getByRole("radio", { name: "On", exact: true })
                    .getAttribute("aria-checked"),
                "true",
            );
            await page.getByRole("button", { name: "Map layers", exact: true }).click();
            const layerControls = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const controls = agent
                    .snapshot()
                    .filter((entry) => !entry.offPage && entry.component !== "more");
                return {
                    unnamed: controls
                        .filter((entry) => !entry.label)
                        .map((entry) => entry.component),
                    meshMapper: controls.find((entry) => entry.label === "MeshMapper")?.component,
                };
            });
            assert.deepEqual(layerControls.unnamed, []);
            assert.equal(layerControls.meshMapper, "switch");
        },
        enableMapAgent,
    );
});
