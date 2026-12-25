import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, eventId] = process.argv.slice(2);
assert.ok(eventId, "Expected a propagation event ID");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "PropagationHealth"
            ) {
                window.propagationRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.propagationRead);
    const { data, errors } = await page.evaluate(() => window.propagationRead);
    assert.equal(errors, undefined);
    const active = data.propagationFindings.edges.filter(({ node }) => !node.recoveredAt);
    assert.equal(active.length, 1);
    const { node } = active[0];
    assert.equal(node.id, eventId);
    const known = node.links.filter((link) => !link.historyUnknown);
    const physical = new Set(
        known.map((link) => [link.fromNodeId, link.toNodeId].sort().join(":")),
    );
    assert.ok(physical.size >= 3);
    const report = page
        .getByRole("region", { name: "Observations" })
        .getByRole("article")
        .filter({ hasText: "Possible propagation event" });
    await report.waitFor();
    await report.getByText(`${node.fromArea} and ${node.toArea}`, { exact: true }).waitFor();
    await page.getByText(/does not confirm tropospheric ducting/).waitFor();
    assert.equal(
        await report.getByText(/Observer coverage changed/).isVisible(),
        node.coverageChanged,
    );
    assert.equal(
        await report.getByText(/Reported positions changed/).isVisible(),
        node.positionsChanged,
    );
    const checkTimes = async (scope, item) => {
        for (const [label, value] of [
            ["First observed", item.firstObserved],
            ["Last observed", item.lastObserved],
        ]) {
            const time = scope
                .locator(":scope > dl > div")
                .filter({ hasText: label })
                .locator("time");
            assert.equal(await time.getAttribute("datetime"), value);
        }
    };
    await checkTimes(report, node);
    const rows = report.getByRole("list", { name: "Participating links" }).getByRole("listitem");
    assert.equal(await rows.count(), node.links.length);
    for (const [index, link] of node.links.entries()) {
        const row = rows.nth(index);
        const source = link.fromName?.trim() || link.fromNodeId;
        const target = link.toName?.trim() || link.toNodeId;
        await row.getByRole("heading", { name: `${source} to ${target}`, exact: true }).waitFor();
        await checkTimes(row, link);
        assert.ok(link.activeHours > 0 && link.activeHours <= 24);
        assert.ok(Number(link.receptions) >= link.activeHours);
        const activity = row
            .locator("dl > div")
            .filter({ hasText: "Latest 24-hour window with evidence" });
        await activity.getByText(`Receptions: ${link.receptions}`, { exact: true }).waitFor();
        await activity.getByText(`Active hours: ${link.activeHours}`, { exact: true }).waitFor();
        await row.getByText(`${link.priorCoveredHours} hours covered`, { exact: true }).waitFor();
        await row
            .getByText(
                link.historyUnknown
                    ? "Too little history to tell if this link is new"
                    : "Not seen during covered hours",
            )
            .waitFor();
    }
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});
