import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
assert.ok(nodeId, "Expected the inactive repeater ID");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "RepeaterActivityHealth"
            ) {
                window.activityRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.activityRead);
    const { data, errors } = await page.evaluate(() => window.activityRead);
    assert.equal(errors, undefined);
    const match = data.repeaterActivityFindings.edges.find(
        ({ node }) => node.nodeId === nodeId && !node.recoveredAt,
    );
    assert.ok(match, "Expected an open finding for the inactive repeater");
    const { node } = match;
    assert.equal(node.coverageUnknown, false);
    assert.ok(node.reportingObservers > 0 && node.reportingObservers <= node.usualObservers);
    assert.ok(Number(node.limitSeconds) > 0);
    const cutoff = Date.parse(node.checkedAt) - Number(node.limitSeconds) * 1000;
    assert.ok(Date.parse(node.lastAdvert) <= cutoff);
    if (node.lastForwarding) assert.ok(Date.parse(node.lastForwarding) <= cutoff);
    const warning = page
        .getByRole("region", { name: "Warnings" })
        .getByRole("article")
        .filter({ hasText: "Inactive repeater" });
    await warning.waitFor();
    assert.equal(await warning.count(), 1);
    assert.equal(
        await warning.getByRole("link", { name: /Node details/ }).getAttribute("href"),
        `/nodes/${nodeId}`,
    );
    for (const [label, instant] of [
        ["Last verified advert", node.lastAdvert],
        ["Last strongly attributed forwarding", node.lastForwarding],
    ]) {
        const evidence = warning
            .locator("dl > div")
            .filter({ has: page.getByText(label, { exact: true }) });
        if (instant) assert.equal(await evidence.locator("time").getAttribute("datetime"), instant);
        else await evidence.getByText("No evidence").waitFor();
    }
    await warning
        .getByText(`${node.reportingObservers} of ${node.usualObservers} usual observers reporting`)
        .waitFor();
    await warning.getByText(`Minimum hop prefix: ${node.minimumHopPrefixBytes} byte`).waitFor();
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});
