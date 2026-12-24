import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
const primarySections = ["Packets", "Channels", "Map", "Nodes"];
const overflowSections = ["Analytics"];
let browser;

before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
});

after(async () => {
    await browser?.close();
});

async function withShell(options, verify, useAgent = false, quality) {
    const page = await browser.newPage({ ...options, reducedMotion: "reduce" });
    const errors = [];
    const disallowedRequests = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.routeWebSocket("**/*", (socket) => socket.close());
    await page.route("**/*", async (route) => {
        const request = route.request();
        const target = new URL(request.url());
        if (target.origin === origin && target.pathname === "/graphql") {
            const empty = { edges: [], pageInfo: { hasNextPage: false, endCursor: null } };
            const { query, operationName, variables } = request.postDataJSON();
            if (operationName === "PathQuality") {
                const meshPathQuality = quality?.(variables) ?? {
                    minimumHopPrefixBytes: 2,
                    regions: [],
                    observers: [],
                    widths: [],
                    collisions: [],
                };
                return route.fulfill({ json: { data: { meshPathQuality } } });
            }
            if (operationName === "InitialMapCenter")
                return route.fulfill({ json: { data: { initialMapCenter: null } } });
            if (operationName === "NodeRegistry")
                return route.fulfill({ json: { data: { meshNodes: empty } } });
            if (operationName === "NodeObservers")
                return route.fulfill({ json: { data: { observers: empty } } });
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
            if (query.includes("meshChannels"))
                return route.fulfill({ json: { data: { meshChannels: empty } } });
        }
        if (target.origin === "https://tiles.openfreemap.org") return route.abort();
        if (
            target.origin !== origin ||
            /^\/(api|graphql)(\/|$)/.test(target.pathname) ||
            (["fetch", "xhr"].includes(request.resourceType()) &&
                !target.pathname.startsWith("/src/"))
        ) {
            disallowedRequests.push(target.href);
            return route.abort();
        }
        if (useAgent && request.isNavigationRequest()) {
            const response = await route.fetch();
            const html = await response.text();
            const body = html.replace(
                /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                'src="/tests/app-agent.mjs"',
            );
            assert.notEqual(body, html, "Expected the Vite HTML to load /src/main.tsx");
            return route.fulfill({ response, body });
        }
        return route.continue();
    });
    try {
        assert.equal((await page.goto(`${origin}/packets`)).status(), 200);
        await page.getByRole("heading", { name: "Packets", level: 1 }).waitFor();
        await verify(page);
        assert.deepEqual(errors, []);
        assert.deepEqual(disallowedRequests, []);
    } finally {
        await page.close();
    }
}

async function assertSection(page, name) {
    await page.getByRole("heading", { name, level: 1, exact: true }).waitFor();
    assert.equal(new URL(page.url()).pathname, `/${name.toLowerCase()}`);
    if (name === "Map") {
        assert.equal(await page.getByRole("contentinfo").count(), 0);
        await page.getByRole("region", { name: "Map workspace", exact: true }).waitFor();
        await page
            .getByRole("main")
            .getByRole("heading", { name: "Packets", level: 2, exact: true, includeHidden: true })
            .waitFor({ state: "attached" });
        return;
    }
    if (name === "Packets" || name === "Channels") {
        const bottomNav = await page
            .getByRole("navigation", { name: "Main navigation" })
            .evaluate((node) => getComputedStyle(node).position === "fixed");
        assert.equal(await page.getByRole("contentinfo").isVisible(), !bottomNav);
        await page.getByRole("region", { name: `${name} workspace`, exact: true }).waitFor();
        return;
    }
    if (name === "Nodes") {
        await page.getByRole("main").getByRole("searchbox").waitFor();
        return;
    }
    await page.getByRole("heading", { name: "Flood hop quality" }).waitFor();
    await page.getByText("No flood hops observed for this selection.").waitFor();
    await page.getByText("No current catalogue collisions.").waitFor();
}

async function assertNoOverflow(page) {
    assert.ok(
        await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
        "The shell must not overflow horizontally",
    );
}

test("Analytics keeps excluded floods visible and separates filtered ambiguity from catalogue collisions", async () => {
    const observerId = "706d69b6-fba0-4d4a-8d55-f92bac784777";
    const saved = "60ef744b-47b6-4e16-a4cf-dca35bb75df1";
    const current = "984ae81a-ed3d-4c33-aa01-2f9e6142cbed";
    const both = "22773009-2e47-4e15-95bb-f57d79725dff";
    const windows = [];
    await withShell(
        { viewport: { width: 320, height: 600 } },
        async (page) => {
            await page.goto(`${origin}/analytics`);
            const table = page.getByRole("table", { name: "Hops by prefix width" });
            await table.getByRole("columnheader", { name: /1 byte Disabled/ }).waitFor();
            const counts = (name) =>
                table.getByRole("row", { name }).getByRole("cell").allTextContents();
            assert.deepEqual(await counts(/^Policy excluded/), ["11", "0"]);
            assert.deepEqual(await counts(/^Ambiguous/), ["0", "3"]);
            assert.deepEqual(await counts(/^Unassessed/), ["0", "4"]);
            assert.deepEqual(await counts(/^Rejected advert/), ["0", "5"]);
            const observed = page.getByRole("region", { name: "Observed ambiguity" });
            const possible = page.getByRole("region", { name: "Possible catalogue collisions" });
            assert.deepEqual(await observed.getByRole("link").allTextContents(), [saved, both]);
            assert.deepEqual(await possible.getByRole("link").allTextContents(), [both, current]);
            await assertNoOverflow(page);
            for (const [label, days] of [
                ["24h", 1],
                ["7d", 7],
                ["30d", 30],
            ]) {
                await page.getByRole("radio", { name: label }).click();
                await table.waitFor();
                const { from, to } = windows.at(-1);
                assert.equal(Date.parse(to) - Date.parse(from), days * 86400000);
            }
            await page.getByRole("combobox", { name: /Region/ }).press("Enter");
            await page.getByRole("option", { name: "KUN" }).click();
            await table.waitFor();
            await page.getByRole("combobox", { name: /Observer/ }).press("Enter");
            await page.getByRole("option", { name: observerId }).click();
            await observed.getByText("No ambiguous prefixes observed.").waitFor();
            assert.equal(windows.at(-1).observerId, observerId);
            assert.equal(windows.at(-1).regionCode, "KUN");
            assert.deepEqual(await counts(/^Ambiguous/), ["0", "0"]);
            assert.deepEqual(await possible.getByRole("link").allTextContents(), [both, current]);
            await assertNoOverflow(page);
        },
        false,
        (variables) => {
            windows.push(variables);
            const ambiguous = variables.observerId ? 0 : 3;
            const zero = {
                resolved: 0,
                ambiguous: 0,
                unresolved: 0,
                unknown: 0,
                pending: 0,
                excluded: 0,
                rejected: 0,
                unsupported: 0,
            };
            return {
                minimumHopPrefixBytes: 2,
                regions: ["KUN"],
                observers: [observerId],
                widths: [
                    { ...zero, width: 1, excluded: 11 },
                    { ...zero, width: 2, resolved: 8, ambiguous, pending: 4, rejected: 5 },
                ],
                collisions: [
                    {
                        width: 2,
                        prefix: "AA01",
                        ambiguous,
                        candidateIds: ambiguous ? [saved, both] : [],
                        catalogueIds: [both, current],
                    },
                ],
            };
        },
    );
});

test("Mesh traffic separates empty history from failure and carries its exact selection to Packets", async () => {
    const observer = "706d69b6-fba0-4d4a-8d55-f92bac784777";
    await withShell({ viewport: { width: 320, height: 600 } }, async (page) => {
        const reads = [];
        let fail = true;
        await page.route("**/graphql", async (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            const connection = (node) => ({ edges: [{ node }], pageInfo: { hasNextPage: false } });
            if (operationName === "PacketFilterOptions") {
                const observers = connection({ id: observer, name: "Hilltop", publicKey: "ABCD" });
                const regions = connection({ code: "KUN" });
                return route.fulfill({ json: { data: { observers, regions } } });
            }
            if (!["TrafficOverview", "TrafficDistributions"].includes(operationName))
                return route.fallback();
            reads.push(variables);
            const { from, to } = variables;
            const range = { from, to, historyCoverage: "UNKNOWN" };
            const absent = { sampleCount: 0, average: null };
            const histogram = { sampleCount: 0, buckets: [] };
            const data =
                operationName === "TrafficOverview"
                    ? {
                          meshTrafficSummary: {
                              ...range,
                              receptionCount: 0,
                              wirePacketCount: 0,
                              sharedPayloadCount: 0,
                              activeObserverCount: 0,
                              activeRegionCount: 0,
                              packetTypeCounts: [],
                              snr: absent,
                              rssi: absent,
                          },
                          meshTrafficTrend: { ...range, intervalSeconds: 900, buckets: [] },
                      }
                    : {
                          meshTrafficDistributions: fail
                              ? null
                              : {
                                    ...range,
                                    frameSizeBytes: histogram,
                                    rssi: histogram,
                                    snr: histogram,
                                    routing: { routeCounts: [], scopeCounts: [], pathCounts: [] },
                                },
                      };
            return route.fulfill({ json: { data } });
        });
        await page.goto(`${origin}/analytics`);
        await assertSection(page, "Analytics");
        assert.deepEqual(reads, []);
        const quality = page.getByRole("tab", { name: "Path quality" });
        const traffic = page.getByRole("tab", { name: "Mesh traffic" });
        await quality.press("ArrowRight");
        await page.keyboard.press("Enter");
        await page.getByRole("alert").getByText("Couldn’t load mesh traffic").waitFor();
        const empty = page.getByText("No stored receptions match this selection.");
        assert.equal(await empty.count(), 0);
        fail = false;
        await page.getByRole("button", { name: "Try again" }).click();
        await empty.waitFor();
        await page.getByText(/History coverage is unknown/).waitFor();
        await page.getByRole("radio", { name: "30d" }).click();
        for (const [label, value] of [
            [/Receiving region/, "KUN"],
            [/Observer/, "Hilltop"],
            [/Packet type/, "Group text"],
        ]) {
            await page.getByRole("combobox", { name: label }).press("Enter");
            await page.getByRole("option", { name: value, exact: true }).click();
            await empty.waitFor();
        }
        await assertNoOverflow(page);
        const { from, to, filter } = reads.at(-1);
        assert.deepEqual(reads.at(-2), reads.at(-1));
        assert.equal(Date.parse(to) - Date.parse(from), 30 * 86400000);
        assert.deepEqual(filter, {
            regionCodes: ["KUN"],
            observerIds: [observer],
            packetTypes: ["GROUP_TEXT"],
        });
        const link = page.getByRole("link", { name: "View receptions" });
        const url = new URL(await link.getAttribute("href"), origin);
        assert.equal(url.pathname, "/packets");
        assert.equal(url.searchParams.get("packetMode"), "receptions");
        for (const [key, values] of Object.entries(filter))
            assert.deepEqual(JSON.parse(url.searchParams.get(key)), values);
        assert.equal(Date.parse(url.searchParams.get("from")), Date.parse(from));
        assert.equal(Date.parse(url.searchParams.get("to")), Date.parse(to));
        await quality.click();
        await page.getByRole("radio", { name: "24h", checked: true }).waitFor();
        await traffic.click();
        await page.getByRole("radio", { name: "30d", checked: true }).waitFor();
        assert.match(await page.getByRole("combobox", { name: /Observer/ }).innerText(), /Hilltop/);
    });
});

test("Observer activity pins both observers and flood overlap to one selection and recovers from missing data", async () => {
    await withShell({ viewport: { width: 320, height: 640 } }, async (page) => {
        const hill = "706d69b6-fba0-4d4a-8d55-f92bac784777";
        const river = "22773009-2e47-4e15-95bb-f57d79725dff";
        const observers = {
            edges: [
                {
                    node: {
                        id: hill,
                        name: "Hilltop",
                        publicKey: "AA".repeat(32),
                        status: "ONLINE",
                        deviceUptimeSeconds: 950,
                        uptimeSeconds: 240,
                    },
                },
                {
                    node: {
                        id: river,
                        name: "Riverside",
                        publicKey: "BB".repeat(32),
                        status: "STALE",
                        deviceUptimeSeconds: 10,
                        uptimeSeconds: null,
                    },
                },
            ],
            pageInfo: { hasNextPage: false, endCursor: null },
        };
        let fail = true;
        let choices = 0;
        const reads = [];
        await page.route("**/graphql", async (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName === "ObserverChoices") {
                choices++;
                return route.fulfill({ json: { data: { observers } } });
            }
            if (operationName === "PacketFilterOptions") {
                const regions = {
                    edges: [{ node: { code: "KUN" } }],
                    pageInfo: observers.pageInfo,
                };
                return route.fulfill({ json: { data: { observers, regions } } });
            }
            if (!["ObserverActivity", "ObserverOverlap"].includes(operationName))
                return route.fallback();
            reads.push(variables);
            const { from, to, observerAId, observerBId, mode } = variables;
            const range = { from, to, historyCoverage: "UNKNOWN" };
            const missing = { average: null, sampleCount: 0 };
            const data =
                operationName === "ObserverActivity"
                    ? {
                          observerActivitySummary: {
                              ...range,
                              __typename: "MeshObserverActivitySummary",
                              intervalSeconds: 900,
                              receptionCount: 0,
                              wirePacketCount: 0,
                              sharedPayloadCount: 0,
                              firstArrivedAt: null,
                              lastArrivedAt: null,
                              directHearings: {
                                  receptionCount: 0,
                                  advertiserCount: 0,
                                  lastArrivedAt: null,
                              },
                              snr: missing,
                              rssi: missing,
                              packetTypeCounts: [],
                              buckets: [],
                          },
                      }
                    : {
                          observerFloodOverlap: fail
                              ? {
                                    __typename: "MeshObserverFloodOverlapNotFoundError",
                                    message: "Observer unavailable",
                                }
                              : {
                                    ...range,
                                    __typename: "MeshObserverFloodOverlap",
                                    observerAId,
                                    observerBId,
                                    mode,
                                    onlyACount: 0,
                                    onlyBCount: 0,
                                    bothCount: 0,
                                    unionCount: 0,
                                    overlapFraction: null,
                                },
                      };
            return route.fulfill({ json: { data } });
        });
        await page.goto(`${origin}/analytics`);
        await assertSection(page, "Analytics");
        assert.equal(choices, 0);
        const view = page.getByRole("tab", { name: "Observers" });
        await page.getByRole("tab", { name: "Path quality" }).press("End");
        await view.press("Enter");
        const select = async (label, value) => {
            const trigger = page.getByRole("combobox", { name: label });
            await trigger.press("Enter");
            await page.getByRole("option", { name: value, exact: true }).click();
        };
        await page.getByRole("combobox", { name: /Observer A/ }).waitFor();
        assert.deepEqual(reads, []);
        await select(/Observer A/, "Hilltop");
        await page.getByText(/Hilltop: No stored receptions/).waitFor();
        assert.equal(reads.length, 1);
        await page.getByRole("combobox", { name: /Observer B/ }).press("Enter");
        assert.equal(await page.getByRole("option", { name: "Hilltop" }).count(), 0);
        await page.getByRole("option", { name: "Riverside" }).click();
        await page.getByRole("alert").getByText("Couldn’t load observer activity").waitFor();
        assert.equal(await page.getByRole("table", { name: "Recorded activity" }).count(), 0);
        fail = false;
        await page.getByRole("button", { name: "Retry activity" }).click();
        const empty = page.getByText(/Overlap is undefined/);
        await empty.waitFor();
        const overlap = page.getByRole("region", { name: "Flood overlap" });
        assert.doesNotMatch(await overlap.innerText(), /%/);
        await page.getByRole("row", { name: "Connection uptime (s) 240 —" }).waitFor();
        await page.getByRole("radio", { name: "30d" }).click();
        await empty.waitFor();
        for (const [label, value] of [
            [/Receiving region/, "KUN"],
            [/Packet type/, "Group text"],
            [/Flood comparison/, "Shared flood payloads"],
        ]) {
            await select(label, value);
            await empty.waitFor();
        }
        await page.getByRole("button", { name: "Swap observers" }).press("Space");
        await page.getByRole("row", { name: "Connection uptime (s) — 240" }).waitFor();
        const latest = reads.slice(-3);
        const comparison = latest.find((read) => read.observerAId);
        const { from, to } = comparison;
        const range = { from, to, filter: { regionCodes: ["KUN"], packetTypes: ["GROUP_TEXT"] } };
        assert.equal(Date.parse(to) - Date.parse(from), 30 * 86400000);
        assert.deepEqual(comparison, {
            ...range,
            observerAId: river,
            observerBId: hill,
            mode: "SHARED_PAYLOAD",
        });
        for (const observerId of [hill, river])
            assert.deepEqual(
                latest.find((read) => read.observerId === observerId),
                { ...range, observerId },
            );
        await assertNoOverflow(page);
        await page.getByRole("tab", { name: "Path quality" }).click();
        await assertSection(page, "Analytics");
        await view.click();
        await page.getByRole("radio", { name: "30d", checked: true }).waitFor();
        await empty.waitFor();
        await select(/Observer B/, "No comparison");
        await page.getByRole("row", { name: "Device uptime (s) 10" }).waitFor();
        assert.equal(await overlap.count(), 0);
    });
});

test("desktop header reaches every section and keeps an understated footer at the bottom", async () => {
    await withShell({ viewport: { width: 1440, height: 900 } }, async (page) => {
        const nav = page.getByRole("navigation", { name: "Main navigation" });
        assert.deepEqual(await nav.getByRole("link").allTextContents(), [
            ...primarySections,
            ...overflowSections,
        ]);
        assert.equal(await nav.getByRole("button", { name: "More", exact: true }).count(), 0);
        for (const name of [...primarySections, ...overflowSections]) {
            const link = nav.getByRole("link", { name, exact: true });
            await link.click();
            await assertSection(page, name);
            assert.equal(await link.getAttribute("aria-current"), "page");
            assert.equal(await nav.locator('[aria-current="page"]').count(), 1);
        }
        const footer = page.getByRole("contentinfo");
        assert.ok(await footer.isVisible());
        assert.match(await footer.innerText(), /Pulsas\s*·\s*Atviras Tinklas/);
        const bounds = await footer.boundingBox();
        assert.equal(Math.round(bounds.y + bounds.height), 900);
        const creditStart = await footer.evaluate((node) => {
            const range = document.createRange();
            range.selectNodeContents(node.firstChild);
            return range.getBoundingClientRect().x;
        });
        const paddingStart = await footer.evaluate((node) =>
            parseFloat(getComputedStyle(node).paddingInlineStart),
        );
        assert.ok(
            Math.abs(creditStart - bounds.x - paddingStart) < 0.1,
            "Bottom-bar credit must be left aligned",
        );
        await assertNoOverflow(page);
        assert.equal(await page.locator(".app-shell").count(), 1);
        assert.equal(await page.getByRole("main").count(), 1);
        await nav.getByRole("link", { name: "Packets", exact: true }).click();
        await assertSection(page, "Packets");
    });
});

test("navigation controls, icons, and labels stay stable between standard section routes", async () => {
    for (const width of [1440, 390]) {
        await withShell({ viewport: { width, height: 900 } }, async (page) => {
            const nav = page.getByRole("navigation", { name: "Main navigation" });
            const geometry = () =>
                nav.evaluate((node) =>
                    [...node.querySelectorAll(":scope > a, :scope > button")]
                        .filter((control) => control.checkVisibility())
                        .map((control) => ({
                            label: control.textContent,
                            rects: [
                                control,
                                control.querySelector("svg"),
                                control.querySelector("span"),
                            ].map((part) => {
                                const { x, y, width, height } = part.getBoundingClientRect();
                                return { x, y, width, height };
                            }),
                        })),
                );
            const initial = await geometry();
            const directSections =
                width === 390 ? primarySections : [...primarySections, ...overflowSections];
            for (const name of directSections.filter((name) => name !== "Map")) {
                await nav.getByRole("link", { name, exact: true }).click();
                await assertSection(page, name);
                assert.deepEqual(
                    await geometry(),
                    initial,
                    `${name} selection must not move navigation`,
                );
            }
            if (width === 390) {
                await nav.getByRole("button", { name: "More", exact: true }).click();
                const analytics = page.getByRole("menuitem", { name: "Analytics", exact: true });
                await analytics.waitFor();
                assert.deepEqual(
                    await geometry(),
                    initial,
                    "Opening More must not move navigation",
                );
                await analytics.click();
                await assertSection(page, "Analytics");
                assert.deepEqual(
                    await geometry(),
                    initial,
                    "Selecting an overflow destination must not move More",
                );
            }
        });
    }
});

test("Packets and Map share header and navigation geometry before and after lazy map loading", async () => {
    for (const options of [
        { viewport: { width: 1440, height: 900 } },
        { viewport: { width: 390, height: 900 }, isMobile: true, hasTouch: true },
    ]) {
        await withShell(options, async (page) => {
            const geometry = () =>
                page.evaluate(() =>
                    Object.fromEntries(
                        [
                            ".app-header",
                            ".app-brand",
                            ".app-navigation",
                            ".app-appearance-trigger",
                        ].map((selector) => {
                            const { x, y, width, height } = document
                                .querySelector(selector)
                                .getBoundingClientRect();
                            return [selector, { x, y, width, height }];
                        }),
                    ),
                );
            const initial = await geometry();
            const nav = page.getByRole("navigation", { name: "Main navigation" });
            await nav.getByRole("link", { name: "Map", exact: true }).click();
            await assertSection(page, "Map");
            assert.deepEqual(
                await geometry(),
                initial,
                "Map must not apply route-specific shell sizing",
            );
            await nav.getByRole("link", { name: "Packets", exact: true }).click();
            await assertSection(page, "Packets");
            assert.deepEqual(
                await geometry(),
                initial,
                "Loading map CSS must not change other routes",
            );
        });
    }
});

test("mobile touch navigation moves overflow destinations into More and marks the current section", async () => {
    await withShell(
        { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            const nav = page.getByRole("navigation", { name: "Main navigation" });
            const more = nav.getByRole("button", { name: /^More/ });
            assert.equal(await page.getByRole("contentinfo").count(), 0);
            assert.deepEqual(await nav.getByRole("link").allTextContents(), primarySections);
            for (const name of primarySections) {
                const link = nav.getByRole("link", { name, exact: true });
                await link.tap();
                await assertSection(page, name);
                assert.ok(await nav.isVisible());
                assert.equal(await link.getAttribute("aria-current"), "page");
                const bounds = await link.boundingBox();
                assert.ok(bounds.height >= 44 && bounds.width >= 44);
            }
            for (const name of overflowSections) {
                await more.tap();
                const menu = page.getByRole("menu");
                assert.deepEqual(
                    await menu.getByRole("menuitem").allTextContents(),
                    overflowSections,
                );
                const bounds = await menu.boundingBox();
                assert.ok(bounds.x >= 0 && bounds.x + bounds.width <= 390);
                assert.ok(bounds.y >= 0 && bounds.y + bounds.height <= 844);
                await menu.getByRole("menuitem", { name, exact: true }).tap();
                await assertSection(page, name);
                await menu.waitFor({ state: "hidden" });
                assert.notEqual(await more.getAttribute("data-overflow-selected"), null);
                await more.tap();
                assert.equal(
                    await page
                        .getByRole("menuitem", { name, exact: true })
                        .getAttribute("aria-current"),
                    "page",
                );
                await page.keyboard.press("Escape");
                await menu.waitFor({ state: "hidden" });
            }
            await assertNoOverflow(page);
            assert.equal(await page.locator(".app-shell").count(), 1);
            assert.equal(await page.getByRole("main").count(), 1);
            await nav.getByRole("link", { name: "Packets", exact: true }).tap();
            await assertSection(page, "Packets");
            assert.equal(await more.getAttribute("data-overflow-selected"), null);
        },
    );
});

test("skip link and keyboard More navigation preserve focus and dismissal", async () => {
    await withShell({ viewport: { width: 390, height: 844 } }, async (page) => {
        await page.keyboard.press("Tab");
        const skip = page.getByRole("link", { name: "Skip to content", exact: true });
        assert.ok(await skip.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Enter");
        assert.ok(await page.getByRole("main").evaluate((node) => node === document.activeElement));
        const more = page.getByRole("button", { name: /^More/ });
        await more.focus();
        await page.keyboard.press("Enter");
        const menu = page.getByRole("menu");
        await menu.waitFor();
        await page.getByRole("menuitem", { name: "Analytics", exact: true }).waitFor();
        await page.waitForFunction(
            () => document.activeElement?.getAttribute("role") === "menuitem",
        );
        await page.keyboard.press("End");
        assert.ok(
            await page
                .getByRole("menuitem", { name: "Analytics", exact: true })
                .evaluate((node) => node === document.activeElement),
        );
        await page.keyboard.press("Escape");
        await menu.waitFor({ state: "hidden" });
        assert.ok(await more.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Space");
        await menu.waitFor();
        await page.keyboard.press("Home");
        await page.keyboard.press("Enter");
        await assertSection(page, "Analytics");
        await menu.waitFor({ state: "hidden" });
        assert.ok(await more.evaluate((node) => node === document.activeElement));
        await more.press("Enter");
        await menu.waitFor();
        await page.getByRole("heading", { name: "Analytics", exact: true }).click();
        await menu.waitFor({ state: "hidden" });
    });
});

test("small and enlarged-text layouts scroll content clear of the bottom navigation", async () => {
    for (const width of [320, 768, 1024]) {
        await withShell({ viewport: { width, height: 600 } }, async (page) => {
            await assertNoOverflow(page);
            await page.goto(`${origin}/analytics`);
            await assertSection(page, "Analytics");
            await page.evaluate(() => {
                document.documentElement.style.fontSize = "20px";
                const content = document.querySelector(".path-quality");
                const paragraph = document.createElement("p");
                paragraph.textContent = "Long content for shell scrolling verification. ".repeat(
                    120,
                );
                content.prepend(paragraph);
            });
            const lastMessage = page.getByText("No current catalogue collisions.", {
                exact: true,
            });
            await lastMessage.scrollIntoViewIfNeeded();
            await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
            await assertNoOverflow(page);
            const message = await lastMessage.boundingBox();
            const nav = await page
                .getByRole("navigation", { name: "Main navigation" })
                .boundingBox();
            const fixedNavigation = await page
                .getByRole("navigation", { name: "Main navigation" })
                .evaluate((node) => getComputedStyle(node).position === "fixed");
            if (fixedNavigation) {
                assert.ok(
                    message.y + message.height <= nav.y,
                    "The last message must remain above mobile navigation",
                );
                for (const control of await page
                    .getByRole("navigation")
                    .locator(":scope > a, :scope > button")
                    .all()) {
                    if (!(await control.isVisible())) continue;
                    const bounds = await control.boundingBox();
                    const label = await control.locator("span").first().boundingBox();
                    if (label)
                        assert.ok(
                            label.x >= bounds.x && label.x + label.width <= bounds.x + bounds.width,
                            "Large-text navigation labels must stay within their targets",
                        );
                    assert.ok(
                        bounds.y + bounds.height <= 600,
                        "Large-text navigation targets must stay in the viewport",
                    );
                }
            } else {
                const header = await page.getByRole("banner").boundingBox();
                assert.ok(
                    message.y >= header.y + header.height,
                    "The last message must remain below the desktop header",
                );
                assert.ok(message.y + message.height <= 600);
                assert.ok(await page.getByRole("contentinfo").isVisible());
            }
            assert.ok(message.y >= 0);
        });
    }
});

test("compact bottom navigation keeps visible labels, accessible names, and SDK actions", async () => {
    for (const { width, fontSize } of [
        { width: 320, fontSize: 16 },
        { width: 320, fontSize: 20 },
        { width: 390, fontSize: 16 },
        { width: 390, fontSize: 20 },
    ]) {
        await withShell(
            { viewport: { width, height: 844 } },
            async (page) => {
                await page.evaluate((size) => {
                    document.documentElement.style.fontSize = `${size}px`;
                }, fontSize);
                const nav = page.getByRole("navigation", { name: "Main navigation" });
                for (const name of [...primarySections, "More"]) {
                    const control = nav.getByRole(name === "More" ? "button" : "link", {
                        name,
                        exact: true,
                    });
                    assert.ok(await control.isVisible(), `${name} must remain accessible by name`);
                    assert.ok(
                        await control.locator("span").isVisible(),
                        `${name} label at ${width}px / ${fontSize}px text`,
                    );
                    assert.equal(
                        await control.evaluate((node) => node.scrollWidth > node.clientWidth),
                        false,
                    );
                    assert.ok(await control.locator("svg").isVisible());
                    const bounds = await control.boundingBox();
                    assert.ok(bounds.width >= 44 && bounds.height >= 44);
                }
                const geometry = () =>
                    nav.locator(":scope > a").evaluateAll((nodes) =>
                        nodes
                            .filter((node) => node.offsetWidth)
                            .map((node) => {
                                const rect = node.getBoundingClientRect();
                                const icon = node.querySelector("svg").getBoundingClientRect();
                                return {
                                    x: rect.x,
                                    y: rect.y,
                                    width: rect.width,
                                    height: rect.height,
                                    iconX: icon.x,
                                    iconY: icon.y,
                                };
                            }),
                    );
                const before = await geometry();
                await nav.getByRole("link", { name: "Channels", exact: true }).click();
                await assertSection(page, "Channels");
                assert.equal(
                    await nav
                        .getByRole("link", { name: "Channels", exact: true })
                        .getAttribute("aria-current"),
                    "page",
                );
                assert.deepEqual(await geometry(), before);
                const result = await page.evaluate(async () => {
                    const { agent } = await import("/tests/app-agent.mjs");
                    const labels = agent
                        .snapshot()
                        .filter((entry) => !entry.offPage)
                        .map((entry) => entry.label);
                    const action = await agent.act({
                        steps: [{ ref: "More", action: "press", args: ["Analytics"] }],
                    });
                    return { labels, action };
                });
                for (const name of [...primarySections, "More"])
                    assert.ok(
                        result.labels.includes(name),
                        `${name} is missing from the SDK snapshot`,
                    );
                assert.equal(result.action.ok, true, result.action.error?.message);
                await assertSection(page, "Analytics");
                assert.notEqual(
                    await nav
                        .getByRole("button", { name: "More", exact: true })
                        .getAttribute("data-overflow-selected"),
                    null,
                );
                await assertNoOverflow(page);
            },
            true,
        );
    }
});

test("SDK agents can search and filter Nodes without a gateway connection", async () => {
    await withShell(
        {},
        async (page) => {
            await page.getByRole("link", { name: "Nodes", exact: true }).click();
            await assertSection(page, "Nodes");
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const type = agent
                    .snapshot()
                    .find((entry) => entry.component === "select" && /type/i.test(entry.label));
                if (!type) throw new Error("Node type filter not found");
                return agent.act({
                    steps: [
                        { ref: "Search nodes", action: "setValue", args: ["relay"] },
                        { ref: type.ref, action: "setValue", args: ["REPEATER"] },
                    ],
                });
            });
            assert.equal(result.ok, true, result.error?.message);
            const input = page.getByRole("searchbox", { name: "Search nodes" });
            assert.equal(await input.inputValue(), "relay");
            assert.match(
                await page.getByRole("combobox", { name: /type/i }).innerText(),
                /Repeater/,
            );
            for (const label of ["Observers", "All"]) {
                const action = await page.evaluate(async (label) => {
                    const { agent } = await import("/tests/app-agent.mjs");
                    const entries = agent
                        .snapshot()
                        .filter((entry) => !entry.offPage && entry.component !== "more");
                    for (const entry of entries)
                        if (!entry.label)
                            throw new Error(`Unnamed ${entry.component} ${entry.ref}`);
                    const view = entries.find((entry) => entry.label === "Node view");
                    const choice = view?.items?.find((item) => item.label === label);
                    if (!choice) throw new Error(`Node view is missing ${label}`);
                    return agent.act({
                        steps: [{ ref: view.ref, action: "setValue", args: [choice.value] }],
                    });
                }, label);
                assert.equal(action.ok, true, action.error?.message);
                await page
                    .getByRole("radio", { name: label, exact: true, checked: true })
                    .waitFor();
                if (label === "Observers") {
                    await page.waitForURL(`${origin}/nodes?view=observers`);
                    await page
                        .getByRole("table", { name: "Observers" })
                        .getByText("No observers recorded.")
                        .waitFor();
                    assert.equal(
                        await page
                            .getByRole("link", { name: "Nodes", exact: true })
                            .getAttribute("aria-current"),
                        "page",
                    );
                }
            }
            await page.waitForURL(`${origin}/nodes`);
            assert.equal(await input.inputValue(), "relay");
            assert.match(
                await page.getByRole("combobox", { name: /type/i }).innerText(),
                /Repeater/,
            );
        },
        true,
    );
});

test("SDK agents discover and operate shell navigation at desktop and mobile widths", async () => {
    for (const width of [1440, 390]) {
        await withShell(
            { viewport: { width, height: 900 } },
            async (page) => {
                const visibleSnapshot = () =>
                    page.evaluate(async () => {
                        const { agent } = await import("/tests/app-agent.mjs");
                        return agent
                            .snapshot()
                            .filter((entry) => !entry.offPage && entry.component !== "more");
                    });
                const snapshot = await visibleSnapshot();
                for (const entry of snapshot)
                    assert.ok(entry.label, `${entry.component} ${entry.ref} has no name`);
                const labels = snapshot.map((entry) => entry.label);
                for (const label of ["Pulsas home", "Skip to content", ...primarySections]) {
                    assert.ok(labels.includes(label), `${label} is missing from the SDK snapshot`);
                }
                const search = page.getByRole("searchbox", { name: /^Search packets/ });
                assert.ok(await search.isEnabled());
                if (width === 1440) {
                    assert.ok(!labels.includes("More"), "More must not be discoverable on desktop");
                    for (const label of overflowSections)
                        assert.ok(
                            labels.includes(label),
                            `${label} is missing from the SDK snapshot`,
                        );
                    assert.ok(
                        snapshot.some(
                            (entry) =>
                                entry.component === "resizable" &&
                                entry.label === "Resize packet filters",
                        ),
                        "The desktop filter splitter must be discoverable",
                    );
                    const toggle = page.getByRole("button", { name: "Hide filters", exact: true });
                    await toggle.press("Enter");
                    const showFilters = page.getByRole("button", {
                        name: "Show filters",
                        exact: true,
                    });
                    assert.ok(
                        await showFilters.evaluate((node) => node === document.activeElement),
                        "Hiding filters must retain focus on the toggle",
                    );
                    const singlePane = await visibleSnapshot();
                    assert.ok(
                        !singlePane.some((entry) => entry.component === "resizable"),
                        "With the desktop filters hidden, there is no splitter to operate",
                    );
                    assert.ok(await search.isVisible());
                    assert.ok(await search.isEnabled());
                    await showFilters.press("Enter");
                    assert.ok(
                        await toggle.evaluate((node) => node === document.activeElement),
                        "Showing filters must retain focus on the toggle",
                    );
                    assert.ok(
                        (await visibleSnapshot()).some(
                            (entry) =>
                                entry.component === "resizable" &&
                                entry.label === "Resize packet filters",
                        ),
                        "Showing the filters restores the splitter",
                    );
                } else {
                    assert.ok(labels.includes("More"), "More must be discoverable on mobile");
                    assert.ok(
                        !snapshot.some((entry) => entry.component === "resizable"),
                        "The compact packet layout has no splitter for the agent to operate",
                    );
                }
                const act = async (steps) => {
                    const result = await page.evaluate(async (steps) => {
                        const { agent } = await import("/tests/app-agent.mjs");
                        const controls = agent.snapshot().filter((entry) => !entry.offPage);
                        return agent.act({
                            steps: steps.map((step) => ({
                                ...step,
                                ref:
                                    controls.find((entry) => entry.label === step.ref)?.ref ??
                                    step.ref,
                            })),
                        });
                    }, steps);
                    assert.equal(result.ok, true, result.error?.message);
                };
                for (const name of width === 1440
                    ? [...primarySections, ...overflowSections]
                    : primarySections) {
                    await act([{ ref: name, action: "press" }]);
                    await assertSection(page, name);
                }
                if (width === 390) {
                    for (const name of overflowSections) {
                        await act([{ ref: "More", action: "press", args: [name] }]);
                        await assertSection(page, name);
                    }
                }
                await act([{ ref: "Pulsas home", action: "press" }]);
                await assertSection(page, "Packets");
                await act([{ ref: "Skip to content", action: "press" }]);
                assert.ok(
                    await page
                        .getByRole("main")
                        .evaluate((node) => node === document.activeElement),
                );
                assert.ok(await search.isEnabled());
                assert.ok(
                    (await visibleSnapshot()).some(
                        ({ label, actions }) =>
                            label.startsWith("Search packets") && actions.length > 0,
                    ),
                    "Packet search must offer SDK actions",
                );
            },
            true,
        );
    }
});
