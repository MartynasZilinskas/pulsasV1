import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
assert.ok(nodeId, "Expected a repeater ID with recurring routing loops");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "RoutingLoopHealth"
            ) {
                window.loopRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.loopRead);
    const { data, errors } = await page.evaluate(() => window.loopRead);
    assert.equal(errors, undefined);
    const active = data.routingLoopFindings.edges.filter(
        ({ node }) => !node.recoveredAt && !node.coverageUnknown,
    );
    assert.equal(active.length, 1);
    const { node } = active[0];
    assert.equal(node.nodeId, nodeId);
    assert.equal(node.distinctPayloads, 3);
    const affected = Number(node.affectedReceptions);
    const eligible = Number(node.eligibleReceptions);
    assert.ok(affected >= 3 && affected <= eligible);
    assert.ok(node.examples.length > 0);
    const report = page
        .getByRole("region", { name: "Warnings" })
        .getByRole("article")
        .filter({ hasText: "Recurring routing loops" });
    await report.getByRole("heading", { name: node.name?.trim() || nodeId, exact: true }).waitFor();
    const share = await page.evaluate(
        (value) => value.toLocaleString(undefined, { style: "percent", maximumFractionDigits: 1 }),
        affected / eligible,
    );
    await report
        .getByText(`${node.affectedReceptions} of ${node.eligibleReceptions} eligible (${share})`, {
            exact: true,
        })
        .waitFor();
    await report.getByText("3 or more", { exact: true }).waitFor();
    const sections = report.getByRole("list", { name: /Ordered hops/ });
    assert.equal(await sections.count(), node.examples.length);
    for (const [index, example] of node.examples.entries()) {
        assert.ok(example.hops.filter((hop) => hop.nodeId === nodeId).length >= 2);
        const section = sections.nth(index);
        assert.equal(
            await section.locator("..").locator("time").getAttribute("datetime"),
            example.observedAt,
        );
        const labels = section.locator("bdi");
        assert.equal(await labels.count(), example.hops.length);
        for (const [position, hop] of example.hops.entries()) {
            assert.equal(await labels.nth(position).textContent(), hop.name?.trim() || hop.nodeId);
        }
    }
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await report.getByRole("link", { name: /Node details/ }).click();
    await page.waitForURL(`${origin}/nodes/${nodeId}`);
});
