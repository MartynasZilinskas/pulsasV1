import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, fromNodeId] = process.argv.slice(2);
assert.ok(fromNodeId, "Expected the source node ID of the lost link");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "LinkDeclineHealth"
            ) {
                window.linkRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.linkRead);
    const { data, errors } = await page.evaluate(() => window.linkRead);
    assert.equal(errors, undefined);
    const losses = data.linkDeclineFindings.edges.filter(
        ({ node }) => !node.recoveredAt && !node.coverageUnknown && node.lost,
    );
    assert.equal(losses.length, 1);
    const { node } = losses[0];
    assert.equal(node.fromNodeId, fromNodeId);
    assert.notEqual(node.toNodeId, fromNodeId);
    assert.equal(node.recentHours, 0);
    assert.ok(node.recentCoveredHours > 0 && node.recentCoveredHours <= 24);
    assert.ok(
        node.baselineHours > 0 &&
            node.baselineHours <= node.baselineCoveredHours &&
            node.baselineCoveredHours <= 168,
    );
    assert.equal(Date.parse(node.to) - Date.parse(node.from), 86_400_000);
    const warning = page
        .getByRole("region", { name: "Warnings" })
        .getByRole("article")
        .filter({ hasText: "Link lost · no activity observed" });
    await warning.waitFor();
    const source = node.fromName?.trim() || fromNodeId;
    const target = node.toName?.trim() || node.toNodeId;
    await warning.getByRole("heading", { name: `${source} to ${target}`, exact: true }).waitFor();
    const evidence = {
        DIRECT_ADVERT: "Direct advert to listener",
        ADVERT_FIRST_HOP: "Advert to first hop",
        CONSECUTIVE_HOPS: "Inferred adjacent hops",
    };
    await warning.getByText(evidence[node.evidence], { exact: true }).waitFor();
    const baseline = warning.locator("dl > div").filter({ hasText: "Baseline · 7 days" });
    const times = baseline.locator("time");
    assert.equal(await times.first().getAttribute("datetime"), node.baselineFrom);
    const end = Date.parse(await times.last().getAttribute("datetime"));
    assert.equal(end - Date.parse(node.baselineFrom), 168 * 3_600_000);
    assert.ok(end <= Date.parse(node.from));
    await warning.getByText(`0 of ${node.recentCoveredHours} covered hours active`).waitFor();
    await warning
        .getByText(`${node.baselineHours} of ${node.baselineCoveredHours} covered hours active`)
        .waitFor();
    const observed = warning.locator("dl > div").filter({ hasText: "Last observed" });
    assert.equal(await observed.locator("time").getAttribute("datetime"), node.lastObserved);
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await warning.getByRole("link", { name: /Neighbor history/ }).click();
    await page.waitForURL(`${origin}/nodes/${fromNodeId}`);
    await page.getByRole("region", { name: "Neighbors", exact: true }).waitFor();
});
