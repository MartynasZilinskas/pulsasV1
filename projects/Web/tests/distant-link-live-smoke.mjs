import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, fromNodeId] = process.argv.slice(2);
assert.ok(fromNodeId, "Expected the source node ID of the new distant link");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "DistantLinkHealth"
            ) {
                window.distantRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.distantRead);
    const { data, errors } = await page.evaluate(() => window.distantRead);
    assert.equal(errors, undefined);
    const fresh = data.distantLinkFindings.edges.filter(
        ({ node }) => !node.recoveredAt && !node.historyUnknown,
    );
    assert.equal(fresh.length, 1);
    const { node } = fresh[0];
    assert.equal(node.fromNodeId, fromNodeId);
    assert.notEqual(node.toNodeId, fromNodeId);
    assert.ok(node.distanceKm >= node.thresholdKm && node.thresholdKm >= 100);
    assert.ok(node.priorCoveredHours >= 126 && node.priorCoveredHours <= 168);
    assert.ok(node.activeHours > 0 && Number(node.receptions) >= node.activeHours);
    assert.ok(node.fromLocationSource && node.toLocationSource);
    const observation = page
        .getByRole("region", { name: "Observations" })
        .getByRole("article")
        .filter({ hasText: "New distant link" });
    await observation.waitFor();
    const source = node.fromName?.trim() || fromNodeId;
    const target = node.toName?.trim() || node.toNodeId;
    await observation
        .getByRole("heading", { name: `${source} to ${target}`, exact: true })
        .waitFor();
    const km = await page.evaluate(
        ([distance, threshold]) =>
            [distance, threshold].map((value) =>
                value.toLocaleString(undefined, { maximumFractionDigits: 1 }),
            ),
        [node.distanceKm, node.thresholdKm],
    );
    for (const text of [
        `${km[0]} km`,
        `Local threshold: ${km[1]} km`,
        `From: ${node.fromLocationSource}`,
        `To: ${node.toLocationSource}`,
        `${node.priorCoveredHours} hours covered`,
    ]) {
        await observation.getByText(text, { exact: true }).waitFor();
    }
    const fact = (label) =>
        observation.locator("dl > div").filter({ has: page.getByText(label, { exact: true }) });
    assert.equal(
        await fact("First observed").locator("time").getAttribute("datetime"),
        node.firstObserved,
    );
    assert.equal(
        await fact("Last observed").locator("time").getAttribute("datetime"),
        node.lastObserved,
    );
    const windowCounts = fact("Latest 24-hour window with evidence");
    await windowCounts.getByText(`Receptions: ${node.receptions}`, { exact: true }).waitFor();
    await windowCounts.getByText(`Active hours: ${node.activeHours}`, { exact: true }).waitFor();
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await observation.getByRole("link", { name: /Neighbor history/ }).click();
    await page.waitForURL(`${origin}/nodes/${fromNodeId}`);
    await page.getByRole("region", { name: "Neighbors", exact: true }).waitFor();
});
