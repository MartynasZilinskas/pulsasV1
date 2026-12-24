import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
assert.match(nodeId, /^[0-9a-f-]{36}$/);
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/nodes/${nodeId}`);
    const section = page.getByRole("region", { name: "Repeater traffic" });
    const network = section.locator('dl[aria-label="Network"]');
    for (const period of ["24h", "7d", "30d"]) {
        await section.getByRole("radio", { name: period }).click();
        await network.getByText("50%", { exact: true }).first().waitFor();
        assert.match(await network.innerText(), /1 of 2/);
    }
    await section.getByRole("link", { name: /Scope #lt · Non-advert payloads: 1/ }).click();
    const rows = page.locator("tr[data-reception-id]");
    await rows.first().waitFor();
    assert.equal(await rows.count(), 1);
    const params = new URL(page.url()).searchParams;
    assert.deepEqual(JSON.parse(params.get("forwarding")), {
        nodeId,
        kind: "NON_ADVERT",
        scopeKey: "#lt",
    });
    assert.equal(Date.parse(params.get("to")) - Date.parse(params.get("from")), 30 * 86400000);
    await rows.first().press("Enter");
    await page.locator("[data-overview-group]").waitFor();
    await page.goto(`${origin}/nodes/${nodeId}`);
    await section.getByRole("link", { name: /Region TST · Receptions: 2/ }).click();
    await rows.nth(1).waitFor();
    assert.equal(await rows.count(), 2);
    const window = new URL(page.url()).searchParams;
    await rows.first().click();
    const path = page.getByRole("region", { name: "Path", exact: true });
    await path.getByRole("button", { name: /Inspect hop 1: .*Resolved/i }).click();
    await page.getByRole("button", { name: "Evidence", exact: true }).click();
    await page.getByText("Assessment pick", { exact: true }).waitFor();
    await page.keyboard.press("Escape");
    assert.equal(
        new URL(page.url()).searchParams.get("reception"),
        await rows.first().getAttribute("data-reception-id"),
    );
    const show = page.getByRole("button", { name: "Show filters" });
    if (await show.isVisible()) await show.click();
    await page.getByRole("button", { name: "Clear forwarding filter" }).click();
    await page.waitForURL((url) => !url.searchParams.has("forwarding"));
    const rest = new URL(page.url()).searchParams;
    for (const key of ["from", "to", "regionCodes"]) assert.equal(rest.get(key), window.get(key));
});
