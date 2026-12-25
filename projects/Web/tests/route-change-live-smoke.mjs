import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, findingId] = process.argv.slice(2);
assert.ok(findingId, "Expected a directed route change finding ID");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "RouteChangeHealth"
            ) {
                window.routeRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.routeRead);
    const { data, errors } = await page.evaluate(() => window.routeRead);
    assert.equal(errors, undefined);
    const match = data.routeChangeFindings.edges.find(({ node }) => node.id === findingId);
    assert.ok(match, "Expected the requested route change on the first page");
    const { node } = match;
    assert.ok(!node.recoveredAt && !node.coverageUnknown);
    assert.notEqual(node.fromNodeId, node.toNodeId);
    assert.equal(Date.parse(node.to) - Date.parse(node.from), 86_400_000);
    assert.equal(Date.parse(node.baselineTo) - Date.parse(node.baselineFrom), 7 * 86_400_000);
    assert.ok(Date.parse(node.baselineTo) <= Date.parse(node.from));
    const report = page
        .getByRole("region", { name: "Warnings" })
        .locator(`article[id="route-${findingId}"]`);
    const source = node.fromName?.trim() || node.fromNodeId;
    const target = node.toName?.trim() || node.toNodeId;
    await report.getByRole("heading", { name: `${source} to ${target}`, exact: true }).waitFor();
    await page.getByText(/does not establish a physical network split.*simulations/).waitFor();
    if (node.currentHops === null) await report.getByText("No route observed").waitFor();
    else {
        assert.ok(
            node.currentHops > node.previousHops ||
                node.currentAlternatives < node.previousAlternatives,
        );
        if (node.currentHops > node.previousHops) await report.getByText("Longer detour").waitFor();
        if (node.currentAlternatives < node.previousAlternatives)
            await report.getByText(/fewer first-hop choices/i).waitFor();
    }
    for (const [label, hops, choices, covered, total, from, to] of [
        [
            "Baseline week",
            node.previousHops,
            node.previousAlternatives,
            node.baselineCoveredHours,
            168,
            node.baselineFrom,
            node.baselineTo,
        ],
        [
            "Observed day",
            node.currentHops,
            node.currentAlternatives,
            node.recentCoveredHours,
            24,
            node.from,
            node.to,
        ],
    ]) {
        const group = report.locator("dl > div").filter({ hasText: label });
        await group
            .getByText(
                hops === null
                    ? "No observed path"
                    : `Shortest route: ${hops} ${hops === 1 ? "hop" : "hops"}`,
                { exact: true },
            )
            .waitFor();
        await group.getByText(`First-hop choices: ${choices}`, { exact: true }).waitFor();
        await group.getByText(`${covered} of ${total} hours covered`, { exact: true }).waitFor();
        assert.equal(await group.locator("time").first().getAttribute("datetime"), from);
        assert.equal(await group.locator("time").last().getAttribute("datetime"), to);
    }
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    const simulation = report.getByRole("link", { name: /Simulated bridge removal/ });
    if (node.bridgeNodeId) {
        await report
            .getByText(`Previous bridge: ${node.bridgeName?.trim() || node.bridgeNodeId}`, {
                exact: true,
            })
            .waitFor();
        await simulation.click();
        await page.waitForURL(`${origin}/nodes/${node.bridgeNodeId}`);
    } else assert.equal(await simulation.count(), 0);
});
