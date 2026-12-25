// One combined Network Health paging scenario against an isolated task Vite instance:
//   PULSAS_WEB_TEST_PORT=5194 node --test tests/network-health-paging.browser.mjs
import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium, firefox } from "playwright";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
const engines = [
    [
        "Chromium",
        chromium,
        { executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium" },
    ],
    ["Firefox", firefox, { channel: "moz-firefox", executablePath: "/usr/bin/firefox" }],
];

function fixture() {
    const empty = { edges: [], pageInfo: { hasNextPage: false, endCursor: null } };
    const page = (nodes, cursor = null) => ({
        edges: nodes.map((node) => ({ node })),
        pageInfo: { hasNextPage: cursor !== null, endCursor: cursor },
    });
    const quality = {
        minimumHopPrefixBytes: 2,
        regions: [],
        observers: [],
        widths: [],
        collisions: [],
    };
    const respond = (data) =>
        new Response(JSON.stringify({ data }), {
            headers: { "Content-Type": "application/json" },
        });
    const reply = (field, nodes, cursor = null) => respond({ [field]: page(nodes, cursor) });
    const t = (time) => `2026-11-20T${time}:00Z`;
    const report = (id, observerName, checkedAt, recoveredAt = null, severity = "WARNING") => ({
        id,
        observerName,
        regionCodes: ["TST"],
        severity,
        detectedAt: t("13:00"),
        checkedAt,
        recoveredAt,
    });
    const reception = (id, observerName, checkedAt, insufficientEvidence = false) => ({
        id,
        observerName,
        checkedAt,
        from: t("12:00"),
        to: t("14:00"),
        insufficientEvidence,
    });
    const state = (window.__health = {
        counts: {},
        paged: [],
        refresh: {},
        retryReceptions: false,
        failReportsNext: true,
        refreshed: false,
        returning: false,
        held: null,
        release: null,
        resolved: 0,
    });
    const send = window.fetch;
    window.fetch = async (input, init) => {
        const url = new URL(input.url ?? input, location.href);
        if (url.pathname !== "/graphql") return send(input, init);
        const { operationName, variables } = JSON.parse(init.body);
        const after = variables.after ?? null;
        if (after === null) state.counts[operationName] = (state.counts[operationName] ?? 0) + 1;
        else state.paged.push(`${operationName}:${after}`);
        if (state.refreshed) (state.refresh[operationName] ??= []).push(after);
        switch (operationName) {
            case "NetworkHealth": {
                if (after === null) {
                    const nodes = state.returning
                        ? [report("fresh", "Fresh remount", t("16:00"))]
                        : [
                              report("recovering", "Alpha", t(state.refreshed ? "15:00" : "14:00")),
                              report("reopening", "Bravo", t("14:00"), t("14:00"), "OBSERVATION"),
                          ];
                    return reply(
                        "observerReportFindings",
                        nodes,
                        state.returning ? null : "reports-2",
                    );
                }
                if (after === "reports-2" && state.failReportsNext)
                    throw new Error("reports page unavailable");
                if (after === "reports-2")
                    return reply(
                        "observerReportFindings",
                        [
                            report("recovering", "Alpha", t("13:00"), t("13:00")),
                            report("reopening", "Bravo", t("15:00"), null, "OBSERVATION"),
                        ],
                        "reports-3",
                    );
                if (after !== "reports-3") throw new Error(`reports cursor ${after}`);
                state.held = after;
                await new Promise((resolve) => {
                    state.release = resolve;
                });
                state.resolved += 1;
                return reply("observerReportFindings", [
                    report("stale", "Stale paging result", t("16:05"), null, "OBSERVATION"),
                ]);
            }
            case "ObserverReceptionHealth":
                if (after === null) {
                    if (!state.retryReceptions) return new Response("Unavailable", { status: 503 });
                    return reply(
                        "observerReceptionFindings",
                        [reception("reception", "Summit", t(state.refreshed ? "15:05" : "14:05"))],
                        "receptions-2",
                    );
                }
                if (after !== "receptions-2") throw new Error(`receptions cursor ${after}`);
                return reply("observerReceptionFindings", [
                    reception("harbour", "Harbour", t("14:05"), true),
                ]);
            default: {
                const field = `${operationName[0].toLowerCase()}${operationName.slice(1).replace(/Health$/, "")}Findings`;
                return respond({ [field]: empty, meshPathQuality: quality });
            }
        }
    };
}

async function withPage(type, options, verify) {
    const browser = await type.launch(options);
    try {
        const page = await browser.newPage({
            viewport: { width: 1440, height: 900 },
            reducedMotion: "reduce",
            serviceWorkers: "block",
        });
        const errors = [];
        page.on("pageerror", (error) => errors.push(error.message));
        page.setDefaultTimeout(12000);
        await page.routeWebSocket("**/*", (socket) => socket.close());
        await page.route("**/*", (route) => {
            const url = new URL(route.request().url());
            if (url.origin !== origin) return route.abort();
            if (url.pathname === "/geography/areas.geojson") return route.fulfill({ status: 404 });
            if (/^\/(api|graphql)(\/|$)/.test(url.pathname)) return route.abort();
            return route.continue();
        });
        await page.addInitScript(fixture);
        assert.equal((await page.goto(`${origin}/network-health`)).status(), 200);
        await page.getByRole("heading", { name: "Network Health", level: 1 }).waitFor();
        await verify(page);
        assert.deepEqual(errors, []);
    } finally {
        await browser.close();
    }
}

for (const [engine, type, options] of engines) {
    test(`${engine}: Network Health paging stays isolated across checks, refresh and navigation`, async () => {
        await withPage(type, options, async (page) => {
            const health = () => page.evaluate(() => window.__health);
            const warnings = page.getByRole("region", { name: "Warnings" });
            const recovered = page.getByRole("region", { name: "Recovered" });
            const observations = page.getByRole("region", { name: "Observations" });
            const alert = (text) => page.getByRole("alert").filter({ hasText: text });

            await page.getByText("Could not load observer receptions").waitFor();
            assert.equal(await page.getByRole("heading", { name: /^Could not load / }).count(), 1);
            await warnings.getByText("Alpha", { exact: true }).waitFor();
            await recovered.getByText("Bravo", { exact: true }).waitFor();
            assert.equal(await page.getByText("No network health findings.").count(), 0);
            const reports = (await health()).counts.NetworkHealth;
            await page.evaluate(() => (window.__health.retryReceptions = true));
            await page.getByRole("button", { name: "Retry observer receptions" }).press("Enter");
            await warnings.getByText("Summit", { exact: true }).waitFor();
            assert.equal((await health()).counts.NetworkHealth, reports);

            await page.getByRole("button", { name: "Load more observer reports" }).click();
            await alert("Could not load more observer reports. Try again.").waitFor();
            await page.getByRole("button", { name: "Load more observer receptions" }).click();
            await observations.getByText("Harbour", { exact: true }).waitFor();
            assert.equal(await alert("Could not load more observer receptions").count(), 0);
            await page.evaluate(() => (window.__health.failReportsNext = false));
            await page.getByRole("button", { name: "Load more observer reports" }).click();
            await recovered.getByText("Alpha", { exact: true }).waitFor();
            assert.equal(await page.getByRole("alert").count(), 0);
            assert.equal(await warnings.getByText("Alpha", { exact: true }).count(), 0);
            assert.equal(await recovered.getByRole("article").count(), 2);
            assert.doesNotMatch(
                await recovered.getByRole("article").filter({ hasText: "Alpha" }).innerText(),
                /2026-11-20 14:00:00/,
            );
            assert.doesNotMatch(
                await recovered.getByRole("article").filter({ hasText: "Bravo" }).innerText(),
                /2026-11-20 15:00:00/,
            );
            assert.deepEqual((await health()).paged, [
                "NetworkHealth:reports-2",
                "ObserverReceptionHealth:receptions-2",
                "NetworkHealth:reports-2",
            ]);

            await page.evaluate(() => (window.__health.refreshed = true));
            await page.getByRole("button", { name: "Refresh findings" }).click();
            await page.waitForFunction(
                () => Object.values(window.__health.refresh).flat().length === 13,
            );
            await warnings.getByText("2026-11-20 15:05:00").waitFor();
            const refreshed = (await health()).refresh;
            assert.equal(Object.keys(refreshed).length, 11);
            assert.deepEqual(refreshed.NetworkHealth, [null, "reports-2"]);
            assert.deepEqual(refreshed.ObserverReceptionHealth, [null, "receptions-2"]);
            for (const [name, afters] of Object.entries(refreshed))
                if (name !== "NetworkHealth" && name !== "ObserverReceptionHealth")
                    assert.deepEqual(afters, [null], name);

            await page.getByRole("button", { name: "Load more observer reports" }).click();
            await page.waitForFunction(() => window.__health.held === "reports-3");
            await page.getByRole("link", { name: "Analytics", exact: true }).click();
            await page.getByRole("heading", { name: "Analytics", level: 1 }).waitFor();
            await page.evaluate(() => (window.__health.returning = true));
            await page.getByRole("link", { name: "Network Health", exact: true }).click();
            await page.getByText("Fresh remount", { exact: true }).waitFor();
            await page.evaluate(() => window.__health.release());
            await page.waitForFunction(() => window.__health.resolved === 1);
            await page.evaluate(
                () =>
                    new Promise((resolve) =>
                        requestAnimationFrame(() => requestAnimationFrame(resolve)),
                    ),
            );
            assert.equal(await page.getByText("Stale paging result", { exact: true }).count(), 0);
            assert.equal(await page.getByText("Fresh remount", { exact: true }).count(), 1);
        });
    });
}
