import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";

test(
    "Nodes sorts and filters the live registry without resubscribing",
    { timeout: 30000 },
    async (t) => {
        const gateway = "http://127.0.0.1:5100";
        const savedGateway = process.env.PULSAS_GATEWAY_URL;
        process.env.PULSAS_GATEWAY_URL = gateway;
        t.after(() => {
            if (savedGateway === undefined) delete process.env.PULSAS_GATEWAY_URL;
            else process.env.PULSAS_GATEWAY_URL = savedGateway;
        });
        const vite = await createServer({
            cacheDir: "../../.tmp/vite-node-registry-test",
            server: { port: 0, hmr: false, watch: null },
            logLevel: "silent",
        });
        t.after(() => vite.close());
        await vite.listen();
        const origin = `http://127.0.0.1:${vite.httpServer.address().port}`;
        const browser = await chromium.launch({
            executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
            ignoreDefaultArgs: ["--hide-scrollbars"],
            args: [
                "--use-angle=swiftshader",
                "--enable-unsafe-swiftshader",
                "--disable-features=OverlayScrollbar",
            ],
        });
        t.after(() => browser.close());
        const page = await browser.newPage({
            reducedMotion: "reduce",
            serviceWorkers: "block",
            hasTouch: true,
        });
        await page.addInitScript(() => {
            Object.defineProperty(navigator, "clipboard", {
                value: {
                    writeText: async (value) => {
                        window.copiedKey = value;
                    },
                },
            });
        });
        page.setDefaultTimeout(5000);
        const errors = [];
        page.on("pageerror", (error) => errors.push(error.message));

        let pages = 0;
        const node = {
            id: "2c63ad42-b656-42ef-aa8d-92fa53bececa",
            name: "Snapshot",
            publicKey: "abcd",
            advertPathPrefixWidth: null,
            role: null,
            sourceType: "ObservedAdvert",
            regionCode: null,
            location: null,
        };
        const relay = {
            ...node,
            id: "984ae81a-ed3d-4c33-aa01-2f9e6142cbed",
            name: "Relay 10",
            sourceType: "observed_advert",
            regionCode: "VNO",
            publicKey: "ef123456".repeat(8),
            advertPathPrefixWidth: "ONE_BYTE",
            role: "REPEATER",
            location: { latitude: 55.71, longitude: 21.14 },
        };
        const sensor = {
            ...node,
            id: "22773009-2e47-4e15-95bb-f57d79725dff",
            name: "Relay 2",
            publicKey: "9876abcd".repeat(8),
            advertPathPrefixWidth: "THREE_BYTES",
            role: "SENSOR",
            sourceType: "MeshCoreMap",
            regionCode: "KUN",
            location: { latitude: 54.9, longitude: 23.9 },
        };
        const received = "2026-03-15T12:15:00Z";
        const receptionIds = Array.from(
            { length: 6 },
            (_, index) => `1fede147-d765-485d-bb7e-618453fe800${index}`,
        );
        let failMore = true;
        const extraNodes = [];
        const secondRelay = {
            ...relay,
            id: "60ef744b-47b6-4e16-a4cf-dca35bb75df1",
            name: "Relay 11",
            publicKey: "ab123456".repeat(8),
        };
        const quietRelays = [1, 2, 3].map((n) => ({
            ...relay,
            id: `68700f37-9f7d-4fed-8a67-98271c57622${n}`,
            name: n === 3 ? "LT-KM Vilijampolė FF" : `Quiet ${n}`,
            publicKey: `558056a${n}`.repeat(8),
            advertPathPrefixWidth: null,
        }));
        let pendingActivity;
        let pendingReceptions;
        await page.route("**/*", async (route) => {
            const url = new URL(route.request().url());
            if (url.origin !== origin) return route.abort();
            if (url.pathname !== "/graphql") return route.continue();
            const { operationName, query, variables } = route.request().postDataJSON();
            const empty = { edges: [], pageInfo: { hasNextPage: false, endCursor: null } };
            if (operationName === "NodeActivity") {
                await pendingActivity?.promise;
                if (quietRelays.some((item) => item.id === variables.id)) {
                    const meshNodeActivity = {
                        firstSeenAt: null,
                        lastReceivedAt: null,
                        lastAdvertAt: received,
                        heardIn: [],
                        neighbors: [],
                    };
                    return route.fulfill({ json: { data: { meshNodeActivity } } });
                }
                const meshNodeActivity =
                    variables.id === relay.id || variables.id === secondRelay.id
                        ? {
                              firstSeenAt: received,
                              lastReceivedAt: received,
                              lastAdvertAt: received,
                              heardIn: [{ regionCode: "KUN", lastReceivedAt: received }],
                              neighbors: [
                                  { id: sensor.id, outgoing: 10, incoming: 2, observations: 12 },
                              ],
                          }
                        : null;
                return route.fulfill({ json: { data: { meshNodeActivity } } });
            }
            if (operationName === "NodeAdvertReceptions") {
                await pendingReceptions?.promise;
                if (variables.id !== relay.id && variables.id !== secondRelay.id)
                    return route.fulfill({ json: { data: { meshNodeAdvertReceptions: empty } } });
                const more = variables.after === "next";
                if (more && failMore) {
                    failMore = false;
                    return route.fulfill({ status: 503 });
                }
                const edges = (more ? receptionIds.slice(5) : receptionIds.slice(0, 5)).map(
                    (id) => ({
                        node: {
                            id,
                            arrivedAt: received,
                            heardAt: null,
                            rssi: -82,
                            snr: 8.5,
                            region: { code: "VNO" },
                            packet: { __typename: "MeshPacket", pathHops: [{ prefix: "ed" }] },
                        },
                    }),
                );
                return route.fulfill({
                    json: {
                        data: {
                            meshNodeAdvertReceptions: {
                                edges,
                                pageInfo: { hasNextPage: !more, endCursor: more ? "end" : "next" },
                            },
                        },
                    },
                });
            }
            if (operationName === "PacketHistory")
                return route.fulfill({ json: { data: { meshPacketReceptions: empty } } });
            if (operationName === "PacketGroupHistory")
                return route.fulfill({ json: { data: { meshPacketGroups: empty } } });
            if (operationName === "PacketGroupHistogram")
                return route.fulfill({
                    json: { data: { meshPacketGroupHistogram: emptyPacketHistogram } },
                });
            if (operationName === "PacketFilterOptions")
                return route.fulfill({ json: { data: { observers: empty, regions: empty } } });
            if (operationName === "PacketReceptionHistogram")
                return route.fulfill({
                    json: { data: { meshPacketReceptionHistogram: emptyPacketHistogram } },
                });
            if (operationName === "InitialMapCenter")
                return route.fulfill({ json: { data: { initialMapCenter: null } } });
            pages++;
            assert.match(query, /meshNodes/);
            assert.match(query, /advertPathPrefixWidth/);
            assert.match(query, /minimumAdvertPrefixBytes/);
            return route.fulfill({
                json: {
                    data: {
                        minimumAdvertPrefixBytes: 2,
                        meshNodes: {
                            edges: [{ node }, { node: relay }, { node: sensor }, ...extraNodes],
                            pageInfo: { hasNextPage: false, endCursor: null },
                        },
                    },
                },
            });
        });

        const subscriptions = [];
        await page.routeWebSocket("**/*", (socket) => {
            if (socket.url() !== "ws://127.0.0.1:5100/graphql/ws") return socket.close();
            const operation = { socket };
            subscriptions.push(operation);
            socket.onMessage((raw) => {
                const message = JSON.parse(raw);
                if (message.type === "connection_init")
                    socket.send(JSON.stringify({ type: "connection_ack" }));
                if (
                    message.type === "subscribe" &&
                    message.payload.query.includes("meshNodeChanged")
                )
                    operation.id = message.id;
                if (message.type === "complete" && message.id === operation.id)
                    operation.completed = true;
            });
        });

        await page.goto(`${origin}/packets`);
        await page.getByRole("heading", { name: "Packets", level: 1 }).waitFor();
        const readRegistry = () =>
            page.evaluate(async (id) => {
                const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
                const { nodesById, loadStatus, loadGeneration } = nodeRegistryStore.getState();
                return { name: nodesById.get(id)?.name, loadStatus, loadGeneration };
            }, node.id);
        await page.waitForFunction(async () => {
            const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
            const { liveActivityStore } = await import("/src/live-activity.ts");
            return (
                nodeRegistryStore.getState().loadStatus === "complete" &&
                liveActivityStore.getState().transportStatus === "connected"
            );
        });
        assert.deepEqual(await readRegistry(), {
            name: "Snapshot",
            loadStatus: "complete",
            loadGeneration: 1,
        });
        const active = subscriptions.filter((operation) => operation.id);
        assert.equal(active.length, 1, "StrictMode must leave only one subscribed socket");
        assert.equal(pages, 1, "StrictMode must not start a throwaway HTTP load");
        const pagesBeforeNavigation = pages;

        await page.getByRole("link", { name: "Nodes", exact: true }).click();
        await page.waitForURL(`${origin}/nodes`);
        const main = page.getByRole("main");
        await main.getByRole("heading", { name: "Nodes", level: 1 }).waitFor();
        const search = main.getByRole("searchbox", { name: "Search nodes" });
        const snapshot = main.getByText("Snapshot", { exact: true });
        await snapshot.waitFor();
        const table = main.getByRole("table");
        await table.waitFor();
        const content = await main.boundingBox();
        const bounds = await table.boundingBox();
        assert.ok(bounds.width >= content.width * 0.95, "Nodes uses the full workspace width");
        const name = table.getByRole("columnheader", { name: /name/i });
        const rows = table.getByRole("row").filter({ hasText: /Snapshot|Relay/ });
        const relayRow = rows.filter({ hasText: "Relay 10" });
        const role = relayRow.getByRole("cell", { name: "Repeater", exact: true });
        const tint = () => role.evaluate((cell) => getComputedStyle(cell).backgroundColor);
        const idleTint = await tint();
        await role.hover();
        assert.equal(await tint(), idleTint);
        assert.deepEqual(await table.getByRole("columnheader").allInnerTexts(), [
            "Prefix",
            "Type",
            "Name",
            "Public key",
            "Region",
            "Location",
        ]);
        assert.equal(await relayRow.getByRole("cell").nth(1).innerText(), "Repeater");
        assert.equal(await relayRow.getByRole("cell").nth(2).innerText(), relay.name);
        assert.equal(await relayRow.getByRole("cell").first().innerText(), "ef");
        assert.equal(await rows.first().getByRole("cell").first().innerText(), "9876ab");
        assert.equal(await rows.last().getByRole("cell").first().innerText(), "—");
        async function expectDelayedHint(trigger, text) {
            await trigger.evaluate((button) => {
                const tip = document.getElementById(button.getAttribute("aria-describedby"));
                performance.clearMeasures("hint-delay");
                button.addEventListener("pointerenter", () => performance.mark("hint-hover"), {
                    once: true,
                });
                const observer = new MutationObserver(() => {
                    if (!tip.hasAttribute("data-open")) return;
                    performance.measure("hint-delay", "hint-hover");
                    observer.disconnect();
                });
                observer.observe(tip, { attributes: true, attributeFilter: ["data-open"] });
            });
            await trigger.hover();
            await page.getByRole("tooltip").filter({ hasText: text }).waitFor();
            const delay = await page.evaluate(
                () => performance.getEntriesByName("hint-delay")[0].duration,
            );
            assert.ok(
                delay >= 550 && delay < 850,
                `${text} opened after ${delay} ms, expected 600 ms`,
            );
        }
        const warning = table.getByRole("button", { name: /Prefix warning/ });
        await expectDelayedHint(warning, /1-byte prefix.*minimum is 2 bytes/);
        await warning.click();
        assert.equal(await page.getByRole("heading", { name: "Node overview" }).count(), 0);
        await page.mouse.move(0, 0);
        await page.keyboard.press("Escape");
        assert.equal(await name.getAttribute("aria-sort"), "ascending");
        assert.match(await rows.first().innerText(), /Relay 2/);
        await name.getByRole("button").press("Enter");
        assert.equal(await name.getAttribute("aria-sort"), "descending");
        assert.match(await rows.first().innerText(), /Snapshot/);
        const region = table.getByRole("columnheader", { name: "Region" });
        await region.getByRole("button").click();
        const regionCells = rows.locator("td:nth-child(5)");
        assert.deepEqual(await regionCells.allInnerTexts(), ["KUN", "VNO", "—"]);
        await region.getByRole("button").click();
        assert.deepEqual(await regionCells.allInnerTexts(), ["VNO", "KUN", "—"]);
        const prefix = table.getByRole("columnheader", { name: /prefix/i });
        await prefix.click({ position: { x: 2, y: 8 } });
        assert.equal(await prefix.getAttribute("aria-sort"), "ascending");
        assert.match(await rows.first().innerText(), /Relay 2/);
        await prefix.getByRole("button").click();
        assert.match(await rows.first().innerText(), /Relay 10/);
        assert.match(await rows.last().innerText(), /Snapshot/);
        await search.fill("relay");
        const sensorRow = rows.filter({ hasText: "Relay 2" });
        await relayRow.press("ArrowDown");
        await sensorRow.and(page.locator(":focus")).waitFor();
        await page.keyboard.press("ArrowDown");
        assert.ok(await sensorRow.evaluate((row) => row === document.activeElement));
        assert.equal(page.url(), `${origin}/nodes`);
        await page.keyboard.press("ArrowUp");
        await relayRow.and(page.locator(":focus")).waitFor();
        await page.keyboard.press("Enter");
        await page.waitForURL(`${origin}/nodes?node=${relay.id}`);
        await page.keyboard.press("ArrowDown");
        await page.waitForURL(`${origin}/nodes?node=${sensor.id}`);
        await sensorRow.and(page.locator(":focus[aria-current]")).waitFor();
        await main.getByRole("heading", { name: sensor.name }).waitFor();
        await main
            .getByRole("region", { name: "Node overview" })
            .getByText("MeshCore Map", { exact: true })
            .waitFor();
        await page.keyboard.press("ArrowRight");
        await main
            .getByRole("region", { name: "Node overview" })
            .and(page.locator(":focus"))
            .waitFor();
        await page.goBack();
        await page.waitForURL(`${origin}/nodes`);
        assert.equal(await search.inputValue(), "relay");
        const type = main.getByRole("combobox", { name: /type/i });
        await type.click();
        await page.getByRole("option", { name: "Repeater", exact: true }).click();
        assert.equal(await rows.count(), 1);
        assert.match(await rows.innerText(), /Relay 10/);
        assert.match(await rows.innerText(), /55\.71.*21\.14/);
        await role.click();
        const overview = main.getByRole("region", { name: "Node overview" });
        await overview.waitFor();
        await overview.getByText("Observed advert", { exact: true }).waitFor();
        await overview.locator(".node-identity").getByText("VNO", { exact: true }).waitFor();
        const identity = overview.locator(".node-identity > .node-identity-line");
        assert.equal(await identity.getByText("ef", { exact: true }).count(), 0);
        await identity.getByRole("button", { name: /Prefix warning for Relay 10/ }).waitFor();
        const avatar = identity.locator('[aria-hidden="true"]').filter({ hasText: /^R[1E]?$/ });
        await avatar.waitFor();
        const avatarColor = await avatar.evaluate((el) => getComputedStyle(el).backgroundColor);
        assert.notEqual(avatarColor, "rgba(0, 0, 0, 0)");
        assert.ok(
            (await avatar.boundingBox()).x <
                (await identity.getByText(relay.name, { exact: true }).boundingBox()).x,
        );
        assert.ok(Math.abs((await overview.boundingBox()).width - 400) < 1);
        const selectedUrl = `${origin}/nodes?node=${relay.id}`;
        await page.waitForURL(selectedUrl);
        assert.equal(await tint(), idleTint);
        for (const container of [relayRow, overview]) {
            const mapLink = container.getByRole("link", { name: /on map/ });
            const icon = mapLink.locator('svg[aria-hidden="true"]');
            await icon.waitFor();
            const linkBounds = await mapLink.boundingBox();
            assert.ok((await icon.boundingBox()).x > linkBounds.x + linkBounds.width / 2);
        }
        const times = overview.locator(".node-activity").getByRole("button");
        await expectDelayedHint(times.nth(0), /First verified advert received/);
        await expectDelayedHint(times.nth(1), /Last verified advert received/);
        const signedTime = page
            .getByRole("tooltip")
            .filter({ hasText: /Signed timestamp of last advert/ });
        await times.nth(2).hover();
        assert.equal(await signedTime.isVisible(), false);
        await expectDelayedHint(
            overview.locator(".node-region").getByRole("button"),
            /Last received in KUN/,
        );
        assert.equal(await signedTime.isVisible(), false);
        await page.mouse.move(0, 0);
        await times.nth(1).press("Tab");
        await times.nth(2).and(page.locator(":focus")).waitFor();
        await signedTime.waitFor({ timeout: 500 });
        await page.keyboard.press("Escape");
        await signedTime.waitFor({ state: "hidden" });
        const copyLink = overview.getByRole("button", { name: "Copy link" });
        await copyLink.hover();
        await page.getByRole("tooltip").filter({ hasText: "Copy link" }).waitFor();
        const copyKey = overview.getByRole("button", { name: "Copy public key" });
        const location = overview.getByText("Location", { exact: true });
        for (const [button, message, value] of [
            [copyLink, "Link copied.", selectedUrl],
            [copyKey, "Public key copied.", relay.publicKey],
        ]) {
            const beforeButton = await button.boundingBox();
            const beforeLocation = await location.boundingBox();
            await button.click();
            await overview
                .getByRole("status")
                .filter({ hasText: message })
                .waitFor({ state: "attached" });
            assert.equal(await page.evaluate(() => window.copiedKey), value);
            assert.deepEqual(await button.boundingBox(), beforeButton);
            assert.deepEqual(
                await location.boundingBox(),
                beforeLocation,
                "copying must not move details",
            );
            await button.locator('[data-glyph="check"]').waitFor();
        }
        const grip = main.getByRole("separator", { name: "Resize node overview" });
        const initial = await grip.boundingBox();
        await grip.hover();
        assert.deepEqual(await grip.boundingBox(), initial);
        await page.mouse.down();
        await page.mouse.move(initial.x - 55, initial.y + initial.height / 2, { steps: 4 });
        await page.mouse.up();
        const resized = await grip.boundingBox();
        assert.ok(resized.x < initial.x - 30);
        await grip.press("ArrowRight");
        assert.ok((await grip.boundingBox()).x > resized.x);
        const direction = { name: "Bidirectional observations for Relay 2" };
        const split = page.getByRole("tooltip").filter({ hasText: /Outgoing: 10.*Incoming: 2/ });
        const arrow = overview.getByRole("button", direction);
        await arrow.hover();
        await split.waitFor();
        await page.mouse.move(0, 0);
        await split.waitFor({ state: "hidden" });
        await arrow.focus();
        await split.waitFor();
        await arrow.press("Escape");
        await split.waitFor({ state: "hidden" });
        await overview.getByText("KUN", { exact: true }).waitFor();
        const adverts = overview.getByRole("link", { name: /Advert VNO/ });
        const more = overview.getByRole("button", { name: "Load more" });
        await more.scrollIntoViewIfNeeded();
        const rowMetrics = (element) =>
            element.evaluate((rowElement) => {
                const text = document.createRange();
                text.selectNodeContents(rowElement);
                const label = text.getBoundingClientRect();
                const row = rowElement.getBoundingClientRect();
                return {
                    width: row.width,
                    available: rowElement.parentElement.clientWidth,
                    offset: (label.left + label.right - row.left - row.right) / 2,
                };
            });
        const moreWidth = await rowMetrics(more);
        assert.ok(Math.abs(moreWidth.width - moreWidth.available) < 1);
        assert.ok(Math.abs(moreWidth.offset) < 1, "center Load more in the row");
        await more.click({ position: { x: moreWidth.width - 4, y: 12 } });
        await overview.getByText(/Couldn’t load more receptions/).waitFor();
        assert.equal(await adverts.count(), 5);
        await overview.getByRole("button", { name: "Retry" }).click();
        const complete = overview.getByText("All receptions shown.");
        await complete.waitFor();
        const completionRow = await rowMetrics(complete);
        assert.ok(Math.abs(completionRow.width - completionRow.available) < 1);
        assert.ok(Math.abs(completionRow.offset) < 1, "center the end of the reception list");
        await copyKey.locator('[data-glyph="check"]').waitFor({ state: "hidden" });
        assert.equal(await adverts.count(), 6);
        const badges = overview.locator('.ks-type-badge[data-packet-type="0x04"]');
        assert.equal(await badges.count(), 6);
        await badges.first().hover();
        await page
            .getByRole("tooltip")
            .filter({ hasText: /^Received .*2026/ })
            .waitFor();
        await page.mouse.move(0, 0);
        assert.equal(
            await adverts.last().getAttribute("href"),
            `/packets?reception=${receptionIds[5]}`,
        );
        const technical = overview.getByRole("button", { name: "Technical details" });
        await technical.scrollIntoViewIfNeeded();
        const width = await technical.evaluate((button) => {
            return [button.clientWidth, button.parentElement.clientWidth];
        });
        assert.equal(width[0], width[1]);
        await technical.click({ position: { x: width[0] - 4, y: 10 } });
        await overview.getByText(relay.id).waitFor();
        await overview.getByRole("button", { name: "Close node overview" }).click();
        await overview.waitFor({ state: "hidden" });
        await page.waitForURL(`${origin}/nodes`);
        await search.fill(sensor.id);
        assert.equal(await rows.count(), 0);
        await table.getByText(/No matching nodes/i).waitFor();
        await type.click();
        await page.getByRole("option", { name: /^All/i }).click();
        await table.getByText("Relay 2", { exact: true }).waitFor();
        await search.fill("ABCD");
        await snapshot.waitFor();
        await type.click();
        await page.getByRole("option", { name: "Unknown", exact: true }).click();
        assert.ok(await snapshot.isVisible());
        await search.fill("live");
        await snapshot.waitFor({ state: "hidden" });
        assert.deepEqual(await readRegistry(), {
            name: "Snapshot",
            loadStatus: "complete",
            loadGeneration: 1,
        });
        const [{ socket, id }] = active;
        socket.send(
            JSON.stringify({
                type: "next",
                id,
                payload: {
                    data: {
                        meshNodeChanged: {
                            ...node,
                            name: "🧑‍🚀 Live relay Šiauliai",
                            regionCode: "SQQ",
                            location: { latitude: 55.93, longitude: 23.31 },
                            advertPathPrefixWidth: "TWO_BYTES",
                        },
                    },
                },
            }),
        );
        await table.getByText("🧑‍🚀 Live relay Šiauliai", { exact: true }).waitFor();
        assert.equal((await readRegistry()).name, "🧑‍🚀 Live relay Šiauliai");
        await search.fill("sialuiai");
        const live = table.getByRole("row").filter({ hasText: "Šiauliai" });
        assert.equal(await live.getByRole("cell").first().innerText(), "abcd");
        assert.equal(await live.getByRole("cell").nth(4).innerText(), "SQQ");
        assert.equal(await warning.count(), 0);
        await live.press("Space");
        await overview.getByRole("heading", { name: "🧑‍🚀 Live relay Šiauliai" }).waitFor();
        await identity.getByText("🧑‍🚀", { exact: true }).waitFor();
        await overview.getByText("SQQ", { exact: true }).waitFor();
        await page.keyboard.press("Escape");
        await overview.waitFor({ state: "hidden" });
        await live.and(page.locator(":focus")).waitFor();

        await page.setViewportSize({ width: 320, height: 640 });
        await search.fill("");
        await type.click();
        await page.getByRole("option", { name: /^All/i }).click();
        await main.getByText("Relay 10", { exact: true }).waitFor();
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        await relayRow.getByText("Relay 10", { exact: true }).click();
        const drawer = page.getByRole("dialog", { name: "Node overview" });
        const drawerAvatar = drawer
            .locator('.node-identity-line [aria-hidden="true"]')
            .filter({ hasText: /^R[1E]?$/ });
        assert.equal(
            await drawerAvatar.evaluate((el) => getComputedStyle(el).backgroundColor),
            avatarColor,
        );
        await drawer.locator(".node-activity").getByRole("button").nth(2).tap();
        await signedTime.waitFor({ timeout: 500 });
        await drawer.getByRole("button", direction).tap();
        await split.waitFor();
        assert.equal(page.url(), selectedUrl);
        await drawer.getByRole("button", { name: "Technical details" }).click();
        await drawer.getByText(relay.id).waitFor();
        await page.keyboard.press("Escape");
        await drawer.waitFor({ state: "hidden" });
        await page.setViewportSize({ width: 1280, height: 720 });
        await relayRow.getByRole("link", { name: /on map/ }).click();
        await page.waitForURL(`${origin}/map?node=${relay.id}`);
        await page
            .getByRole("region", { name: "What's active" })
            .getByText("Relay 10", { exact: true })
            .waitFor();

        assert.equal(active[0].completed, undefined);
        assert.equal(subscriptions.filter((operation) => operation.id).length, 1);
        assert.equal(pages, pagesBeforeNavigation);

        await page.route(`${origin}/graphql`, (route) => route.fulfill({ status: 503 }), {
            times: 1,
        });
        await page.goto(`${origin}/nodes`);
        const errorCell = table.getByRole("cell").filter({ hasText: /load.*node/i });
        await errorCell.waitFor();
        assert.equal(await errorCell.getAttribute("colspan"), "6");
        assert.doesNotMatch(await main.getByRole("search").innerText(), /load.*node/i);
        assert.equal(await table.getByRole("columnheader").count(), 6);
        await page.setViewportSize({ width: 320, height: 640 });
        const alert = table.getByRole("alert");
        const message = await alert.boundingBox();
        assert.ok(message.x >= 0 && message.x + message.width <= 320);
        await search.fill("Relay 10");
        const reload = errorCell.getByRole("button", { name: "Reload" });
        const button = await reload.boundingBox();
        assert.ok(button.x >= 0 && button.x + button.width <= 320);
        await reload.press("Enter");
        await relayRow.waitFor();
        assert.equal(await alert.count(), 0);
        assert.equal(await search.inputValue(), "Relay 10");
        assert.equal(await rows.count(), 1);
        assert.equal(pages, pagesBeforeNavigation + 1);
        await page.setViewportSize({ width: 1920, height: 1080 });
        for (let index = 0; index < 40; index++) {
            extraNodes.push({
                node: {
                    ...sensor,
                    id: `c76b4548-10b8-4dc5-8e24-${String(index).padStart(12, "0")}`,
                    name: `Station ${index}`,
                },
            });
        }
        extraNodes.push({ node: secondRelay }, ...quietRelays.map((node) => ({ node })));
        await page.goto(selectedUrl);
        await arrow.waitFor();
        assert.ok(Math.abs((await overview.boundingBox()).width - 400) < 1);
        const sidebarPositions = () =>
            overview
                .locator(".node-facts dt, .node-section-title, .node-technical")
                .evaluateAll((parts) =>
                    parts.map((part) => Math.round(part.getBoundingClientRect().top)),
                );
        await more.waitFor();
        const settled = await sidebarPositions();
        pendingActivity = Promise.withResolvers();
        pendingReceptions = Promise.withResolvers();
        await table.getByText(secondRelay.name, { exact: true }).click();
        await overview.getByText("Loading activity…").waitFor({ state: "attached" });
        assert.deepEqual(
            await sidebarPositions(),
            settled,
            "skeletons preserve sidebar section positions",
        );
        pendingActivity.resolve();
        await arrow.waitFor();
        assert.deepEqual(
            await sidebarPositions(),
            settled,
            "activity does not displace receptions",
        );
        pendingReceptions.resolve();
        await more.waitFor();
        assert.deepEqual(await sidebarPositions(), settled, "equivalent node details stay aligned");
        await table.getByText(quietRelays[0].name, { exact: true }).click();
        const noNeighbors = overview.getByText("No direct observations.");
        const noReceptions = overview.getByText("No advert receptions recorded.");
        await noNeighbors.waitFor();
        await noReceptions.waitFor();
        const quietPositions = await sidebarPositions();
        pendingActivity = Promise.withResolvers();
        pendingReceptions = Promise.withResolvers();
        await table.getByText(quietRelays[1].name, { exact: true }).click();
        await overview.getByText("Loading activity…").waitFor({ state: "attached" });
        assert.deepEqual(
            await sidebarPositions(),
            quietPositions,
            "empty lists stay compact during loading",
        );
        pendingReceptions.resolve();
        await noReceptions.waitFor();
        assert.deepEqual(
            await sidebarPositions(),
            quietPositions,
            "empty receptions do not shift pending activity",
        );
        pendingActivity.resolve();
        await noNeighbors.waitFor();
        assert.deepEqual(await sidebarPositions(), quietPositions, "empty evidence stays aligned");
        const frameCheck = await overview.evaluateHandle((panel) => {
            let incompleteFrames = 0;
            let frame;
            function checkFrame() {
                const text = panel.textContent;
                if (
                    !text.includes("No direct observations.") ||
                    !text.includes("No advert receptions recorded.") ||
                    panel.querySelector(".node-placeholder")
                ) {
                    incompleteFrames++;
                }
                frame = requestAnimationFrame(checkFrame);
            }
            checkFrame();
            return () => {
                cancelAnimationFrame(frame);
                return incompleteFrames;
            };
        });
        await table.getByText(quietRelays[2].name, { exact: true }).click();
        await overview.getByRole("heading", { name: quietRelays[2].name }).waitFor();
        await identity.getByText("VF", { exact: true }).waitFor();
        await noNeighbors.waitFor();
        await noReceptions.waitFor();
        const incompleteFrames = await frameCheck.evaluate((finish) => finish());
        await frameCheck.dispose();
        assert.equal(incompleteFrames, 0, "fast switches must not flash a loading frame");
        await relayRow.getByText(relay.name, { exact: true }).click();
        await page.waitForURL(selectedUrl);
        await arrow.waitFor();
        const fitsPanel = () =>
            overview.evaluate((root) =>
                [...root.querySelectorAll(".nodes-overview-body, .panel-header")].every(
                    (part) => part.scrollWidth <= part.clientWidth,
                ),
            );
        assert.ok(await fitsPanel());
        await grip.press("Home");
        assert.ok((await overview.boundingBox()).width > 640);
        await overview.getByText(relay.publicKey, { exact: true }).waitFor();
        assert.ok(await fitsPanel());
        await grip.press("End");
        assert.ok((await overview.boundingBox()).width < 240);
        assert.ok(await fitsPanel());
        const shortKey = overview.locator(".node-identity > .node-facts .ks-public-key");
        assert.equal(await shortKey.getAttribute("title"), relay.publicKey);
        assert.equal(await shortKey.evaluate((key) => key.getClientRects().length), 1);
        const keyBox = await shortKey.boundingBox();
        const copyBox = await copyKey.boundingBox();
        assert.ok(Math.round(keyBox.x + keyBox.width) <= Math.round(copyBox.x));
        assert.ok(keyBox.y >= copyBox.y && keyBox.y + keyBox.height <= copyBox.y + copyBox.height);
        assert.ok(
            await overview.locator(".ks-observations").evaluate((count) => {
                const text = document.createRange();
                text.selectNodeContents(count.firstChild);
                return text.getClientRects().length === 1;
            }),
            "keep observation counts on one line at minimum width",
        );
        await page.setViewportSize({ width: 1120, height: 720 });
        await grip.press("ArrowLeft");
        const scroll = main.getByRole("region", { name: "Node list scroll area" });
        const station = table.getByText("Station 22", { exact: true });
        await station.evaluate((cell) => cell.scrollIntoView({ block: "center" }));
        await scroll.evaluate((element) => {
            element.scrollLeft = 32;
        });
        const geometry = async () => ({
            list: await scroll.evaluate((element) => [element.scrollLeft, element.scrollTop]),
            row: await station.boundingBox(),
            grip: await grip.boundingBox(),
            panel: await overview.boundingBox(),
            header: await overview.getByRole("heading", { name: "Node overview" }).boundingBox(),
        });
        const before = await geometry();
        assert.ok(before.list[0] > 0 && before.list[1] > 0);
        pendingActivity = Promise.withResolvers();
        pendingReceptions = Promise.withResolvers();
        const header = await overview
            .getByRole("heading", { name: "Node overview" })
            .elementHandle();
        await station.click();
        await overview.getByRole("heading", { name: "Station 22" }).waitFor();
        await overview.getByText("Loading activity…").waitFor({ state: "attached" });
        await overview.getByText("Loading receptions…").waitFor({ state: "attached" });
        assert.equal(await adverts.count(), 0, "do not show the previous node’s receptions");
        assert.equal(await arrow.count(), 0);
        assert.deepEqual(await geometry(), before, "loading should not move the workspace");
        assert.ok(
            await header.evaluate((element) => element.isConnected),
            "keep the inspector header mounted",
        );
        pendingReceptions.resolve();
        await overview.getByText("No advert receptions recorded.").waitFor();
        assert.deepEqual(
            await geometry(),
            before,
            "independent queries should not resize the workspace",
        );
        pendingActivity.resolve();
        await overview.getByText("No activity recorded.").waitFor();
        assert.deepEqual(await geometry(), before, "settled details should not move the workspace");
        await page.keyboard.press("ArrowUp");
        await page.waitForURL(`${origin}/nodes?node=${extraNodes[21].node.id}`);
        await table
            .getByRole("row", { name: /Station 21/ })
            .and(page.locator(":focus"))
            .waitFor();
        assert.deepEqual(
            await geometry(),
            before,
            "browsing visible rows should not move the workspace",
        );
        pendingActivity = Promise.withResolvers();
        pendingReceptions = Promise.withResolvers();
        await page.keyboard.press("ArrowUp");
        await page.waitForURL(`${origin}/nodes?node=${extraNodes[20].node.id}`);
        await page.keyboard.press("ArrowUp");
        await page.waitForURL(`${origin}/nodes?node=${extraNodes[19].node.id}`);
        pendingActivity.resolve();
        pendingReceptions.resolve();
        await overview.getByRole("heading", { name: "Station 19" }).waitFor();
        await overview.getByText("No activity recorded.").waitFor();
        assert.equal(
            await overview.getByRole("link", { name: "Full details" }).getAttribute("href"),
            `/nodes/${extraNodes[19].node.id}`,
        );
        await relayRow.getByText("Relay 10", { exact: true }).click();
        await page.waitForURL(selectedUrl);
        await overview.getByRole("button", { name: /Relay 2.*12/ }).click();
        await page.waitForURL(`${origin}/nodes?node=${sensor.id}`);
        await overview.getByText("No activity recorded.").waitFor();
        await page.goBack();
        await overview.getByRole("link", { name: "Full details" }).click();
        await page.waitForURL(`${origin}/nodes/${relay.id}`);
        await page.reload();
        const full = main.getByRole("region", { name: "Node details" });
        await full.locator(".node-identity-line").getByText("ef", { exact: true }).waitFor();
        await full.getByText(relay.publicKey).waitFor();
        await full.getByText("Observed advert", { exact: true }).waitFor();
        await page.evaluate(() => {
            navigator.clipboard.writeText = async () => {
                throw new DOMException("Clipboard unavailable", "NotAllowedError");
            };
        });
        const fullCopy = full.getByRole("button", { name: "Copy public key" });
        const nodeId = full.getByText("Node ID", { exact: true });
        const beforeFailure = await nodeId.boundingBox();
        await fullCopy.press("Enter");
        await full.getByText(/Couldn’t copy the public key/).waitFor();
        assert.equal(await fullCopy.locator('[data-glyph="check"]').count(), 0);
        assert.deepEqual(await nodeId.boundingBox(), beforeFailure);
        await full.getByRole("link", { name: /Back to nodes/ }).click();
        await page.waitForURL(selectedUrl);
        await overview.waitFor();
        assert.deepEqual(errors, []);
    },
);
