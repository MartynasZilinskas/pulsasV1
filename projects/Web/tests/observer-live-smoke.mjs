import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, firstId] = process.argv.slice(2);
await checkLiveWeb(gateway, async (page, origin) => {
    // Capture the real variables and responses at fetch; Firefox BiDi omits POST bodies.
    await page.addInitScript(() => {
        const send = window.fetch;
        window.observerReads = {};
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string"
            ) {
                const { operationName, variables } = JSON.parse(args[1].body);
                if (["ObserverActivity", "ObserverOverlap"].includes(operationName)) {
                    window.observerReads[variables.observerId ?? "pair"] = {
                        variables,
                        result: await response.clone().json(),
                    };
                }
            }
            return response;
        };
    });
    await page.goto(`${origin}/analytics`);
    await page.getByRole("tab", { name: "Observers", exact: true }).click();
    const panel = page.getByRole("tabpanel", { name: "Observers" });
    async function select(name, value) {
        await panel.getByRole("combobox", { name }).click();
        await page.getByRole("option", { name: value, exact: true }).click();
    }
    await select("Observer A", "Station A");
    await page.waitForFunction((id) => window.observerReads[id], firstId);
    const {
        data: { observerActivitySummary: station },
    } = await page.evaluate((id) => window.observerReads[id].result, firstId);
    assert.equal(station.receptionCount, 5);
    assert.equal(station.sharedPayloadCount, 3);
    assert.equal(station.directHearings.receptionCount, 2);
    assert.equal(station.directHearings.advertiserCount, 1);
    await panel.getByRole("row", { name: "Unique payloads 3" }).waitFor();
    await panel.getByRole("row", { name: "Direct hearings 2" }).waitFor();
    await panel.getByText("8.5 dB", { exact: true }).waitFor();
    const payload = "SHARED_PAYLOAD";
    const wire = "WIRE_PACKET";
    async function check(change, mode, counts, days = 1, filter = {}, swapped = false) {
        await page.evaluate(() => {
            window.observerReads = {};
        });
        await change();
        await page.waitForFunction(() => Object.keys(window.observerReads).length === 3);
        const { pair, ...activity } = await page.evaluate(() => window.observerReads);
        const { observerAId, observerBId, from, to } = pair.variables;
        assert.equal(swapped ? observerBId : observerAId, firstId);
        assert.equal(Date.parse(to) - Date.parse(from), days * 86_400_000);
        assert.deepEqual(pair.variables.filter, filter);
        assert.equal(pair.variables.mode, mode);
        for (const observerId of [observerAId, observerBId]) {
            assert.deepEqual(activity[observerId].variables, { from, to, observerId, filter });
            assert.equal(activity[observerId].result.errors, undefined);
        }
        assert.equal(pair.result.errors, undefined);
        const overlap = pair.result.data.observerFloodOverlap;
        assert.equal(overlap.mode, mode);
        assert.deepEqual([overlap.onlyACount, overlap.bothCount, overlap.onlyBCount], counts);
        const union = counts.reduce((x, y) => x + y, 0);
        assert.equal(overlap.unionCount, union);
        assert.equal(overlap.overlapFraction, union ? counts[1] / union : null);
        const values = panel.getByRole("region", { name: "Flood overlap" }).locator("dd");
        await values.first().waitFor();
        const percent = union ? `${Math.round((counts[1] * 10000) / union) / 100}%` : "—";
        for (const [index, value] of [...counts, union, percent].entries()) {
            assert.equal(await values.nth(index).innerText(), String(value));
        }
    }
    await check(() => select("Observer B", "Station B"), wire, [2, 1, 1]);
    await panel.getByRole("row", { name: "Direct hearings 2 0" }).waitFor();
    await page.setViewportSize({ width: 320, height: 640 });
    await panel.getByRole("button", { name: /Bucket details · A/ }).click();
    await panel.getByRole("list", { name: "Arrivals by bucket" }).waitFor();
    assert.ok(await panel.evaluate((node) => node.scrollWidth <= node.clientWidth));
    await panel.getByRole("button", { name: /Bucket details · A/ }).click();
    await check(() => select("Flood comparison", "Shared flood payloads"), payload, [1, 2, 0]);
    await check(
        () => panel.getByRole("button", { name: "Swap observers" }).click(),
        payload,
        [0, 2, 1],
        1,
        {},
        true,
    );
    for (const days of [7, 30]) {
        await check(
            () => panel.getByRole("radio", { name: `${days}d` }).click(),
            payload,
            [0, 2, 1],
            days,
            {},
            true,
        );
    }
    await check(
        () => select("Receiving region", "TST"),
        payload,
        [0, 1, 2],
        30,
        { regionCodes: ["TST"] },
        true,
    );
    await check(
        () => select("Packet type", "Advert"),
        payload,
        [0, 1, 1],
        30,
        { regionCodes: ["TST"], packetTypes: ["ADVERT"] },
        true,
    );
    await check(
        () => select("Receiving region", "ALT"),
        payload,
        [0, 0, 0],
        30,
        { regionCodes: ["ALT"], packetTypes: ["ADVERT"] },
        true,
    );
    await panel.getByText(/No matching floods at either observer/).waitFor();
});
