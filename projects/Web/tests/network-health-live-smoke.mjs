import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, observerId] = process.argv.slice(2);
assert.ok(observerId, "Expected a visible observer ID");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/network-health`);
    const main = page.getByRole("main");
    const reports = main.getByRole("article");
    await reports.first().waitFor();
    assert.equal(await reports.count(), 2);
    assert.doesNotMatch(await main.textContent(), /synthetic-observer-1/);
    const historyIds = [];
    for (const name of ["synthetic-observer-2", "synthetic-observer-3"]) {
        const report = reports.filter({ has: page.getByRole("heading", { name, exact: true }) });
        await report
            .getByText("The Worker observed an ingestion interruption", { exact: true })
            .waitFor();
        await report.getByText("Regions that lost this feed: TST", { exact: true }).waitFor();
        const link = report.getByRole("link", { name: `Packet history for ${name}` });
        const url = new URL(await link.getAttribute("href"), origin);
        assert.equal(url.pathname, "/packets");
        assert.equal(url.searchParams.get("packetMode"), "receptions");
        const ids = JSON.parse(url.searchParams.get("observerIds"));
        assert.equal(ids.length, 1);
        historyIds.push(ids[0]);
    }
    assert.equal(new Set(historyIds).size, 2);
    assert.ok(historyIds.includes(observerId));
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await main.evaluate((element) => element.scrollWidth <= element.clientWidth));
});
