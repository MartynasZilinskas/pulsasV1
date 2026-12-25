import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
assert.ok(nodeId, "Expected the repeater ID with a forwarding decline");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "ForwardingDeclineHealth"
            ) {
                window.declineRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.declineRead);
    const { data, errors } = await page.evaluate(() => window.declineRead);
    assert.equal(errors, undefined);
    const warnings = data.forwardingDeclineFindings.edges.filter(
        ({ node }) => !node.recoveredAt && !node.insufficientEvidence,
    );
    assert.equal(warnings.length, 1);
    const { node } = warnings[0];
    assert.equal(node.nodeId, nodeId);
    assert.equal(Date.parse(node.to) - Date.parse(node.from), 7_200_000);
    assert.ok(Date.parse(node.to) <= Date.parse(node.checkedAt));
    assert.ok(node.reportingObservers > 0 && node.reportingObservers <= node.usualObservers);
    assert.ok(node.baselineDays >= 3 && node.baselineDays <= 7);
    assert.ok(
        Number(node.expectedForwarded) >= 10 &&
            Number(node.forwarded) <= Number(node.expectedForwarded) * 0.25,
    );
    assert.ok(Number(node.regionalTraffic) >= Number(node.expectedRegionalTraffic) * 0.5);
    const warning = page
        .getByRole("region", { name: "Warnings" })
        .getByRole("article")
        .filter({ hasText: "Forwarding declined despite a recent advert" });
    await warning.waitFor();
    await warning
        .getByText(`${node.forwarded} actual · ${node.expectedForwarded} expected`, { exact: true })
        .first()
        .waitFor();
    await warning
        .getByText(`${node.regionalTraffic} actual · ${node.expectedRegionalTraffic} expected`, {
            exact: true,
        })
        .first()
        .waitFor();
    const period = warning.locator("dl > div").filter({ hasText: "Two completed hours" });
    const advert = warning.locator("dl > div").filter({ hasText: "Last verified advert" });
    assert.equal(await period.locator("time").first().getAttribute("datetime"), node.from);
    assert.equal(await period.locator("time").last().getAttribute("datetime"), node.to);
    assert.equal(await advert.locator("time").getAttribute("datetime"), node.lastAdvert);
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await warning.getByRole("link", { name: /Repeater traffic/ }).click();
    await page.waitForURL(`${origin}/nodes/${nodeId}`);
    await page.getByRole("region", { name: "Repeater traffic" }).waitFor();
});
