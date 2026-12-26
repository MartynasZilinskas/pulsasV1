import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
assert.match(nodeId, /^[0-9a-f-]{36}$/);
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/nodes/${nodeId}`);
    const neighbors = page.getByRole("region", { name: "Neighbors", exact: true });
    for (const period of ["24h", "7d", "30d"]) {
        await neighbors.getByRole("radio", { name: period }).click();
        const outgoing = neighbors.getByRole("list", { name: "Outgoing links" });
        const adjacent = outgoing
            .getByRole("listitem")
            .filter({ has: page.getByText("Inferred adjacent hops", { exact: true }) });
        await adjacent.waitFor();
        assert.equal(await outgoing.getByRole("listitem").count(), 3);
        assert.equal(await adjacent.locator('dt:text-is("Active hours") + dd').innerText(), "1");
        assert.equal(await adjacent.locator('dt:text-is("Active days") + dd').innerText(), "1");
        const terms = neighbors.locator("li dt");
        assert.equal(await terms.filter({ hasText: /^(Payloads|Observers)$/ }).count(), 0);
        assert.equal(await outgoing.getByText("Mean RSSI", { exact: true }).count(), 1);
        assert.equal(await neighbors.getByText("Reciprocal", { exact: true }).count(), 4);
        const bridge = page.getByRole("region", { name: "Bridge impact", exact: true });
        await bridge.getByText("Shortest-path betweenness", { exact: true }).waitFor();
        await bridge.getByText("Pairs losing all paths", { exact: true }).waitFor();
        await bridge.getByText("Pairs with only longer paths", { exact: true }).waitFor();
        assert.match(await bridge.innerText(), /Calculated/);
        await neighbors
            .getByRole("list", { name: "Incoming links" })
            .getByText("Direct advert to listener")
            .waitFor();
    }
    await page.goto(`${origin}/analytics?view=quality`);
    const table = page.getByRole("table", { name: "Hops by prefix width" });
    for (const period of ["24h", "7d", "30d"]) {
        await page
            .getByRole("group", { name: "Flood hop filters" })
            .getByRole("radio", { name: period })
            .click();
        await table.getByRole("row", { name: /^Resolved 0 4$/ }).waitFor();
        await table.getByRole("row", { name: /^Unresolved 0 1$/ }).waitFor();
        await table.getByRole("row", { name: /^Ambiguous 0 1$/ }).waitFor();
        await table.getByRole("row", { name: /^Policy excluded 1 0$/ }).waitFor();
    }
    await page.getByRole("combobox", { name: /Region/ }).click();
    await page.getByRole("option", { name: "TST" }).click();
    await table.getByRole("row", { name: /^Resolved 0 4$/ }).waitFor();
    for (const name of ["Observed ambiguity", "Possible catalogue collisions"]) {
        const group = page.getByRole("region", { name });
        assert.equal(await group.getByRole("link").count(), 2);
        await group.getByRole("link", { name: /East alternative/ }).waitFor();
    }
});
