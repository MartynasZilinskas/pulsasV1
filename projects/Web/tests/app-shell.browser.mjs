import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
const primarySections = ["Packets", "Channels", "Map", "Nodes"];
const overflowSections = ["Analytics", "Network Health"];
let browser;

before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
});

after(async () => {
    await browser?.close();
});

function emptyTraffic(operationName, { from, to }) {
    const range = { from, to, historyCoverage: "UNKNOWN" };
    const absent = { sampleCount: 0, average: null };
    const histogram = { sampleCount: 0, buckets: [] };
    if (operationName === "TrafficOverview") {
        return {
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
        };
    }
    return {
        meshTrafficDistributions: {
            ...range,
            frameSizeBytes: histogram,
            rssi: histogram,
            snr: histogram,
            routing: { routeCounts: [], scopeCounts: [], pathCounts: [] },
        },
    };
}

async function withShell(options, verify, useAgent = false, quality) {
    const page = await browser.newPage({ ...options, reducedMotion: "reduce" });
    const errors = [];
    const disallowedRequests = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.routeWebSocket("**/*", (socket) => socket.close());
    await page.route("**/*", async (route) => {
        const request = route.request();
        const target = new URL(request.url());
        if (target.origin === origin && target.pathname === "/geography/areas.geojson")
            return route.fulfill({ status: 404 });
        if (target.origin === origin && target.pathname === "/graphql") {
            const empty = { edges: [], pageInfo: { hasNextPage: false, endCursor: null } };
            const { query, operationName, variables } = request.postDataJSON();
            if (operationName === "NetworkHealth")
                return route.fulfill({ json: { data: { observerReportFindings: empty } } });
            if (operationName === "ObserverReceptionHealth")
                return route.fulfill({ json: { data: { observerReceptionFindings: empty } } });
            if (operationName === "RepeaterActivityHealth")
                return route.fulfill({ json: { data: { repeaterActivityFindings: empty } } });
            if (operationName === "ForwardingDeclineHealth")
                return route.fulfill({ json: { data: { forwardingDeclineFindings: empty } } });
            if (operationName === "LinkDeclineHealth")
                return route.fulfill({ json: { data: { linkDeclineFindings: empty } } });
            if (operationName === "DistantLinkHealth")
                return route.fulfill({ json: { data: { distantLinkFindings: empty } } });
            if (operationName === "NightGapHealth")
                return route.fulfill({ json: { data: { nightGapFindings: empty } } });
            if (operationName === "PropagationHealth")
                return route.fulfill({ json: { data: { propagationFindings: empty } } });
            if (operationName === "RoutingLoopHealth")
                return route.fulfill({ json: { data: { routingLoopFindings: empty } } });
            if (operationName === "ResolutionDeclineHealth")
                return route.fulfill({ json: { data: { resolutionDeclineFindings: empty } } });
            if (operationName === "RouteChangeHealth")
                return route.fulfill({ json: { data: { routeChangeFindings: empty } } });
            if (["TrafficOverview", "TrafficDistributions"].includes(operationName))
                return route.fulfill({ json: { data: emptyTraffic(operationName, variables) } });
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
    assert.equal(new URL(page.url()).pathname, `/${name.toLowerCase().replaceAll(" ", "-")}`);
    if (name === "Network Health") {
        await page.getByText("No network health findings.").waitFor();
        return;
    }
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
    await page.getByRole("tab", { name: "Mesh", selected: true }).waitFor();
    await page.getByRole("link", { name: "View receptions" }).waitFor();
}

async function assertNoOverflow(page) {
    assert.ok(
        await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth),
        "The shell must not overflow horizontally",
    );
}

test("Network Health separates missing reports, uncertain coverage and recoveries with packet history", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const feed = {
                id: "incident-1",
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                observerName: "Hilltop",
                regionCodes: ["KUN", "VNO"],
                assessment: "FEED_MISSING",
                severity: "WARNING",
                detectedAt: "2026-11-20T13:00:00Z",
                checkedAt: "2026-11-20T14:00:00Z",
                recoveredAt: null,
                lastStatusArrival: "2026-11-20T12:52:00Z",
                lastPacketArrival: "2026-11-20T12:54:00Z",
                expectedStatusSeconds: 120,
                expectedPacketSeconds: 45,
            };
            const status = {
                ...feed,
                id: "incident-2",
                observerName: "Riverside",
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                assessment: "STATUS_MISSING",
                severity: "OBSERVATION",
                lastPacketArrival: "2026-11-20T13:59:55Z",
            };
            const shared = {
                ...feed,
                id: "incident-3",
                observerName: null,
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784779",
                assessment: "COVERAGE_UNCERTAIN",
                lastStatusArrival: null,
                expectedStatusSeconds: null,
            };
            const recovery = {
                ...feed,
                id: "incident-4",
                assessment: "INGESTION_FAILURE",
                detectedAt: "2026-11-19T13:00:00Z",
                recoveredAt: "2026-11-19T14:00:00Z",
                checkedAt: "2026-11-19T14:00:00Z",
            };
            const overlap = [
                { ...feed, recoveredAt: feed.checkedAt, lastPacketArrival: feed.checkedAt },
                {
                    ...status,
                    checkedAt: "2026-11-20T14:05:00Z",
                    lastPacketArrival: "2026-11-20T14:04:55Z",
                },
                { ...shared, checkedAt: "2026-11-20T13:50:00Z" },
            ];
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName !== "NetworkHealth") return route.fallback();
                const next = variables.after === "more";
                const observerReportFindings = {
                    edges: (next ? [...overlap, recovery] : [status, feed, shared]).map((node) => ({
                        node,
                    })),
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "more" },
                };
                return route.fulfill({ json: { data: { observerReportFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).press("Enter");
            const warnings = page.getByRole("region", { name: "Warnings" });
            const observations = page.getByRole("region", { name: "Observations" });
            await warnings.getByText(/suspected observer outage/).waitFor();
            assert.equal(await warnings.getByRole("article").count(), 2);
            for (const text of [
                "Hilltop",
                "Regions that lost this feed: KUN, VNO",
                "Regions with uncertain coverage: KUN, VNO",
                "Every 2 min",
                "Every 45 s",
                "2026-11-20 12:54:00",
                "2026-11-20 13:00:00",
                "2026-11-20 14:00:00",
                shared.observerId,
                "Interval unknown",
                "Coverage uncertain · cause unknown",
            ]) {
                assert.ok(
                    await warnings.getByText(text, { exact: true }).first().isVisible(),
                    text,
                );
            }
            await observations
                .getByText(/Missing status update · packets still arriving/)
                .waitFor();
            await observations.getByText("2026-11-20 13:59:55").waitFor();
            await observations.getByText("Regions: KUN, VNO", { exact: true }).waitFor();
            const labels = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent
                    .snapshot()
                    .filter((entry) => !entry.offPage)
                    .map((entry) => entry.label);
            });
            assert.ok(labels.every(Boolean));
            for (const label of [
                "Refresh findings",
                "Load more observer reports",
                `Packet history for Hilltop at ${feed.detectedAt}`,
            ])
                assert.ok(labels.includes(label), label);
            const press = async (ref) => {
                const result = await page.evaluate(async (ref) => {
                    const { agent } = await import("/tests/app-agent.mjs");
                    return agent.act({ steps: [{ ref, action: "press" }] });
                }, ref);
                assert.equal(result.ok, true, result.error?.message);
            };
            await press("Load more observer reports");
            const recovered = page.getByRole("region", { name: "Recovered" });
            await recovered.getByText(/The Worker observed an ingestion interruption/).waitFor();
            await recovered.getByText(/suspected observer outage/).waitFor();
            assert.equal(await warnings.getByRole("article").count(), 1);
            await warnings.getByText("2026-11-20 14:00:00").waitFor();
            await observations.getByText("2026-11-20 14:04:55").waitFor();
            assert.deepEqual(await page.getByRole("heading", { level: 2 }).allTextContents(), [
                "Warnings",
                "Observations",
                "Recovered",
            ]);
            assert.equal(await page.getByRole("article").count(), 4);
            for (const width of [1440, 1200, 1024, 768, 320]) {
                await page.setViewportSize({ width, height: 800 });
                await assertNoOverflow(page);
            }
            await press(`Packet history for Hilltop at ${recovery.detectedAt}`);
            await assertSection(page, "Packets");
            const params = new URL(page.url()).searchParams;
            assert.equal(params.get("packetMode"), "receptions");
            assert.deepEqual(JSON.parse(params.get("observerIds")), [feed.observerId]);
            assert.ok(Date.parse(params.get("from")) < Date.parse(recovery.detectedAt));
            assert.ok(Date.parse(params.get("to")) > Date.parse(recovery.recoveredAt));
        },
        true,
    );
});

test("Network Health compares reporting observers with shared traffic and keeps checks independent", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const drop = {
                id: "incident-1",
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                observerName: "Summit",
                detectedAt: "2026-11-20T14:00:00Z",
                checkedAt: "2026-11-20T14:05:00Z",
                recoveredAt: null,
                from: "2026-11-20T12:00:00Z",
                to: "2026-11-20T14:00:00Z",
                baselineFrom: "2026-11-13T12:00:00Z",
                baselineTo: "2026-11-19T14:00:00Z",
                receptions: 0,
                expectedReceptions: 42,
                baselineDays: 6,
                peerCount: 2,
                peerReceptions: 73,
                noiseFloor: null,
                minimumRssi: null,
                maximumRssi: null,
                insufficientEvidence: false,
            };
            const quiet = {
                ...drop,
                id: "quiet",
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                observerName: "Harbour",
                peerReceptions: 0,
                insufficientEvidence: true,
                receptions: 2,
                noiseFloor: -109.5,
                minimumRssi: -95,
                maximumRssi: -80,
            };
            const newStation = {
                ...quiet,
                id: "new",
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784780",
                observerName: "New station",
                baselineDays: 0,
                expectedReceptions: 0,
                peerCount: 0,
            };
            const recovered = {
                ...drop,
                checkedAt: "2026-11-20T16:05:00Z",
                recoveredAt: "2026-11-20T16:05:00Z",
            };
            const report = {
                id: drop.id,
                observerId: "706d69b6-fba0-4d4a-8d55-f92bac784779",
                observerName: "West",
                checkedAt: drop.checkedAt,
                detectedAt: drop.detectedAt,
                recoveredAt: null,
                regionCodes: ["KUN"],
                assessment: "FEED_MISSING",
                severity: "WARNING",
                lastPacketArrival: null,
                lastStatusArrival: null,
                expectedPacketSeconds: 30,
                expectedStatusSeconds: null,
            };
            let fail = false;
            let resumed = false;
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName === "NetworkHealth")
                    return route.fulfill({
                        json: {
                            data: {
                                observerReportFindings: {
                                    edges: [{ node: report }],
                                    pageInfo: { hasNextPage: true, endCursor: "report-next" },
                                },
                            },
                        },
                    });
                if (operationName !== "ObserverReceptionHealth") return route.fallback();
                if (fail) return route.fulfill({ status: 503, body: "Unavailable" });
                const next = variables.after === "reception-next";
                const observerReceptionFindings = {
                    edges: (next ? [quiet, newStation] : [resumed ? recovered : drop]).map(
                        (node) => ({ node }),
                    ),
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "reception-next" },
                };
                return route.fulfill({ json: { data: { observerReceptionFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).click();
            const warnings = page.getByRole("region", { name: "Warnings" });
            await warnings.getByText("West").waitFor();
            const summit = warnings.getByRole("article").filter({ hasText: "Summit" });
            await summit.getByText("Sustained reception drop").waitFor();
            for (const count of ["0", "42", "73"]) {
                assert.ok(await summit.getByText(count, { exact: true }).isVisible());
            }
            for (const text of [
                "Same hours on 6 of the prior 7 days",
                "2 peers normally hear the same flood packets",
                "2026-11-20 12:00:00 to 2026-11-20 14:00:00",
                "2026-11-13 12:00:00 to 2026-11-19 14:00:00",
            ]) {
                assert.ok((await summit.innerText()).includes(text), text);
            }
            assert.equal(await summit.getByText("Unknown", { exact: true }).count(), 3);
            const url = new URL(await summit.getByRole("link").getAttribute("href"), origin);
            assert.equal(url.searchParams.get("from"), drop.from);
            assert.equal(url.searchParams.get("to"), drop.to);
            assert.deepEqual(JSON.parse(url.searchParams.get("observerIds")), [drop.observerId]);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({
                    steps: [{ ref: "Load more observer receptions", action: "press" }],
                });
            });
            assert.equal(result.ok, true, result.error?.message);
            const observations = page.getByRole("region", { name: "Observations" });
            const harbour = observations.getByRole("article").filter({ hasText: "Harbour" });
            await harbour.getByText("Insufficient evidence of a receiver problem").waitFor();
            for (const text of ["0", "-109.5 dBm", "-95 dBm", "-80 dBm"])
                await harbour.getByText(text, { exact: true }).waitFor();
            const station = observations.getByRole("article").filter({ hasText: "New station" });
            await station.getByText("No baseline for these hours").waitFor();
            await station.getByText("Unknown", { exact: true }).waitFor();
            assert.ok(
                await page.getByRole("button", { name: "Load more observer reports" }).isVisible(),
            );
            await page.setViewportSize({ width: 320, height: 640 });
            await assertNoOverflow(page);
            fail = true;
            report.lastPacketArrival = "2026-11-20T13:55:00Z";
            const refresh = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref: "Refresh findings", action: "press" }] });
            });
            assert.ok(refresh.ok, refresh.error?.message);
            await page
                .getByRole("alert")
                .filter({
                    hasText:
                        /Could not refresh observer receptions.*These findings may be outdated/,
                })
                .waitFor();
            await warnings
                .getByRole("article")
                .filter({ hasText: "West" })
                .getByText("2026-11-20 13:55:00")
                .waitFor();
            assert.ok(await summit.isVisible());
            fail = false;
            resumed = true;
            await page.getByRole("button", { name: "Refresh findings" }).click();
            await page.getByRole("region", { name: "Recovered" }).getByText("Summit").waitFor();
            assert.equal(await summit.count(), 0);
            assert.equal(await warnings.getByRole("article").count(), 1);
        },
        true,
    );
});

test("Network Health distinguishes repeater silence from missing coverage and shows each recovery source", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const inactive = {
                id: "inactive",
                nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                nodeName: "North ridge",
                detectedAt: "2026-11-20T13:00:00Z",
                checkedAt: "2026-11-20T14:00:00Z",
                recoveredAt: null,
                lastAdvert: "2026-11-12T10:00:00Z",
                lastForwarding: "2026-11-13T13:00:00Z",
                limitSeconds: 604800,
                reportingObservers: 2,
                usualObservers: 3,
                minimumHopPrefixBytes: 2,
                coverageUnknown: false,
            };
            const gap = {
                ...inactive,
                id: "gap",
                nodeName: null,
                nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                reportingObservers: 0,
                lastForwarding: null,
                coverageUnknown: true,
                minimumHopPrefixBytes: 1,
                limitSeconds: 21600,
            };
            const resumed = {
                recoveredAt: "2026-11-20T15:00:00Z",
                checkedAt: "2026-11-20T15:00:00Z",
            };
            let recovered = false;
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName !== "RepeaterActivityHealth") return route.fallback();
                const next = variables.after === "repeater-next";
                const first = recovered
                    ? { ...inactive, ...resumed, lastForwarding: "2026-11-20T14:58:00Z" }
                    : inactive;
                const second = recovered
                    ? { ...gap, ...resumed, lastAdvert: "2026-11-20T14:59:00Z" }
                    : gap;
                const repeaterActivityFindings = {
                    edges: [{ node: next ? second : first }],
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "repeater-next" },
                };
                return route.fulfill({ json: { data: { repeaterActivityFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).click();
            const warning = page.getByRole("region", { name: "Warnings" });
            await warning.getByText("Inactive repeater", { exact: true }).waitFor();
            for (const text of [
                "North ridge",
                "2 of 3 usual observers reporting",
                "Last verified advert",
                "Signed time, not arrival",
                "2026-11-12 10:00:00",
                "Last strongly attributed forwarding",
                "2026-11-13 13:00:00",
                "Minimum hop prefix: 2 bytes",
                "7 days",
            ]) {
                assert.ok(await warning.getByText(text, { exact: true }).isVisible(), text);
            }
            const details = warning.getByRole("link", { name: /Node details for North ridge/ });
            assert.equal(await details.getAttribute("href"), `/nodes/${inactive.nodeId}`);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({
                    steps: [{ ref: "Load more repeater activity", action: "press" }],
                });
            });
            assert.ok(result.ok, result.error?.message);
            const observation = page.getByRole("region", { name: "Observations" });
            await observation.getByText("Repeater activity unknown · coverage gap").waitFor();
            for (const text of [
                gap.nodeId,
                "0 of 3 usual observers reporting",
                "No evidence",
                "Minimum hop prefix: 1 byte",
                "6 h",
            ]) {
                assert.ok(await observation.getByText(text, { exact: true }).isVisible(), text);
            }
            assert.equal(await observation.getByText(/inactive|power/i).count(), 0);
            await page.setViewportSize({ width: 320, height: 640 });
            await assertNoOverflow(page);
            recovered = true;
            await page.getByRole("button", { name: "Refresh findings" }).click();
            const history = page.getByRole("region", { name: "Recovered" });
            const forwarded = history.getByRole("article").filter({ hasText: inactive.nodeName });
            await forwarded.getByText("2026-11-20 14:58:00").waitFor();
            await forwarded.getByText("2026-11-12 10:00:00").waitFor();
            await history
                .getByRole("article")
                .filter({ hasText: gap.nodeId })
                .getByText("2026-11-20 14:59:00")
                .waitFor();
            assert.equal(await warning.count(), 0);
            assert.equal(await observation.count(), 0);
            await forwarded.getByRole("link").press("Enter");
            await page.waitForURL(`${origin}/nodes/${inactive.nodeId}`);
        },
        true,
    );
});

test("Network Health compares forwarding with regional traffic and refreshes late evidence", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const decline = {
                id: "drop",
                nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                nodeName: "East tower",
                detectedAt: "2026-11-20T14:00:00Z",
                checkedAt: "2026-11-20T14:05:00Z",
                recoveredAt: null,
                lastAdvert: "2026-11-20T13:58:00Z",
                from: "2026-11-20T12:00:00Z",
                to: "2026-11-20T14:00:00Z",
                forwarded: 0,
                expectedForwarded: 24,
                regionalTraffic: 96,
                expectedRegionalTraffic: 120,
                reportingObservers: 2,
                usualObservers: 3,
                baselineDays: 6,
                minimumHopPrefixBytes: 2,
                insufficientEvidence: false,
            };
            const quiet = {
                ...decline,
                id: "quiet",
                nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                nodeName: "West tower",
                regionalTraffic: 12,
                insufficientEvidence: true,
            };
            let current = decline;
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName !== "ForwardingDeclineHealth") return route.fallback();
                const next = variables.after === "decline-next";
                const forwardingDeclineFindings = {
                    edges: [{ node: next ? quiet : current }],
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "decline-next" },
                };
                return route.fulfill({ json: { data: { forwardingDeclineFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).click();
            const warnings = page.getByRole("region", { name: "Warnings" });
            await warnings.getByText("Forwarding declined despite a recent advert").waitFor();
            for (const text of [
                "East tower",
                "2 of 3 usual observers reporting",
                "0 actual · 24 expected",
                "96 actual · 120 expected",
                "Same hours on 6 of the prior 7 days",
                "2026-11-20 13:58:00",
                "Minimum hop prefix: 2 bytes",
            ]) {
                assert.ok(await warnings.getByText(text, { exact: true }).isVisible(), text);
            }
            assert.match(await warnings.innerText(), /2026-11-20 12:00:00 to 2026-11-20 14:00:00/);
            await page
                .getByText(/25%.*50%.*5 non-advert payloads per hour.*3 usable days/)
                .waitFor();
            const traffic = warnings.getByRole("link", { name: /Repeater traffic for East tower/ });
            assert.equal(await traffic.getAttribute("href"), `/nodes/${decline.nodeId}`);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({
                    steps: [{ ref: "Load more forwarding declines", action: "press" }],
                });
            });
            assert.ok(result.ok, result.error?.message);
            const observations = page.getByRole("region", { name: "Observations" });
            await observations.getByText("Insufficient evidence of a forwarding decline").waitFor();
            await observations.getByText("12 actual · 120 expected").waitFor();
            assert.equal(await warnings.getByRole("article").count(), 1);
            await page.setViewportSize({ width: 320, height: 640 });
            await assertNoOverflow(page);
            const refresh = page.getByRole("button", { name: "Refresh findings" });
            current = { ...decline, checkedAt: "2026-11-20T14:10:00Z", forwarded: 1 };
            await refresh.click();
            await warnings.getByText("1 actual · 24 expected").waitFor();
            current = {
                ...decline,
                from: "2026-11-20T14:00:00Z",
                to: "2026-11-20T16:00:00Z",
                checkedAt: "2026-11-20T16:05:00Z",
                recoveredAt: "2026-11-20T16:05:00Z",
                forwarded: 21,
            };
            await refresh.click();
            const history = page.getByRole("region", { name: "Recovered" });
            await history.getByText("Forwarding recovered").waitFor();
            await history.getByText("21 actual · 24 expected").waitFor();
            assert.equal(await warnings.count(), 0);
            await history.getByRole("link", { name: /Repeater traffic/ }).press("Enter");
            await page.waitForURL(`${origin}/nodes/${decline.nodeId}`);
        },
        true,
    );
});

test("Network Health keeps link directions separate and compares only covered hours", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const lost = {
                id: "outbound",
                fromNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                toNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                fromName: "East tower",
                toName: "West tower",
                evidence: "CONSECUTIVE_HOPS",
                detectedAt: "2026-11-20T14:00:00Z",
                checkedAt: "2026-11-20T14:05:00Z",
                recoveredAt: null,
                lastObserved: "2026-11-19T13:58:00Z",
                from: "2026-11-19T14:00:00Z",
                to: "2026-11-20T14:00:00Z",
                baselineFrom: "2026-11-12T14:00:00Z",
                recentHours: 0,
                baselineHours: 112,
                recentCoveredHours: 20,
                baselineCoveredHours: 140,
                minimumHopPrefixBytes: 2,
                coverageUnknown: false,
                lost: true,
            };
            const reverse = {
                ...lost,
                id: "reverse",
                fromNodeId: lost.toNodeId,
                toNodeId: lost.fromNodeId,
                fromName: lost.toName,
                toName: lost.fromName,
                evidence: "ADVERT_FIRST_HOP",
                recentHours: 3,
                lost: false,
                lastObserved: "2026-11-20T11:00:00Z",
            };
            const uncertain = {
                ...lost,
                id: "uncertain",
                toName: null,
                toNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784779",
                coverageUnknown: true,
                recentCoveredHours: 0,
                evidence: "DIRECT_ADVERT",
            };
            let current = lost;
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName !== "LinkDeclineHealth") return route.fallback();
                const next = variables.after === "link-next";
                const linkDeclineFindings = {
                    edges: (next ? [uncertain] : [current, reverse]).map((node) => ({ node })),
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "link-next" },
                };
                return route.fulfill({ json: { data: { linkDeclineFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).click();
            const warnings = page.getByRole("region", { name: "Warnings" });
            const outbound = warnings.getByRole("article").filter({ hasText: "Link lost" });
            const inbound = warnings
                .getByRole("article")
                .filter({ hasText: "Link activity declined" });
            await outbound.getByRole("heading", { name: "East tower to West tower" }).waitFor();
            await inbound.getByRole("heading", { name: "West tower to East tower" }).waitFor();
            for (const text of [
                "Inferred adjacent hops",
                "Minimum hop prefix: 2 bytes",
                "2026-11-19 13:58:00",
                "0 of 20 covered hours active (0%)",
                "112 of 140 covered hours active (80%)",
            ]) {
                assert.ok(await outbound.getByText(text, { exact: true }).isVisible(), text);
            }
            await inbound.getByText("3 of 20 covered hours active (15%)").waitFor();
            await inbound.getByText("Advert to first hop").waitFor();
            assert.equal(
                await outbound.getByRole("link").getAttribute("href"),
                `/nodes/${lost.fromNodeId}`,
            );
            assert.equal(
                await inbound.getByRole("link").getAttribute("href"),
                `/nodes/${reverse.fromNodeId}`,
            );
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref: "Load more link declines", action: "press" }] });
            });
            assert.ok(result.ok, result.error?.message);
            const observations = page.getByRole("region", { name: "Observations" });
            await observations.getByText("Link activity unknown · coverage gap").waitFor();
            await observations.getByText(uncertain.toNodeId).waitFor();
            await observations.getByText("No covered hours").waitFor();
            await observations.getByText("Direct advert to listener").waitFor();
            assert.equal(
                await observations.getByText(/Link lost|radio failure|Minimum hop prefix/).count(),
                0,
            );
            await page.setViewportSize({ width: 320, height: 640 });
            await assertNoOverflow(page);
            current = {
                ...lost,
                checkedAt: "2026-11-29T15:05:00Z",
                recoveredAt: "2026-11-29T15:05:00Z",
                lastObserved: "2026-11-29T14:55:00Z",
                from: "2026-11-28T15:00:00Z",
                to: "2026-11-29T15:00:00Z",
                recentHours: 1,
                lost: false,
            };
            await page.getByRole("button", { name: "Refresh findings" }).click();
            const history = page.getByRole("region", { name: "Recovered" });
            await history.getByText("Link activity recovered").waitFor();
            await history.getByText("2026-11-29 14:55:00").waitFor();
            assert.match(
                await history.innerText(),
                /Baseline · 7 days.*2026-11-12 14:00:00 to 2026-11-19 14:00:00/s,
            );
            await history.getByText("2026-11-28 15:00:00").waitFor();
            assert.equal(await outbound.count(), 0);
            assert.ok(await inbound.isVisible());
            await history.getByRole("link", { name: /Neighbor history/ }).press("Enter");
            await page.waitForURL(`${origin}/nodes/${lost.fromNodeId}`);
        },
        true,
    );
});

test("Network Health distinguishes new distant links from limited history and expiry", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const distant = {
                id: "east-west",
                fromNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                toNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                fromName: "East tower",
                toName: "West tower",
                evidence: "ADVERT_FIRST_HOP",
                detectedAt: "2026-11-20T14:00:00Z",
                checkedAt: "2026-11-20T14:05:00Z",
                recoveredAt: null,
                firstObserved: "2026-11-20T11:58:00Z",
                lastObserved: "2026-11-20T13:42:00Z",
                activeHours: 3,
                priorCoveredHours: 126,
                receptions: 17,
                distanceKm: 218.64,
                thresholdKm: 132.5,
                fromLocationSource: "Verified advert",
                toLocationSource: "Registry",
                minimumHopPrefixBytes: 2,
                historyUnknown: false,
            };
            const unknown = {
                ...distant,
                id: "west-east",
                fromNodeId: distant.toNodeId,
                toNodeId: distant.fromNodeId,
                fromName: distant.toName,
                toName: distant.fromName,
                fromLocationSource: distant.toLocationSource,
                toLocationSource: distant.fromLocationSource,
                priorCoveredHours: 125,
                thresholdKm: 100,
                historyUnknown: true,
            };
            let current = distant;
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName !== "DistantLinkHealth") return route.fallback();
                const next = variables.after === "distant-next";
                const distantLinkFindings = {
                    edges: [{ node: next ? unknown : current }],
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "distant-next" },
                };
                return route.fulfill({ json: { data: { distantLinkFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).click();
            const observations = page.getByRole("region", { name: "Observations" });
            const fresh = observations.getByRole("article").filter({ hasText: "New distant link" });
            await fresh.getByRole("heading", { name: "East tower to West tower" }).waitFor();
            for (const text of [
                "Advert to first hop",
                "218.6 km",
                "Local threshold: 132.5 km",
                "From: Verified advert",
                "To: Registry",
                "2026-11-20 11:58:00",
                "2026-11-20 13:42:00",
                "Latest 24-hour window with evidence",
                "Receptions: 17",
                "Active hours: 3",
                "126 hours covered",
                "Not seen during covered hours",
            ]) {
                assert.ok(await fresh.getByText(text, { exact: true }).isVisible(), text);
            }
            const explanation = await page.getByText(/The threshold starts at 100 km/).innerText();
            assert.match(
                explanation,
                /source had at least 8 distinct neighbors with known locations/,
            );
            assert.match(explanation, /median distance to those neighbors when it is higher/);
            assert.match(
                explanation,
                /prior 168 hours include at least 126 hours of coverage and no observations of that link/,
            );
            assert.match(explanation, /One distant link does not establish ducting/);
            assert.equal(await page.getByRole("region", { name: "Warnings" }).count(), 0);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref: "Load more distant links", action: "press" }] });
            });
            assert.ok(result.ok, result.error?.message);
            const uncertain = observations
                .getByRole("article")
                .filter({ hasText: "Distant link · insufficient history" });
            await uncertain.getByRole("heading", { name: "West tower to East tower" }).waitFor();
            await uncertain.getByText("125 hours covered").waitFor();
            await uncertain.getByText("Local threshold: 100 km").waitFor();
            assert.equal(await observations.getByRole("article").count(), 2);
            await page.setViewportSize({ width: 320, height: 640 });
            await assertNoOverflow(page);
            current = {
                ...distant,
                checkedAt: "2026-11-21T15:05:00Z",
                recoveredAt: "2026-11-21T15:05:00Z",
            };
            await page.getByRole("button", { name: "Refresh findings" }).click();
            const expired = page.getByRole("region", { name: "Expired" });
            await expired.getByText("Distant link observation expired").waitFor();
            await expired.getByText("Latest 24-hour window with evidence").waitFor();
            await expired.getByText("2026-11-20 11:58:00").waitFor();
            await expired.getByText("2026-11-20 13:42:00").waitFor();
            assert.equal(await page.getByRole("region", { name: "Recovered" }).count(), 0);
            assert.equal(await fresh.count(), 0);
            assert.ok(await uncertain.isVisible());
            await expired.getByRole("link", { name: /Neighbor history/ }).press("Enter");
            await page.waitForURL(`${origin}/nodes/${distant.fromNodeId}`);
        },
        true,
    );
});

test("Network Health shows recurring night gaps, reported telemetry and uncertain UTC windows", async () => {
    await withShell(
        { viewport: { width: 1440, height: 900 } },
        async (page) => {
            const period = (day) => ({
                sunset: `2026-11-${day}T14:18:00Z`,
                sunrise: `2026-11-${day + 1}T05:52:00Z`,
                silentFrom: `2026-11-${day}T21:00:00Z`,
                returnedAt: `2026-11-${day + 1}T06:08:00Z`,
                forwardingHours: 2,
                advertHours: 1,
                reportingObservers: 3,
                batteryVoltage: null,
                supplyVoltage: null,
                uptimeResetAt: null,
            });
            const gap = {
                id: "recurring",
                nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
                name: "Hilltop",
                detectedAt: "2026-11-20T08:00:00Z",
                checkedAt: "2026-11-20T09:00:00Z",
                recoveredAt: null,
                affectedNights: 3,
                coveredNights: 6,
                minimumHopPrefixBytes: 2,
                coverageUnknown: false,
                solar: true,
                periods: [
                    period(19),
                    {
                        ...period(18),
                        batteryVoltage: 3.72,
                        supplyVoltage: 5,
                        uptimeResetAt: "2026-11-19T06:07:00Z",
                    },
                    period(17),
                ],
            };
            const uncertain = {
                ...gap,
                id: "unknown",
                nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
                name: null,
                coverageUnknown: true,
                solar: false,
                coveredNights: 1,
                affectedNights: 1,
                periods: [
                    {
                        ...period(17),
                        sunset: "2026-11-17T20:00:00Z",
                        sunrise: "2026-11-18T06:00:00Z",
                        reportingObservers: 1,
                    },
                ],
            };
            let current = gap;
            await page.route(`${origin}/graphql`, (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName !== "NightGapHealth") return route.fallback();
                const next = variables.after === "night-next";
                const nightGapFindings = {
                    edges: [{ node: next ? uncertain : current }],
                    pageInfo: { hasNextPage: !next, endCursor: next ? null : "night-next" },
                };
                return route.fulfill({ json: { data: { nightGapFindings } } });
            });
            await page.getByRole("link", { name: "Network Health" }).click();
            const warnings = page.getByRole("region", { name: "Warnings" });
            await warnings.getByText("Recurring overnight gaps").waitFor();
            await warnings.getByText("3 affected · 6 with sufficient coverage").waitFor();
            await warnings.getByText("Local sunset and sunrise shown in UTC").waitFor();
            const nights = warnings
                .getByRole("list", { name: /Overnight gaps for Hilltop/ })
                .getByRole("listitem");
            assert.equal(await nights.count(), 3);
            await nights.first().getByText("2026-11-17 21:00:00").waitFor();
            await nights.first().getByText("2026-11-18 06:08:00").waitFor();
            await nights
                .first()
                .getByText(/Forwarding hours: 2.*Verified advert hours: 1.*Reporting observers: 3/)
                .waitFor();
            assert.doesNotMatch(await nights.first().innerText(), /voltage|reset|charge/i);
            await nights.first().press("ArrowDown");
            assert.ok(await nights.nth(1).evaluate((node) => node === document.activeElement));
            for (const text of [
                "Battery voltage: 3.72 V",
                "Supply voltage: 5 V",
                "2026-11-19 06:07:00",
            ])
                await nights.nth(1).getByText(text, { exact: true }).waitFor();
            await page.keyboard.press("End");
            assert.ok(await nights.last().evaluate((node) => node === document.activeElement));
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref: "Load more overnight gaps", action: "press" }] });
            });
            assert.ok(result.ok, result.error?.message);
            const observation = page.getByRole("region", { name: "Observations" });
            await observation.getByText("Overnight activity unknown · coverage gap").waitFor();
            await observation.getByText("Fixed UTC windows · no solar comparison").waitFor();
            await observation.getByText(/Window start:.*Window end:/).waitFor();
            assert.doesNotMatch(await observation.innerText(), /sunset|sunrise|failure/i);
            await page.setViewportSize({ width: 320, height: 640 });
            await assertNoOverflow(page);
            current = {
                ...gap,
                checkedAt: "2026-11-27T09:05:00Z",
                recoveredAt: "2026-11-27T09:05:00Z",
                periods: [],
                affectedNights: 0,
                coveredNights: 7,
            };
            await page.getByRole("button", { name: "Refresh findings" }).click();
            const recovered = page.getByRole("region", { name: "Recovered" });
            await recovered.getByText("Overnight pattern ended").waitFor();
            assert.equal(await recovered.getByRole("list").count(), 0);
            assert.equal(await warnings.count(), 0);
            await recovered.getByRole("link", { name: /Node details/ }).press("Enter");
            await page.waitForURL(`${origin}/nodes/${gap.nodeId}`);
        },
        true,
    );
});

test("Network Health keeps one propagation observation as links update and the event ends", async () => {
    await withShell({ viewport: { width: 1440, height: 900 } }, async (page) => {
        const links = [1, 2, 3].map((i) => ({
            id: `link-${i}`,
            fromNodeId: `east-${i}`,
            toNodeId: `west-${i}`,
            fromName: `East ${i}`,
            toName: i === 3 ? null : `West ${i}`,
            firstObserved: `2026-11-20T1${i}:00:00Z`,
            lastObserved: `2026-11-20T1${i}:20:00Z`,
            distanceKm: 150 + i,
            receptions: 7 * i,
            activeHours: 1,
            evidence: "ADVERT_FIRST_HOP",
            priorCoveredHours: 125 + i,
            historyUnknown: false,
        }));
        const event = {
            id: "cluster",
            fromArea: "Eastern hills",
            toArea: "Western coast",
            detectedAt: "2026-11-20T13:30:00Z",
            checkedAt: "2026-11-20T13:30:00Z",
            recoveredAt: null,
            firstObserved: links[0].firstObserved,
            lastObserved: links[2].lastObserved,
            coverageChanged: false,
            positionsChanged: false,
            links,
        };
        const update = {
            ...event,
            checkedAt: "2026-11-20T14:00:00Z",
            lastObserved: "2026-11-20T13:50:00Z",
            coverageChanged: true,
            positionsChanged: true,
            links: [
                ...links,
                {
                    ...links[0],
                    id: "extra",
                    fromName: "East 4",
                    fromNodeId: "east-4",
                    activeHours: 3,
                    receptions: 32,
                    priorCoveredHours: 12,
                    historyUnknown: true,
                    lastObserved: "2026-11-20T13:50:00Z",
                },
            ],
        };
        let current = update;
        await page.route(`${origin}/graphql`, (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName !== "PropagationHealth") return route.fallback();
            const next = variables.after === "next-event";
            const propagationFindings = {
                edges: [{ node: next ? current : event }],
                pageInfo: { hasNextPage: !next, endCursor: next ? null : "next-event" },
            };
            return route.fulfill({ json: { data: { propagationFindings } } });
        });
        await page.getByRole("link", { name: "Network Health" }).click();
        const observations = page.getByRole("region", { name: "Observations" });
        const report = observations.getByRole("article");
        await report.getByRole("heading", { name: "Possible propagation event" }).waitFor();
        await report.getByText("Eastern hills and Western coast").waitFor();
        const rules = await page.getByText(/At least 3 distinct physical links/).innerText();
        assert.match(rules, /known prior history.*within 3 hours/);
        assert.match(rules, /within 50 km.*same reference link/);
        assert.match(rules, /does not confirm tropospheric ducting/);
        const rows = report
            .getByRole("list", { name: "Participating links" })
            .getByRole("listitem");
        assert.equal(await rows.count(), 3);
        await rows.first().getByRole("heading", { name: "East 1 to West 1" }).waitFor();
        for (const [index, link] of links.entries()) {
            const row = rows.nth(index);
            await row.getByText("Latest 24-hour window with evidence").waitFor();
            await row.getByText(`Receptions: ${link.receptions}`, { exact: true }).waitFor();
            await row.getByText(`Active hours: ${link.activeHours}`, { exact: true }).waitFor();
        }
        await rows.last().getByRole("heading", { name: "East 3 to west-3" }).waitFor();
        for (const text of [
            "151 km · Advert to first hop",
            "126 hours covered",
            "Not seen during covered hours",
            "2026-11-20 11:00:00",
            "2026-11-20 11:20:00",
        ])
            await rows.first().getByText(text, { exact: true }).waitFor();
        assert.doesNotMatch(await report.innerText(), /coverage changed|positions changed/i);
        assert.equal(await page.getByRole("region", { name: "Warnings" }).count(), 0);
        await page.getByRole("button", { name: "Load more propagation events" }).press("Enter");
        await report.getByText(/Observer coverage changed/).waitFor();
        await report.getByText(/Reported positions changed/).waitFor();
        assert.equal(await report.count(), 1);
        assert.equal(await rows.count(), 4);
        await rows.last().getByText("Receptions: 32").waitFor();
        await rows.last().getByText("Active hours: 3").waitFor();
        await rows.last().getByText("Too little history to tell if this link is new").waitFor();
        await page.setViewportSize({ width: 320, height: 640 });
        await assertNoOverflow(page);
        current = {
            ...update,
            checkedAt: "2026-11-21T15:00:00Z",
            recoveredAt: "2026-11-21T14:00:00Z",
        };
        await page.getByRole("button", { name: "Refresh findings" }).click();
        const ended = page.getByRole("region", { name: "Ended" });
        await ended.getByText("2026-11-21 14:00:00").waitFor();
        assert.equal(await ended.getByRole("listitem").count(), 4);
        assert.equal(await report.count(), 0);
        assert.equal(await page.getByRole("region", { name: "Recovered" }).count(), 0);
    });
});

test("Network Health separates looping receptions from payloads and preserves resolved hop order", async () => {
    await withShell({ viewport: { width: 1440, height: 900 } }, async (page) => {
        const hill = { nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777", name: "Hilltop" };
        const ridge = { nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778", name: "Ridge" };
        const unnamed = { nodeId: "706d69b6-fba0-4d4a-8d55-f92bac784779", name: null };
        const loop = {
            ...hill,
            id: "recurring",
            detectedAt: "2026-11-20T14:00:00Z",
            checkedAt: "2026-11-20T14:05:00Z",
            recoveredAt: null,
            from: "2026-11-20T12:00:00Z",
            to: "2026-11-20T14:00:00Z",
            affectedReceptions: 12,
            eligibleReceptions: 80,
            distinctPayloads: 3,
            minimumHopPrefixBytes: 2,
            coverageUnknown: false,
            examples: [
                { observedAt: "2026-11-20T12:40:00Z", hops: [hill, ridge, hill, unnamed, hill] },
                { observedAt: "2026-11-20T13:40:00Z", hops: [hill, unnamed, hill] },
            ],
        };
        const uncertain = {
            ...loop,
            ...ridge,
            id: "uncertain",
            coverageUnknown: true,
            eligibleReceptions: 0,
            affectedReceptions: 0,
            distinctPayloads: 0,
            examples: [],
        };
        let current = loop;
        await page.route(`${origin}/graphql`, (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName !== "RoutingLoopHealth") return route.fallback();
            const next = variables.after === "next-loop";
            const routingLoopFindings = {
                edges: [{ node: next ? uncertain : current }],
                pageInfo: { hasNextPage: !next, endCursor: next ? null : "next-loop" },
            };
            return route.fulfill({ json: { data: { routingLoopFindings } } });
        });
        await page.getByRole("link", { name: "Network Health" }).click();
        const warning = page.getByRole("region", { name: "Warnings" }).getByRole("article");
        await warning.getByText("Recurring routing loops").waitFor();
        for (const text of [
            "12 of 80 eligible (15%)",
            "3 or more",
            "2 bytes",
            "2026-11-20 12:40:00",
            "2026-11-20 13:40:00",
        ])
            await warning.getByText(text, { exact: true }).waitFor();
        await page
            .getByText(
                /matching prefix alone is not enough.*once per repeater.*one distinct payload/,
            )
            .waitFor();
        const sections = warning.getByRole("list", { name: /Ordered hops/ });
        assert.equal(await sections.count(), 2);
        for (const [index, hops] of [
            ["Hilltop", "Ridge", "Hilltop", unnamed.nodeId, "Hilltop"],
            ["Hilltop", unnamed.nodeId, "Hilltop"],
        ].entries()) {
            const items = sections.nth(index).getByRole("listitem");
            assert.equal(await items.count(), hops.length);
            const repeated = [];
            const other = [];
            for (const [position, name] of hops.entries()) {
                const label = items.nth(position).getByText(name, { exact: true });
                await label.waitFor();
                const weight = await label.evaluate((el) =>
                    Number(getComputedStyle(el).fontWeight),
                );
                (name === hill.name ? repeated : other).push(weight);
            }
            assert.ok(
                Math.min(...repeated) > Math.max(...other),
                `Every Hilltop hop should stand out from other hops in example ${index + 1}`,
            );
        }
        await page.getByRole("button", { name: "Load more routing loops" }).press("Enter");
        const observations = page.getByRole("region", { name: "Observations" });
        await observations.getByText("Routing loops unknown · coverage gap").waitFor();
        await observations.getByText("No eligible receptions").waitFor();
        assert.equal(await observations.getByRole("list").count(), 0);
        await page.setViewportSize({ width: 320, height: 640 });
        await assertNoOverflow(page);
        current = {
            ...loop,
            checkedAt: "2026-11-20T14:10:00Z",
            recoveredAt: "2026-11-20T14:10:00Z",
            distinctPayloads: 1,
            examples: loop.examples.slice(0, 1),
        };
        await page.getByRole("button", { name: "Refresh findings" }).click();
        const recovered = page.getByRole("region", { name: "Recovered" });
        await recovered.getByText("Routing loop pattern ended").waitFor();
        await recovered.getByText("1", { exact: true }).waitFor();
        assert.equal(await warning.count(), 0);
        assert.equal(await recovered.getByRole("list").count(), 1);
        await recovered.getByRole("link", { name: /Node details/ }).press("Enter");
        await page.waitForURL(`${origin}/nodes/${hill.nodeId}`);
    });
});

test("Network Health compares resolved shares without counting ineligible traffic and links to Path Quality", async () => {
    await withShell({ viewport: { width: 1440, height: 900 } }, async (page) => {
        const decline = {
            id: "decline",
            regionCode: "TST",
            prefixBytes: 2,
            minimumHopPrefixBytes: 2,
            baselineDays: 3,
            detectedAt: "2026-11-20T14:00:00Z",
            checkedAt: "2026-11-20T14:05:00Z",
            recoveredAt: null,
            from: "2026-11-20T12:00:00Z",
            to: "2026-11-20T14:00:00Z",
            baselineFrom: "2026-11-14T12:00:00Z",
            baselineTo: "2026-11-18T14:00:00Z",
            coverageUnknown: false,
            prefixes: ["BC03", "AA01", "AB02"],
            newCollisions: ["AA01"],
            current: {
                resolved: 40,
                ambiguous: 25,
                unknown: 10,
                unresolved: 5,
                pending: 150,
                rejected: 11,
                unsupported: 90,
                excluded: 200,
            },
            baseline: {
                resolved: 216,
                ambiguous: 10,
                unknown: 8,
                unresolved: 6,
                pending: 7,
                rejected: 4,
                unsupported: 1,
                excluded: 300,
            },
        };
        const uncertain = {
            ...decline,
            id: "gap",
            prefixBytes: 3,
            coverageUnknown: true,
            prefixes: [],
            newCollisions: [],
            current: { ...decline.current, resolved: 0, ambiguous: 0, unknown: 0, unresolved: 0 },
        };
        let current = decline;
        await page.route(`${origin}/graphql`, (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName !== "ResolutionDeclineHealth") return route.fallback();
            const next = variables.after === "next-width";
            const resolutionDeclineFindings = {
                edges: [{ node: next ? uncertain : current }],
                pageInfo: { hasNextPage: !next, endCursor: next ? null : "next-width" },
            };
            return route.fulfill({ json: { data: { resolutionDeclineFindings } } });
        });
        await page.getByRole("link", { name: "Network Health" }).click();
        const warning = page.getByRole("region", { name: "Warnings" }).getByRole("article");
        await warning.getByText("Hop resolution declined").waitFor();
        await warning.getByRole("heading", { name: "TST · 2 bytes" }).waitFor();
        for (const text of [
            "40 of 80 (50%)",
            "Observed hours",
            "216 of 240 (90%)",
            "Matching hours · 3 paired days",
            "2026-11-20 12:00:00",
            "2026-11-14 12:00:00",
            "2026-11-18 14:00:00",
            "Prefixes by increase",
            "BC03, AA01, AB02",
            "New collisions may explain the decline: AA01",
        ])
            await warning.getByText(text, { exact: true }).waitFor();
        await page
            .getByText(
                /20 percentage points.*2 completed hours.*3 paired days.*7 days.*30 eligible hops per hour/,
            )
            .waitFor();
        await page
            .getByText(
                /baseline spans the first to last matched day and includes only matching hours/,
            )
            .waitFor();
        const explanation = await page.getByText(/Ranked by increases in ambiguous/).innerText();
        assert.match(explanation, /ambiguous, unknown and unresolved hops, not total counts/);
        assert.match(explanation, /Older summaries lack prefixes for unknown and unresolved hops/);
        assert.match(
            explanation,
            /Only ambiguous prefixes with multiple candidate nodes can be new collisions/,
        );
        const table = warning.getByRole("table", { name: "Flood hop outcomes for TST · 2 bytes" });
        await table.getByRole("columnheader", { name: "Observed" }).waitFor();
        for (const [name, counts] of [
            [/^Resolved/, ["40", "216"]],
            [/^Ambiguous/, ["25", "10"]],
            [/^Unknown/, ["10", "8"]],
            [/^Unresolved/, ["5", "6"]],
            [/^Unassessed/, ["150", "7"]],
            [/^Rejected advert/, ["11", "4"]],
            [/^Unsupported/, ["90", "1"]],
            [/^Policy excluded/, ["200", "300"]],
        ])
            assert.deepEqual(
                await table.getByRole("row", { name }).getByRole("cell").allTextContents(),
                counts,
            );
        await page.getByRole("button", { name: "Load more resolution declines" }).press("Enter");
        const observation = page.getByRole("region", { name: "Observations" });
        await observation.getByText("Hop resolution unknown · coverage gap").waitFor();
        await observation.getByText("Observed hours").waitFor();
        await observation.getByText("None reported").waitFor();
        await observation.getByText("No eligible hops").waitFor();
        assert.equal(await observation.getByText(/New collisions/).count(), 0);
        await page.setViewportSize({ width: 320, height: 640 });
        await assertNoOverflow(page);
        current = {
            ...decline,
            checkedAt: "2026-11-20T14:10:00Z",
            recoveredAt: "2026-11-20T14:10:00Z",
            current: { ...decline.current, resolved: 72, ambiguous: 2, unknown: 4, unresolved: 2 },
            newCollisions: [],
        };
        await page.getByRole("button", { name: "Refresh findings" }).click();
        const recovered = page.getByRole("region", { name: "Recovered" });
        await recovered.getByText("Hop resolution recovered").waitFor();
        await recovered.getByText("Observed hours").waitFor();
        await recovered.getByText("72 of 80 (90%)").waitFor();
        assert.equal(await warning.count(), 0);
        await recovered.getByRole("link", { name: /Path Quality/ }).press("Enter");
        await page.waitForURL(`${origin}/analytics?view=quality`);
        await page.getByRole("tab", { name: "Path quality", selected: true }).waitFor();
        await page.getByRole("heading", { name: "Flood hop quality" }).waitFor();
    });
});

test("Network Health distinguishes lost routes, detours and fewer first hops from coverage gaps", async () => {
    await withShell({ viewport: { width: 1440, height: 900 } }, async (page) => {
        const lost = {
            id: "lost",
            fromNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784777",
            toNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784778",
            fromName: "East tower",
            toName: "West tower",
            bridgeNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784779",
            bridgeName: "Hilltop",
            minimumHopPrefixBytes: 2,
            detectedAt: "2026-11-20T14:00:00Z",
            checkedAt: "2026-11-20T14:05:00Z",
            recoveredAt: null,
            from: "2026-11-19T14:00:00Z",
            to: "2026-11-20T14:00:00Z",
            baselineFrom: "2026-11-12T14:00:00Z",
            baselineTo: "2026-11-19T14:00:00Z",
            coverageUnknown: false,
            baselineCoveredHours: 155,
            recentCoveredHours: 22,
            previousHops: 2,
            currentHops: null,
            previousAlternatives: 1,
            currentAlternatives: 0,
        };
        const detour = {
            ...lost,
            id: "reverse",
            fromNodeId: lost.toNodeId,
            toNodeId: lost.fromNodeId,
            fromName: lost.toName,
            toName: lost.fromName,
            currentHops: 4,
            previousAlternatives: 2,
            currentAlternatives: 1,
        };
        const fewer = {
            ...lost,
            id: "fewer",
            toNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784780",
            toName: null,
            bridgeNodeId: null,
            bridgeName: null,
            currentHops: 2,
            previousAlternatives: 2,
            currentAlternatives: 1,
        };
        const gap = {
            ...lost,
            id: "gap",
            toNodeId: "706d69b6-fba0-4d4a-8d55-f92bac784781",
            toName: "North",
            coverageUnknown: true,
            recentCoveredHours: 1,
            bridgeNodeId: null,
            bridgeName: null,
        };
        let current = lost;
        await page.route(`${origin}/graphql`, (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName !== "RouteChangeHealth") return route.fallback();
            const next = variables.after === "next-route";
            const routeChangeFindings = {
                edges: (next ? [gap] : [current, detour, fewer]).map((node) => ({ node })),
                pageInfo: { hasNextPage: !next, endCursor: next ? null : "next-route" },
            };
            return route.fulfill({ json: { data: { routeChangeFindings } } });
        });
        await page.getByRole("link", { name: "Network Health" }).click();
        const warnings = page.getByRole("region", { name: "Warnings" });
        const loss = warnings.getByRole("article").filter({ hasText: "No route observed" });
        await loss.getByRole("heading", { name: "East tower to West tower" }).waitFor();
        await page
            .getByText(
                /including the primary choice.*does not establish a physical network split.*simulations/,
            )
            .waitFor();
        for (const text of [
            "Previous bridge: Hilltop",
            "Minimum hop prefix: 2 bytes",
            "Shortest route: 2 hops",
            "First-hop choices: 1",
            "155 of 168 hours covered",
            "2026-11-12 14:00:00",
            "No observed path",
            "First-hop choices: 0",
            "22 of 24 hours covered",
            "2026-11-20 14:05:00",
        ])
            await loss.getByText(text, { exact: true }).waitFor();
        const reverse = warnings
            .getByRole("article")
            .filter({ hasText: "Longer detour · fewer first-hop choices" });
        await reverse.getByRole("heading", { name: "West tower to East tower" }).waitFor();
        await reverse.getByText("Shortest route: 4 hops").waitFor();
        const remaining = warnings.getByRole("article").filter({ hasText: fewer.toNodeId });
        await remaining.getByText("Fewer first-hop choices", { exact: true }).waitFor();
        assert.equal(await remaining.getByText("Shortest route: 2 hops").count(), 2);
        assert.equal(await remaining.getByRole("link").count(), 0);
        await page.getByRole("button", { name: "Load more route changes" }).press("Enter");
        const observation = page.getByRole("region", { name: "Observations" });
        await observation.getByText("Route unknown · coverage gap").waitFor();
        assert.equal(await observation.getByText("No route observed").count(), 0);
        await page.setViewportSize({ width: 320, height: 640 });
        await assertNoOverflow(page);
        current = {
            ...lost,
            checkedAt: "2026-11-20T15:10:00Z",
            recoveredAt: "2026-11-20T15:10:00Z",
            from: "2026-11-19T15:00:00Z",
            to: "2026-11-20T15:00:00Z",
            currentHops: 2,
            currentAlternatives: 1,
        };
        await page.getByRole("button", { name: "Refresh findings" }).click();
        const recovered = page.getByRole("region", { name: "Recovered" });
        await recovered.getByText("Route change ended").waitFor();
        assert.match(
            await recovered.innerText(),
            /Baseline week.*2026-11-12 14:00:00 to 2026-11-19 14:00:00.*Observed day.*2026-11-19 15:00:00 to 2026-11-20 15:00:00/s,
        );
        assert.equal(await loss.count(), 0);
        assert.ok(await reverse.isVisible());
        await recovered.getByRole("link", { name: /Simulated bridge removal/ }).press("Enter");
        await page.waitForURL(`${origin}/nodes/${lost.bridgeNodeId}`);
    });
});

test("Analytics keeps excluded floods visible and separates filtered ambiguity from catalogue collisions", async () => {
    const observerId = "706d69b6-fba0-4d4a-8d55-f92bac784777";
    const saved = "60ef744b-47b6-4e16-a4cf-dca35bb75df1";
    const current = "984ae81a-ed3d-4c33-aa01-2f9e6142cbed";
    const both = "22773009-2e47-4e15-95bb-f57d79725dff";
    const windows = [];
    await withShell(
        { viewport: { width: 320, height: 600 } },
        async (page) => {
            await page.goto(`${origin}/analytics?view=quality`);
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

test("Mesh keeps the report visible while a region change is loading", async () => {
    await withShell({}, async (page) => {
        const release = Promise.withResolvers();
        await page.route("**/graphql", async (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName === "PacketFilterOptions") {
                const pageInfo = { hasNextPage: false };
                const regions = { edges: [{ node: { code: "KUN" } }], pageInfo };
                const observers = { edges: [], pageInfo };
                return route.fulfill({ json: { data: { regions, observers } } });
            }
            if (operationName !== "TrafficOverview") return route.fallback();
            const data = emptyTraffic(operationName, variables);
            const filtered = variables.filter.regionCodes?.includes("KUN");
            data.meshTrafficSummary.receptionCount = filtered ? 13 : 42;
            if (filtered) await release.promise;
            await route.fulfill({ json: { data } });
        });
        await page.goto(`${origin}/analytics`);
        const total = page.locator(".mesh-summary strong").first();
        await total.waitFor();
        assert.equal(await total.innerText(), "42");
        const link = page.getByRole("link", { name: "View receptions" });
        const previous = await link.getAttribute("href");
        const panel = page.getByRole("tabpanel", { name: "Mesh" });
        const details = panel.getByRole("button", { name: "Traffic, signal and path details" });
        await details.click();
        await page.getByRole("combobox", { name: /Receiving region/ }).click();
        await page.getByRole("option", { name: "KUN" }).click();
        try {
            await panel.and(page.locator('[aria-busy="true"]')).waitFor();
            assert.ok(
                await total.isVisible(),
                "Mesh totals vanished before the new region arrived",
            );
            assert.equal(await link.getAttribute("href"), previous);
        } finally {
            release.resolve();
        }
        await total.filter({ hasText: /^13$/ }).waitFor();
        assert.match(await link.getAttribute("href"), /KUN/);
        assert.equal(await details.getAttribute("aria-expanded"), "true");
    });
});

test("Mesh lists all flood hops vertically and places Packet size under Scope", async () => {
    await withShell({ viewport: { width: 320, height: 640 } }, async (page) => {
        const counts = [
            1465, 2248, 1943, 2406, 2480, 2228, 1745, 1207, 944, 525, 306, 67, 23, 9, 3,
        ];
        await page.route("**/graphql", async (route) => {
            const { operationName, variables } = route.request().postDataJSON();
            if (!["TrafficOverview", "TrafficDistributions"].includes(operationName))
                return route.fallback();
            const data = emptyTraffic(operationName, variables);
            if (data.meshTrafficSummary) {
                data.meshTrafficSummary.receptionCount = counts.reduce((sum, n) => sum + n, 0);
            } else {
                data.meshTrafficDistributions.routing.pathCounts = counts.map((count, i) => ({
                    kind: "FLOOD_HISTORY",
                    length: i + 1,
                    widthBytes: 2,
                    count,
                }));
            }
            return route.fulfill({ json: { data } });
        });
        await page.goto(`${origin}/analytics`);
        const list = page.getByRole("toolbar", { name: "Receptions by flood hop count" });
        await list.waitFor();
        const rows = list.getByRole("button");
        assert.equal(await rows.count(), counts.length);
        const scope = page.getByRole("region", { name: "Scope", exact: true });
        const size = page.getByRole("region", { name: "Packet size in bytes" });
        for (const width of [320, 1440]) {
            await page.setViewportSize({ width, height: 800 });
            const upper = await scope.boundingBox();
            const lower = await size.boundingBox();
            assert.equal(lower.x, upper.x);
            assert.ok(lower.y >= upper.y + upper.height);
            assert.ok(
                await list.evaluate(
                    (node) =>
                        node.scrollWidth <= node.clientWidth &&
                        node.scrollHeight <= node.clientHeight,
                ),
                `Flood hops requires scrolling at ${width}px`,
            );
            const bounds = await rows.evaluateAll((items) =>
                items.map((item) => item.getBoundingClientRect().toJSON()),
            );
            assert.ok(
                bounds.every((box, i) => box.height > 0 && (!i || box.top >= bounds[i - 1].bottom)),
            );
        }
        await rows.first().press("ArrowDown");
        assert.ok(await rows.nth(1).evaluate((row) => row === document.activeElement));
    });
});

test("Mesh compares both series at the same interval and keeps its period through tab history", async () => {
    await withShell(
        { viewport: { width: 390, height: 844 }, hasTouch: true },
        async (page) => {
            await page.route("**/graphql", async (route) => {
                const { operationName, variables } = route.request().postDataJSON();
                if (operationName === "TrafficDistributions") {
                    const data = emptyTraffic(operationName, variables);
                    data.meshTrafficDistributions.routing.pathCounts = [
                        { kind: "FLOOD_HISTORY", length: 1, widthBytes: 1, count: 3 },
                        { kind: "FLOOD_HISTORY", length: 1, widthBytes: 2, count: 5 },
                        { kind: "FLOOD_HISTORY", length: 2, widthBytes: 2, count: 9 },
                    ];
                    data.meshTrafficDistributions.frameSizeBytes = {
                        sampleCount: 9,
                        buckets: [
                            { lowerInclusive: null, upperExclusive: 32, count: 0 },
                            { lowerInclusive: 32, upperExclusive: 64, count: 7 },
                            { lowerInclusive: 64, upperExclusive: null, count: 2 },
                        ],
                    };
                    return route.fulfill({ json: { data } });
                }
                if (operationName !== "TrafficOverview") return route.fallback();
                const data = emptyTraffic(operationName, variables);
                const { meshTrafficSummary: summary, meshTrafficTrend: trend } = data;
                Object.assign(summary, {
                    receptionCount: 17,
                    wirePacketCount: 9,
                    sharedPayloadCount: 6,
                    activeObserverCount: 4,
                    activeRegionCount: 1,
                    packetTypeCounts: [{ packetType: "ADVERT", count: 17 }],
                });
                const week = Date.parse(trend.to) - Date.parse(trend.from) === 7 * 86400000;
                trend.intervalSeconds = week ? 7200 : 900;
                const at = (index) =>
                    new Date(
                        Date.parse(trend.from) + index * trend.intervalSeconds * 1000,
                    ).toISOString();
                trend.buckets = Array.from({ length: week ? 84 : 96 }, (_, i) => ({
                    from: at(i),
                    to: at(i + 1),
                    receptionCount: [12, 3][i] ?? (i === 48 ? 2 : 0),
                    wirePacketCount: [8, 3][i] ?? (i === 48 ? 1 : 0),
                    sharedPayloadCount: [6, 2][i] ?? (i === 48 ? 1 : 0),
                    rssi: summary.rssi,
                    snr: summary.snr,
                }));
                await route.fulfill({ json: { data } });
            });
            await page.goto(`${origin}/analytics`);
            await assertSection(page, "Analytics");
            await page.getByRole("radio", { name: "7d", checked: true }).waitFor();
            assert.deepEqual(await page.locator(".mesh-summary strong").allTextContents(), [
                "17",
                "9",
                "6",
                "4",
            ]);
            const size = page.getByRole("region", { name: "Packet size in bytes" });
            const hops = page.getByRole("region", { name: "Flood hops" });
            assert.deepEqual(await hops.locator(".mesh-count").allTextContents(), ["8", "9"]);
            assert.deepEqual(await size.locator(".mesh-bar > span").allTextContents(), [
                "0",
                "7",
                "2",
            ]);
            assert.equal(await size.getByText("Bin counts").count(), 0);
            for (const [region, detail] of [
                [hops, "2 hops · 9"],
                [size, "32 to < 64 bytes · 7"],
            ]) {
                const bar = region.getByRole("button", { name: detail });
                await bar.hover();
                await page.getByRole("tooltip").filter({ hasText: detail }).waitFor();
                await page.mouse.move(1, 1);
                await page.getByRole("tooltip").waitFor({ state: "hidden" });
            }
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({
                    steps: [{ ref: "Traffic period", action: "setValue", args: ["24h"] }],
                });
            });
            assert.equal(result.ok, true, result.error?.message);
            await page.getByRole("radio", { name: "24h", checked: true }).waitFor();
            await page.getByText("/ 15 min", { exact: true }).waitFor();
            const chart = page.getByRole("slider", { name: /receptions and payloads/i });
            const plot = page.locator('.mesh-chart [data-slot="slider-control"]');
            const box = await plot.boundingBox();
            await plot.tap({ position: { x: (box.width * 48.5) / 96, y: box.height / 2 } });
            assert.match(await chart.getAttribute("aria-valuetext"), /Receptions: 2, Payloads: 1/);
            await chart.press("Home");
            assert.match(await chart.getAttribute("aria-valuetext"), /Receptions: 12, Payloads: 6/);
            await chart.press("ArrowRight");
            assert.match(await chart.getAttribute("aria-valuetext"), /Receptions: 3, Payloads: 2/);
            await assertNoOverflow(page);
            await page.getByRole("tab", { name: "Path quality" }).click();
            await page.waitForURL(`${origin}/analytics?view=quality`);
            await page.goBack();
            await assertSection(page, "Analytics");
            await page.getByRole("radio", { name: "24h", checked: true }).waitFor();
        },
        true,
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
            const data = emptyTraffic(operationName, variables);
            if (fail && operationName === "TrafficDistributions")
                data.meshTrafficDistributions = null;
            return route.fulfill({ json: { data } });
        });
        await page.goto(`${origin}/analytics?view=quality`);
        await page.getByRole("heading", { name: "Flood hop quality" }).waitFor();
        await page.getByText("No flood hops observed for this selection.").waitFor();
        await page.getByText("No current catalogue collisions.").waitFor();
        assert.deepEqual(reads, []);
        const quality = page.getByRole("tab", { name: "Path quality" });
        const traffic = page.getByRole("tab", { name: "Mesh" });
        await quality.press("Home");
        await page.keyboard.press("Enter");
        await page.getByRole("alert").getByText("Couldn’t load mesh traffic").waitFor();
        const empty = page.getByText("No stored receptions match this selection.");
        assert.equal(await empty.count(), 0);
        fail = false;
        await page.getByRole("button", { name: "Try again" }).click();
        await empty.waitFor();
        await page.getByText(/History coverage is unknown/).waitFor();
        await page.getByRole("radio", { name: "30d" }).click();
        await page.getByRole("button", { name: "More filters" }).click();
        for (const [label, value] of [
            [/Receiving region/, "KUN"],
            [/Observer/, "Hilltop"],
            [/Packet type/, "Group text"],
        ]) {
            await page.getByRole("combobox", { name: label }).press("Enter");
            await page.getByRole("option", { name: value, exact: true }).click();
            await page.locator('.mesh-traffic[aria-busy="true"]').waitFor({ state: "hidden" });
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
        await page.getByRole("heading", { name: "Flood hop quality" }).waitFor();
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
        const more = page.getByRole("button", { name: "More", exact: true });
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
                .getByRole("menuitem", { name: "Network Health", exact: true })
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
        await page.getByRole("tab", { name: "Mesh" }).click();
        await menu.waitFor({ state: "hidden" });
    });
});

test("small and enlarged-text layouts scroll content clear of the bottom navigation", async () => {
    for (const width of [320, 768, 1024]) {
        await withShell({ viewport: { width, height: 600 } }, async (page) => {
            await assertNoOverflow(page);
            await page.goto(`${origin}/analytics`);
            await assertSection(page, "Analytics");
            await page.getByRole("tab", { name: "Path quality" }).click();
            await page.getByText("No current catalogue collisions.").waitFor();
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
