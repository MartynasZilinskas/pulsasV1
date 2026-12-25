import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, observerId] = process.argv.slice(2);
assert.ok(observerId, "Expected the observer ID with a reception drop");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/network-health`);
    const warnings = page.getByRole("region", { name: "Warnings" });
    const drop = warnings.getByRole("article").filter({ hasText: "Sustained reception drop" });
    await drop.waitFor();
    assert.equal(await drop.count(), 1);
    const link = drop.getByRole("link", { name: /Packet history/ });
    const url = new URL(await link.getAttribute("href"), origin);
    assert.equal(url.pathname, "/packets");
    assert.deepEqual(JSON.parse(url.searchParams.get("observerIds")), [observerId]);
    assert.equal(
        Date.parse(url.searchParams.get("to")) - Date.parse(url.searchParams.get("from")),
        7_200_000,
    );
    const value = (label) =>
        drop
            .getByText(label, { exact: true })
            .evaluate((term) => term.nextElementSibling.textContent);
    assert.equal(await value("Receptions"), "0");
    assert.ok(Number(await value("Expected receptions")) > 0);
    assert.equal(await value("Noise floor"), "Unknown");
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});
