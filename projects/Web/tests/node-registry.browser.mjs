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
            actsAsObserver: false,
            hasAcceptedAdvert: true,
            lifecycle: null,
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
            actsAsObserver: true,
            location: { latitude: 55.71, longitude: 21.14 },
        };
        const staleAdvert = {
            state: "STALE",
            asOf: "2026-03-15T12:15:00Z",
            advertAt: "2026-03-01T22:30:00Z",
            staleAt: "2026-03-04T00:30:00Z",
            pendingAt: "2026-03-31T22:30:00Z",
            deleteAt: "2026-04-14T22:30:00Z",
        };
        const sensor = {
            ...node,
            lifecycle: staleAdvert,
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
        const neighborWindows = [];
        let failWeeklyBridge = true;
        const listenerId = "706d69b6-fba0-4d4a-8d55-f92bac784777";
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
        let failRegistry = false;
        let observerRows = [];
        let failObservers = false;
        const observerLoads = [];
        let revision = 1;
        await page.route("**/*", async (route) => {
            const url = new URL(route.request().url());
            if (url.origin !== origin) return route.abort();
            if (url.pathname === "/packets" && route.request().isNavigationRequest()) {
                const response = await route.fetch();
                const html = await response.text();
                const body = html.replace(
                    /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                    'src="/tests/app-agent.mjs"',
                );
                assert.notEqual(body, html);
                return route.fulfill({ response, body });
            }
            if (url.pathname === "/geography/areas.geojson")
                return route.fulfill({
                    headers: { ETag: `"${revision}"` },
                    json: {
                        type: "FeatureCollection",
                        features: [],
                        associations: { scopes: {}, territories: {} },
                    },
                });
            if (url.pathname !== "/graphql") return route.continue();
            const { operationName, query, variables } = route.request().postDataJSON();
            const empty = { edges: [], pageInfo: { hasNextPage: false, endCursor: null } };
            if (operationName === "NodeTelemetry") {
                const { from, to } = variables;
                const meshNodeTelemetry = { from, to, intervalSeconds: 900, series: [] };
                return route.fulfill({ json: { data: { meshNodeTelemetry } } });
            }
            if (operationName === "NodeNeighbours") {
                assert.equal(variables.nodeId, relay.id);
                assert.match(query, /\bactiveHours\b/);
                assert.match(query, /\bactiveDays\b/);
                assert.doesNotMatch(query, /\b(payloadCount|observerCount)\b/);
                const days = (Date.parse(variables.to) - Date.parse(variables.from)) / 86400000;
                neighborWindows.push(days);
                const adjacent = {
                    fromId: secondRelay.id,
                    toId: relay.id,
                    listenerId: null,
                    evidence: "CONSECUTIVE_HOPS",
                    firstAt: variables.from,
                    lastAt: new Date(Date.parse(variables.from) + 86400000).toISOString(),
                    activeHours: 3,
                    activeDays: 2,
                    receptionCount: 6,
                    reciprocal: true,
                    averageSnr: null,
                    snrCount: 0,
                    averageRssi: null,
                    rssiCount: 0,
                };
                const meshNodeNeighbours =
                    days === 1
                        ? []
                        : [
                              adjacent,
                              {
                                  ...adjacent,
                                  fromId: relay.id,
                                  toId: secondRelay.id,
                                  evidence: "ADVERT_FIRST_HOP",
                              },
                              {
                                  ...adjacent,
                                  fromId: relay.id,
                                  toId: null,
                                  evidence: "DIRECT_ADVERT",
                                  listenerId,
                                  lastAt: variables.from,
                                  activeHours: 1,
                                  activeDays: 1,
                                  reciprocal: false,
                                  averageSnr: 0,
                                  snrCount: 3,
                                  averageRssi: -93.5,
                                  rssiCount: 2,
                              },
                          ];
                return route.fulfill({ json: { data: { meshNodeNeighbours } } });
            }
            if (operationName === "NodeBridge") {
                assert.equal(variables.nodeId, relay.id);
                const { period } = variables;
                if (period === "DAY")
                    return route.fulfill({ json: { data: { meshNodeBridge: null } } });
                if (period === "WEEK" && failWeeklyBridge) {
                    failWeeklyBridge = false;
                    return route.fulfill({ status: 503 });
                }
                assert.ok(period === "WEEK" || period === "MONTH");
                const weekly = period === "WEEK";
                const meshNodeBridge = {
                    from: weekly ? "2026-03-08T12:15:00Z" : "2026-02-13T12:15:00Z",
                    to: received,
                    calculatedAt: received,
                    nodeCount: 10,
                    edgeCount: 26,
                    impact: weekly
                        ? { score: 0.25, lostPairs: "8", detourPairs: "10" }
                        : { score: 0.125, lostPairs: "0", detourPairs: "9" },
                };
                return route.fulfill({ json: { data: { meshNodeBridge } } });
            }
            if (operationName === "RepeaterTraffic") {
                assert.equal(variables.nodeId, relay.id);
                const network = {
                    key: "network",
                    lastForwardedAt: received,
                    payloadCount: 6,
                    wirePacketCount: 8,
                    receptionCount: 9,
                    advertPayloadCount: 1,
                    advertWirePacketCount: 2,
                    advertReceptionCount: 3,
                    observerCount: 2,
                    firstHopCount: 3,
                    intermediateHopCount: 2,
                    lastHopCount: 5,
                    attributedPayloadCount: 5,
                    totalPayloadCount: 20,
                    coveredPayloadCount: 12,
                };
                const meshRepeaterTraffic = {
                    network,
                    regions: [{ ...network, key: "KUN" }],
                    scopes: [{ ...network, key: "#test" }],
                };
                return route.fulfill({ json: { data: { meshRepeaterTraffic } } });
            }
            if (operationName === "NodeObservers") {
                const { after } = variables;
                observerLoads.push(after);
                assert.match(query, /packetStats/);
                assert.match(query, /deviceUptimeSeconds/);
                if (failObservers) return route.fulfill({ status: 503 });
                const more = observerRows.length > 2 && !after;
                const edges = observerRows
                    .slice(after ? 2 : 0, more ? 2 : undefined)
                    .map((node) => ({ node }));
                const pageInfo = { hasNextPage: more, endCursor: more ? "next" : null };
                return route.fulfill({ json: { data: { observers: { edges, pageInfo } } } });
            }
            if (operationName === "NodeRegistry" && failRegistry) {
                failRegistry = false;
                return route.fulfill({ status: 503 });
            }
            if (operationName === "NodeActivity") {
                assert.equal(typeof variables.includeObserver, "boolean");
                assert.match(query, /clientVersion/);
                assert.match(query, /deviceUptimeSeconds/);
                assert.match(query, /uptimeSeconds/);
                if (variables.observerOnly) {
                    const selected = extraNodes.find(({ node }) => node.id === variables.id).node;
                    const observer = observerRows.find(
                        (row) => row.publicKey === selected.publicKey,
                    );
                    assert.ok(observer);
                    return route.fulfill({ json: { data: { meshNodeById: { observer } } } });
                }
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
                const meshNodeById = variables.includeObserver
                    ? {
                          observer: {
                              id: observerRows[0]?.id,
                              deviceUptimeSeconds: 1965600,
                              uptimeSeconds: 120,
                              firmwareVersion: "v1.17.0",
                              hardwareModel: "RAK4631",
                              clientVersion:
                                  variables.id === relay.id
                                      ? "meshcore-dev/meshcore-ha:3.0.7"
                                      : null,
                          },
                      }
                    : undefined;
                return route.fulfill({ json: { data: { meshNodeActivity, meshNodeById } } });
            }
            if (operationName === "NodeObserverReceptions") {
                assert.match(query, /first:\s*3\b/);
                assert.match(query, /observerIds/);
                const reporter = observerRows.find((row) => row.id === variables.id);
                assert.ok(reporter);
                const edges = (
                    reporter.packetStats.totalPackets === 0
                        ? []
                        : variables.after
                          ? receptionIds.slice(3)
                          : receptionIds.slice(0, 3)
                ).map((id) => ({
                    node: {
                        id,
                        arrivedAt: received,
                        heardAt: null,
                        region: { code: "KUN" },
                        packet: { __typename: "MeshPacket", payload: { type: 5 } },
                    },
                }));
                const pageInfo = {
                    hasNextPage: !!edges.length && !variables.after,
                    endCursor: "next",
                };
                return route.fulfill({
                    json: { data: { meshPacketReceptions: { edges, pageInfo } } },
                });
            }
            if (operationName === "NodeAdvertReceptions") {
                assert.match(query, /first:\s*3\b/);
                await pendingReceptions?.promise;
                if (variables.id !== relay.id && variables.id !== secondRelay.id)
                    return route.fulfill({ json: { data: { meshNodeAdvertReceptions: empty } } });
                const more = variables.after === "next";
                if (more && failMore) {
                    failMore = false;
                    return route.fulfill({ status: 503 });
                }
                const edges = (more ? receptionIds.slice(3) : receptionIds.slice(0, 3)).map(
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
            assert.match(query, /actsAsObserver/);
            assert.match(query, /hasAcceptedAdvert/);
            assert.match(query, /lifecycle\s*\{[^}]*deleteAt/);
            assert.doesNotMatch(query, /firmwareVersion|hardwareModel|clientVersion|packetStats/);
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
        const observerStreams = [];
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
                ) {
                    assert.match(message.payload.query, /lifecycle\s*\{[^}]*deleteAt/);
                    operation.id = message.id;
                }
                if (message.type === "complete" && message.id === operation.id)
                    operation.completed = true;
                if (
                    message.type === "subscribe" &&
                    message.payload.query.includes("meshObserverChanged")
                ) {
                    assert.doesNotMatch(message.payload.query, /packetStats/);
                    assert.match(message.payload.query, /deviceUptimeSeconds/);
                    observerStreams.push({
                        socket,
                        id: message.id,
                        closed: Promise.withResolvers(),
                    });
                }
                if (message.type === "complete")
                    observerStreams.find((stream) => stream.id === message.id)?.closed.resolve();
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
        const [{ socket, id }] = active;
        const sendNode = (meshNodeChanged) =>
            socket.send(
                JSON.stringify({ type: "next", id, payload: { data: { meshNodeChanged } } }),
            );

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
        const role = relayRow.getByRole("cell", { name: /Repeater.*Observer/ });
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
        await role.locator('.ks-badge-modifiers [data-tone="violet"] svg').waitFor();
        assert.equal(await rows.first().locator(".ks-badge-modifiers").count(), 0);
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
        const agentSearch = await page.evaluate(async () => {
            const { agent } = await import("/tests/app-agent.mjs");
            const controls = agent
                .snapshot()
                .filter((entry) => !entry.offPage && entry.component !== "more");
            const result = await agent.act({
                steps: [{ ref: "Search nodes", action: "setValue", args: ["relay"] }],
            });
            return { labels: controls.map((entry) => entry.label), result };
        });
        assert.ok(agentSearch.labels.every(Boolean));
        assert.ok(agentSearch.labels.includes("Search nodes"));
        assert.ok(agentSearch.result.ok, agentSearch.result.error?.message);
        assert.equal(await search.inputValue(), "relay");
        const sensorRow = rows.filter({ hasText: "Relay 2" });
        await sensorRow.getByText("Stale advert").waitFor();
        assert.equal(await table.locator("[data-lifecycle]").count(), 1);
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
        const overview = main.getByRole("region", { name: "Node overview" });
        await overview.getByText("MeshCore Map", { exact: true }).waitFor();
        const notice = overview.locator("[data-lifecycle]");
        await notice.getByText("Stale advert").waitFor();
        assert.match(await notice.innerText(), /node may still be online/);
        sensor.lifecycle = {
            ...staleAdvert,
            state: "PENDING_DELETION",
            asOf: staleAdvert.pendingAt,
        };
        sendNode(sensor);
        await sensorRow.getByText(/Pending deletion/).waitFor();
        await sensorRow.getByText("15 Apr 2026").waitFor();
        await notice.getByText("Pending deletion").waitFor();
        assert.match(await notice.innerText(), /Scheduled deletion: .*01:30:00/);
        assert.equal(
            await notice.locator("time").last().getAttribute("datetime"),
            staleAdvert.deleteAt,
        );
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
        await overview.waitFor();
        assert.equal(await notice.count(), 0);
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
        const handle = grip.locator("svg");
        await handle.waitFor();
        const handleBounds = await handle.boundingBox();
        const initial = await grip.boundingBox();
        await grip.hover();
        assert.deepEqual(await grip.boundingBox(), initial);
        assert.deepEqual(await handle.boundingBox(), handleBounds);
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
        assert.equal(await adverts.count(), 3);
        const info = overview.locator(".node-receptions + .node-observer-info");
        await info.getByRole("heading", { name: "Observer info" }).waitFor();
        await info.getByText("v1.17.0").waitFor();
        await info.getByText("RAK4631").waitFor();
        await info.getByText("Client", { exact: true }).waitFor();
        await info.getByText("22d 18h").waitFor();
        await info.getByText("meshcore-dev/meshcore-ha:3.0.7").waitFor();
        await identity.locator('.ks-badge-modifiers [data-tone="violet"] svg').waitFor();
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
        assert.equal(await adverts.count(), 3);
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
        assert.equal(await overview.getByText("Technical details").count(), 0);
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
        const liveNode = {
            ...node,
            name: "🧑‍🚀 Live relay Šiauliai",
            regionCode: "SQQ",
            location: { latitude: 55.93, longitude: 23.31 },
            advertPathPrefixWidth: "TWO_BYTES",
        };
        sendNode(liveNode);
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
        assert.equal(await info.count(), 0);
        sendNode({ ...liveNode, actsAsObserver: true });
        await live.getByRole("cell", { name: /Unknown.*Observer/ }).waitFor();
        await info.getByText("RAK4631").waitFor();
        await info.getByText("Unknown", { exact: true }).waitFor();
        await page.keyboard.press("Escape");
        await overview.waitFor({ state: "hidden" });
        await live.and(page.locator(":focus")).waitFor();

        await page.setViewportSize({ width: 320, height: 640 });
        await search.fill("");
        await type.click();
        await page.getByRole("option", { name: /^All/i }).click();
        await main.getByText("Relay 10", { exact: true }).waitFor();
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        const drawer = page.getByRole("dialog", { name: "Node overview" });
        const deadline = sensorRow.getByText("15 Apr 2026");
        const dateBox = await deadline.boundingBox();
        assert.ok(dateBox.x >= 0 && dateBox.x + dateBox.width <= 320);
        await deadline.tap();
        await drawer.getByText("Pending deletion").waitFor();
        assert.ok(await drawer.evaluate((el) => el.scrollWidth <= el.clientWidth));
        await page.keyboard.press("Escape");
        await drawer.waitFor({ state: "hidden" });
        await relayRow.getByText("Relay 10", { exact: true }).click();
        await drawer.getByText("RAK4631").waitFor();
        await drawer.getByText("meshcore-dev/meshcore-ha:3.0.7").waitFor();
        await drawer.getByRole("button", { name: "Load more" }).waitFor();
        assert.equal(await drawer.getByRole("link", { name: /Advert VNO/ }).count(), 3);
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
        assert.equal(await drawer.getByText("Technical details").count(), 0);
        await page.keyboard.press("Escape");
        await split.waitFor({ state: "hidden" });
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

        failRegistry = true;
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
                    lifecycle: null,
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
                .locator(".node-facts dt, .node-section-title")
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
        await notice.getByText("Pending deletion").waitFor();
        await overview.getByRole("link", { name: "Full details" }).click();
        await page.waitForURL(`${origin}/nodes/${sensor.id}`);
        const full = main.getByRole("region", { name: "Node details" });
        await full.getByText("Pending deletion").waitFor();
        await full.getByText(/Scheduled deletion:/).waitFor();
        assert.equal(await full.getByRole("region", { name: "Bridge impact" }).count(), 0);
        await page.goBack();
        await notice.getByText("Pending deletion").waitFor();
        await page.goBack();
        await overview.getByRole("link", { name: "Full details" }).click();
        await page.waitForURL(`${origin}/nodes/${relay.id}`);
        await page.reload();
        await full
            .getByRole("region", { name: "Telemetry" })
            .getByText("No telemetry recorded.")
            .waitFor();
        await full.getByText("Device uptime", { exact: true }).waitFor();
        await full.getByText("Connection duration", { exact: true }).waitFor();
        await full.getByText("120 s", { exact: true }).waitFor();
        const neighbors = full.getByRole("region", { name: "Neighbors" });
        const bridge = neighbors.getByRole("region", { name: "Bridge impact" });
        await neighbors.getByText("No neighbor links observed in this period.").waitFor();
        await bridge.getByText(/Waiting for the first bridge calculation for 24h/).waitFor();
        await neighbors.getByRole("radio", { name: "24h", checked: true }).press("ArrowRight");
        const incoming = neighbors.getByRole("list", { name: "Incoming links" });
        const outgoing = neighbors.getByRole("list", { name: "Outgoing links" });
        await incoming.getByText("Inferred adjacent hops").waitFor();
        await bridge.getByText("Couldn’t load bridge impact.").waitFor();
        await bridge.getByRole("button", { name: "Retry bridge impact" }).click();
        await bridge.getByText("25%", { exact: true }).waitFor();
        const method = bridge.getByRole("button", { name: "How bridge impact works" });
        await method.press("Enter");
        await bridge.getByText(/Evidence window/).waitFor();
        assert.deepEqual(
            await bridge.locator("time").evaluateAll((times) => times.map((time) => time.dateTime)),
            [received, "2026-03-08T12:15:00Z", received],
        );
        assert.equal(neighborWindows.at(-1), 7);
        await neighbors
            .getByText(/Each UTC hour and day with evidence counts once per row/)
            .waitFor();
        assert.equal(await incoming.locator('dt:text-is("Active hours") + dd').innerText(), "3");
        assert.equal(await incoming.locator('dt:text-is("Active days") + dd').innerText(), "2");
        assert.equal(await incoming.locator('dt:text-is("Receptions") + dd').innerText(), "6");
        const terms = neighbors.locator("li dt");
        assert.equal(await terms.filter({ hasText: /^(Payloads|Observers)$/ }).count(), 0);
        assert.equal(
            await incoming.getByRole("link").getAttribute("href"),
            `/nodes/${secondRelay.id}`,
        );
        await outgoing.getByText("Advert to first hop").waitFor();
        assert.equal(await neighbors.getByText("Reciprocal", { exact: true }).count(), 2);
        const direct = outgoing
            .getByRole("listitem")
            .filter({ hasText: "Direct advert to listener" });
        assert.equal(
            await direct.getByRole("link").getAttribute("href"),
            `/nodes?view=observers&observer=${listenerId}`,
        );
        await direct.getByText("0 dB · n = 3").waitFor();
        await direct.getByText("-93.5 dBm · n = 2").waitFor();
        assert.equal(await direct.locator('dt:text-is("Active hours") + dd').innerText(), "1");
        assert.equal(await direct.locator('dt:text-is("Active days") + dd').innerText(), "1");
        assert.equal(await neighbors.getByText("Mean SNR").count(), 1);
        assert.equal(await neighbors.getByText("Mean RSSI").count(), 1);
        await neighbors.getByRole("radio", { name: "30d" }).click();
        await bridge.getByText("12.5%", { exact: true }).waitFor();
        await direct.waitFor();
        assert.equal(neighborWindows.at(-1), 30);
        const forwarding = full.getByRole("region", { name: "Repeater traffic" });
        await forwarding.getByRole("radio", { name: "24h", checked: true }).press("ArrowRight");
        await forwarding.getByRole("radio", { name: "7d", checked: true }).waitFor();
        assert.equal(await bridge.getByText("12.5%", { exact: true }).count(), 1);
        const scopeLink = forwarding.getByRole("link", {
            name: /Scope #test · Non-advert payloads: 5/,
        });
        await scopeLink.waitFor();
        const params = new URL(await scopeLink.getAttribute("href"), origin).searchParams;
        assert.deepEqual(JSON.parse(params.get("forwarding")), {
            nodeId: relay.id,
            kind: "NON_ADVERT",
            scopeKey: "#test",
        });
        assert.equal(Date.parse(params.get("to")) - Date.parse(params.get("from")), 7 * 86400000);
        await full.locator(".node-identity-line").getByText("ef", { exact: true }).waitFor();
        await full.getByText(relay.publicKey).waitFor();
        await full.getByText("Observed advert", { exact: true }).waitFor();
        await full.getByText("RAK4631").waitFor();
        await full.getByText("meshcore-dev/meshcore-ha:3.0.7").waitFor();
        await full.locator('.ks-badge-modifiers [data-tone="violet"] svg').waitFor();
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
        assert.deepEqual(observerLoads, []);
        assert.deepEqual(observerStreams, []);

        const start = Date.now();
        await page.clock.install({ time: start });
        const observer = {
            id: "706d69b6-fba0-4d4a-8d55-f92bac784777",
            publicKey: relay.publicKey.toUpperCase(),
            status: "ONLINE",
            name: "Hilltop",
            regionCode: "VNO",
            lastStatusAt: new Date(start - 15_000).toISOString(),
            deviceUptimeSeconds: 90000,
            packetStats: {
                packetsLastHour: 48,
                totalPackets: 10_000_000,
                lastPacketAt: received,
                lastRegionCode: "KUN",
            },
        };
        const offline = {
            ...observer,
            id: "91724668-71d1-4381-9cd0-387777b74210",
            publicKey: "ab329641".repeat(8),
            name: "Harbour",
            status: "OFFLINE",
            regionCode: null,
            deviceUptimeSeconds: null,
            packetStats: { ...observer.packetStats, packetsLastHour: 12 },
        };
        const stale = {
            ...offline,
            id: "a7e838cf-d6c6-4019-afc2-9f4f82fb9188",
            name: "Lighthouse",
            publicKey: "bb242852".repeat(8),
            status: "STALE",
            packetStats: {
                ...observer.packetStats,
                packetsLastHour: 0,
                totalPackets: 0,
                lastPacketAt: null,
            },
        };
        observerRows = [observer, offline, stale];
        const mqtt = {
            ...node,
            id: "78a49cc1-8c11-42a3-bd67-64dfb913e7bc",
            publicKey: offline.publicKey,
            name: null,
            actsAsObserver: true,
            sourceType: "mqtt_broker",
            hasAcceptedAdvert: false,
        };
        extraNodes.push(
            { node: mqtt },
            {
                node: {
                    ...mqtt,
                    id: "a5202b11-40eb-4bcf-b7ac-be20bac95244",
                    publicKey: stale.publicKey,
                },
            },
            {
                node: {
                    ...mqtt,
                    id: "98c271f4-4c2b-45d7-9e10-b921c77df018",
                    publicKey: "cc".repeat(32),
                    name: "Imported only",
                    sourceType: "mesh_core_map",
                    regionCode: "PLQ",
                    actsAsObserver: false,
                },
            },
        );
        await page.setViewportSize({ width: 1440, height: 900 });
        await page.goto(`${origin}/nodes`);
        const group = main.getByRole("radiogroup", { name: "Node view" });
        const all = group.getByRole("radio", { name: "All" });
        const observers = group.getByRole("radio", { name: "Observers" });
        const harbour = table.getByRole("row", { name: /Harbour/ });
        await relayRow.waitFor();
        const nameColor = await relayRow
            .locator(".nodes-name")
            .evaluate((cell) => getComputedStyle(cell).color);
        assert.ok(await all.isChecked());
        assert.equal(await harbour.count(), 0);
        assert.equal(observerLoads.length, 0);
        assert.equal(await table.getByText(observer.name, { exact: true }).count(), 0);
        assert.equal(await relayRow.count(), 1);
        assert.equal(await table.locator(`[data-node-id="${mqtt.id}"]`).count(), 0);
        assert.equal(await table.getByText("Imported only").count(), 0);
        const regionFilter = main.getByRole("combobox", { name: /Region/ });
        const chooseRegion = async (label) => {
            await regionFilter.press("Enter");
            await page.getByRole("option", { name: label, exact: true }).click();
        };
        await regionFilter.click();
        assert.equal(await page.getByRole("option", { name: "PLQ" }).count(), 0);
        await page.getByRole("option", { name: "KUN", exact: true }).click();
        assert.equal(await relayRow.count(), 0);
        assert.equal(await sensorRow.count(), 1);
        await chooseRegion("Unassigned");
        await snapshot.waitFor();
        assert.equal(await sensorRow.count(), 0);
        await type.click();
        await page.getByRole("option", { name: "Unknown", exact: true }).click();
        await search.fill(node.publicKey);
        await snapshot.waitFor();

        failObservers = true;
        await all.press("ArrowRight");
        await page.waitForURL(`${origin}/nodes?view=observers`);
        await observers.and(page.locator(":focus")).waitFor();
        assert.ok(await observers.isChecked());
        assert.equal(await type.count(), 0);
        await table
            .getByRole("alert")
            .filter({ hasText: /load observers/ })
            .waitFor();
        failObservers = false;
        await table.getByRole("button", { name: "Reload" }).press("Enter");
        const lighthouse = table.getByRole("row", { name: /Lighthouse/ });
        const hilltop = table.getByRole("row", { name: /Hilltop/ });
        await lighthouse.waitFor();
        assert.match(await regionFilter.innerText(), /All regions/);
        await chooseRegion("KUN");
        assert.equal(await harbour.count(), 1);
        assert.equal(await hilltop.count(), 0);
        await chooseRegion("All regions");
        await hilltop.waitFor();
        assert.equal(
            await hilltop.getByRole("button").evaluate((button) => getComputedStyle(button).color),
            nameColor,
        );
        assert.deepEqual(observerLoads, [null, null, "next"]);
        assert.equal(observerStreams.length, 1);
        const stream = observerStreams[0];
        assert.equal(stream.socket, subscriptions.at(-1).socket);
        assert.deepEqual(await table.getByRole("columnheader").allInnerTexts(), [
            "Status",
            "Name",
            "Region",
            "Packets/hour",
            "Total packets",
            "Uptime",
            "Last status",
            "Last packet",
        ]);
        assert.deepEqual(await table.locator("tbody tr td:first-child").allInnerTexts(), [
            "Online",
            "Offline",
            "Stale",
        ]);
        assert.equal(
            await table.getByRole("columnheader").nth(3).getAttribute("aria-sort"),
            "descending",
        );
        const widths = () =>
            hilltop.getByRole("cell").evaluateAll((cells) => cells.map((cell) => cell.clientWidth));
        const wide = await widths();
        assert.equal(wide[1], Math.max(...wide));
        assert.ok(wide[1] > 2 * wide[4]);
        await page.setViewportSize({ width: 1280, height: 900 });
        const narrow = await widths();
        assert.ok(Math.abs(wide[1] - narrow[1] - 160) <= 1);
        const total = hilltop.getByRole("cell").nth(4);
        assert.equal((await total.innerText()).replace(/\D/g, ""), "10000000");
        assert.ok(
            await total.evaluate(
                (cell) =>
                    cell.scrollWidth <= cell.clientWidth &&
                    getComputedStyle(cell).whiteSpace === "nowrap",
            ),
        );
        await page.mouse.move(0, 0);
        const backgrounds = await harbour.evaluate((row) =>
            [row, row.cells[0], row.cells[1]].map((el) => getComputedStyle(el).backgroundColor),
        );
        assert.notEqual(backgrounds[1], backgrounds[2]);
        assert.equal(
            backgrounds[0],
            await hilltop.evaluate((row) => getComputedStyle(row).backgroundColor),
        );
        await harbour.click();
        await page.waitForURL(`${origin}/nodes?view=observers&node=${mqtt.id}`);
        await overview.getByRole("heading", { name: "Harbour" }).waitFor();
        await overview.getByText("MQTT broker").waitFor();
        await overview.getByText("Recent packets received").waitFor();
        await info.getByText("Offline").waitFor();
        assert.equal(await overview.getByText("Location", { exact: true }).count(), 0);
        const packets = overview.locator(".node-reception-list a");
        await packets.nth(2).waitFor();
        assert.equal(await packets.count(), 3);
        assert.match(await packets.first().innerText(), /Group text/i);
        await more.click();
        await packets.nth(5).waitFor();
        assert.equal(
            await packets.last().getAttribute("href"),
            `/packets?reception=${receptionIds[5]}`,
        );
        await overview.getByRole("button", { name: "Close node overview" }).click();
        await overview.waitFor({ state: "hidden" });
        assert.equal(await harbour.getByRole("cell").nth(2).innerText(), "KUN");
        assert.equal(await harbour.getByRole("cell").nth(5).innerText(), "—");
        assert.equal(await lighthouse.getByRole("cell").last().innerText(), "—");
        assert.equal(
            await hilltop.getByRole("cell").last().locator("time").getAttribute("datetime"),
            received,
        );
        assert.equal(await hilltop.getByRole("cell").nth(5).innerText(), "1d 1h");
        await table.getByRole("button", { name: "Sort by Packets/hour" }).press("Enter");
        const rates = table.locator("tbody tr td:nth-child(4)");
        assert.deepEqual(await rates.allInnerTexts(), ["0", "12", "48"]);
        const fills = await rates.evaluateAll((cells) =>
            cells.map((cell) => {
                const style = getComputedStyle(cell);
                return style.backgroundImage === "none" ? null : parseFloat(style.backgroundSize);
            }),
        );
        assert.deepEqual(fills, [0, 25, 100]);
        const markerColors = await table.locator("tbody tr td:first-child").evaluateAll((cells) =>
            cells.map((cell) => {
                const marker = getComputedStyle(cell, "::before");
                return marker.width === marker.height && parseFloat(marker.borderRadius) > 0
                    ? marker.backgroundColor
                    : null;
            }),
        );
        assert.ok(markerColors.every(Boolean));
        assert.equal(new Set(markerColors).size, 3);
        const observerSearch = main.getByRole("searchbox", { name: "Search observers" });
        await observerSearch.fill("offline");
        assert.deepEqual(await rates.allInnerTexts(), ["12"]);
        await observerSearch.fill("");
        const pushObserver = ({ packetStats: _packetStats, ...meshObserverChanged }) => {
            stream.socket.send(
                JSON.stringify({
                    type: "next",
                    id: stream.id,
                    payload: { data: { meshObserverChanged } },
                }),
            );
        };
        const heartbeat = new Date(start + 1_000).toISOString();
        pushObserver({
            ...offline,
            status: "ONLINE",
            lastStatusAt: heartbeat,
            deviceUptimeSeconds: 0,
        });
        await harbour.getByText("Online", { exact: true }).waitFor();
        await page.clock.fastForward(5000);
        assert.equal(await harbour.getByRole("cell").nth(5).innerText(), "0s");
        pushObserver({
            ...offline,
            status: "ONLINE",
            lastStatusAt: new Date(start + 6_000).toISOString(),
            deviceUptimeSeconds: 5,
        });
        await harbour.getByText("5s", { exact: true }).waitFor();
        pushObserver({
            ...offline,
            deviceUptimeSeconds: 5,
            lastStatusAt: new Date(start + 7_000).toISOString(),
        });
        await harbour.getByText("Offline", { exact: true }).waitFor();
        assert.equal(await harbour.getByRole("cell").nth(5).innerText(), "5s");
        assert.deepEqual(await rates.allInnerTexts(), ["0", "12", "48"]);
        const newlySeen = {
            ...stale,
            id: sensor.id,
            publicKey: sensor.publicKey,
            name: "Observatory",
            status: "UNKNOWN",
            lastStatusAt: null,
        };
        pushObserver(newlySeen);
        const observatory = table.getByRole("row", { name: /Observatory/ });
        await observatory.waitFor();
        assert.equal(await observatory.getByRole("cell").nth(4).innerText(), "—");
        await page.clock.fastForward(45_000);
        await hilltop.getByText("Stale", { exact: true }).waitFor();
        assert.equal(await hilltop.getByRole("cell").nth(5).innerText(), "1d 1h");
        await chooseRegion("VNO");
        assert.equal(await harbour.count(), 0);
        assert.equal(observerLoads.length, 3);
        await observers.press("ArrowLeft");
        await page.waitForURL(`${origin}/nodes`);
        await stream.closed.promise;
        await page.clock.fastForward(65_000);
        assert.equal(observerLoads.length, 3);
        assert.equal(await harbour.count(), 0);
        assert.equal(await observatory.count(), 0);
        await all.and(page.locator(":focus")).waitFor();
        assert.equal(await search.inputValue(), node.publicKey);
        assert.match(await type.innerText(), /Unknown/);
        assert.match(await regionFilter.innerText(), /Unassigned/);
        await observers.click();
        await hilltop.waitFor();
        assert.match(await regionFilter.innerText(), /VNO/);
        await chooseRegion("All regions");
        assert.equal(observerStreams.length, 2);
        const secondStream = observerStreams[1];
        secondStream.socket.send(JSON.stringify({ type: "complete", id: secondStream.id }));
        observerRows[0] = {
            ...observer,
            status: "OFFLINE",
            lastStatusAt: new Date(start + 118_000).toISOString(),
            deviceUptimeSeconds: 90500,
            packetStats: { ...observer.packetStats, packetsLastHour: 0, totalPackets: 10_000_001 },
        };
        await page.clock.fastForward(61_000);
        await hilltop.getByText("Offline", { exact: true }).waitFor();
        assert.equal(await hilltop.getByRole("cell").nth(3).innerText(), "0");
        assert.equal((await total.innerText()).replace(/\D/g, ""), "10000001");
        assert.equal(observerLoads.length, 7);
        const observerUrl = `${origin}/nodes?view=observers&node=${relay.id}`;
        await hilltop.getByRole("cell").nth(2).click();
        await page.waitForURL(observerUrl);
        await overview.getByRole("heading", { name: relay.name }).waitFor();
        await hilltop.and(page.locator("[aria-current]")).waitFor();
        assert.ok(await observers.isChecked());
        await handle.waitFor();
        const originalGrip = await grip.boundingBox();
        await grip.hover();
        assert.deepEqual(await grip.boundingBox(), originalGrip);
        await page.mouse.down();
        await page.mouse.move(originalGrip.x - 55, originalGrip.y + originalGrip.height / 2, {
            steps: 4,
        });
        await page.mouse.up();
        const moved = await grip.boundingBox();
        assert.ok(moved.x < originalGrip.x - 30);
        await grip.press("ArrowRight");
        assert.ok((await grip.boundingBox()).x > moved.x);
        for (const key of ["Home", "End"]) {
            await grip.press(key);
            assert.ok(await handle.isVisible());
            assert.ok(await overview.getByRole("heading", { name: relay.name }).isVisible());
            assert.ok(await total.evaluate((cell) => cell.scrollWidth <= cell.clientWidth));
            assert.ok(
                await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
            );
        }
        await grip.press("Escape");
        await hilltop.and(page.locator(":focus")).waitFor();
        await hilltop.press("Enter");
        await page.waitForURL(observerUrl);
        await hilltop.press("ArrowRight");
        await overview.and(page.locator(":focus")).waitFor();
        await page.goBack();
        await hilltop.waitFor();
        await overview.waitFor({ state: "hidden" });
        assert.equal(observerStreams.length, 2);
        assert.equal(observerLoads.length, 7);
        await page.setViewportSize({ width: 320, height: 640 });
        await page.goto(`${origin}/observers?observer=${offline.id}`);
        await harbour.and(page.locator("[aria-current]")).waitFor();
        assert.equal(new URL(page.url()).pathname, "/nodes");
        assert.equal(new URL(page.url()).searchParams.get("view"), "observers");
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        assert.equal(await grip.count(), 0);
        const observerScroll = main.getByRole("region", { name: "Observer list scroll area" });
        await observerScroll.evaluate((area) => {
            area.scrollLeft = area.scrollWidth;
        });
        const lastPacket = await hilltop.getByRole("cell").last().boundingBox();
        assert.ok(lastPacket.x >= 0 && lastPacket.x + lastPacket.width <= 320);
        await all.tap();
        await search.waitFor();
        await observers.tap();
        await harbour.getByRole("cell").first().tap();
        await drawer.getByText("MQTT broker").waitFor();
        await drawer.getByText("Recent packets received").waitFor();
        await drawer.getByRole("button", { name: "Close node overview" }).tap();
        await drawer.waitFor({ state: "hidden" });
        await hilltop.getByRole("cell").first().tap();
        await drawer.waitFor();
        await page.waitForURL(observerUrl);
        // A reloaded border moved the advertised position, not the MQTT status.
        const beforeReload = pages;
        relay.regionCode = "KUN";
        sensor.lifecycle = { ...sensor.lifecycle, asOf: "2026-04-14T22:29:00Z" };
        revision++;
        await page.clock.fastForward(61_000);
        await page.waitForFunction(async (id) => {
            const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
            return nodeRegistryStore.getState().nodesById.get(id)?.regionCode === "KUN";
        }, relay.id);
        assert.equal(pages, beforeReload + 1);
        await drawer.getByRole("button", { name: "Close node overview" }).tap();
        await drawer.waitFor({ state: "hidden" });
        await chooseRegion("VNO");
        await hilltop.waitFor();
        await all.tap();
        await chooseRegion("KUN");
        await relayRow.waitFor();
        await sensorRow.getByText(/Pending deletion/).waitFor();
        await sensorRow.getByText("15 Apr 2026").tap();
        await drawer.getByText("Pending deletion").waitFor();
        await page.clock.fastForward(61_000);
        await drawer.getByText("Deletion due").waitFor();
        await drawer.getByRole("button", { name: "Close node overview" }).tap();
        await drawer.waitFor({ state: "hidden" });
        await sensorRow.getByText(/Deletion due/).waitFor();
        assert.deepEqual(errors, []);
    },
);
