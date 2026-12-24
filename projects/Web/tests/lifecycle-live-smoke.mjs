import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/nodes`);
    const row = page.getByRole("row").filter({ hasText: "synthetic-1" });
    await row.getByText(/Pending deletion/).waitFor();
    const scheduled = '[data-lifecycle="PENDING_DELETION"] time';
    const due = "2026-02-14T12:00:00Z";
    assert.equal(await row.locator(scheduled).getAttribute("datetime"), due);
    await page.goto(`${origin}/nodes/${nodeId}`);
    const detail = page.locator('div[data-lifecycle="PENDING_DELETION"]');
    await detail.getByText("Pending deletion", { exact: true }).waitFor();
    assert.match(await detail.innerText(), /may still be online/);
    assert.equal(await detail.locator("time").last().getAttribute("datetime"), due);
});
