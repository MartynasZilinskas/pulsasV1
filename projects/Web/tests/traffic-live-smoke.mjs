import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, observerId] = process.argv.slice(2);
assert.match(observerId, /^[0-9a-f-]{36}$/);
await checkLiveWeb(gateway, async (page, origin) => {
    // Firefox BiDi does not expose POST bodies. Observe both engines at the same fetch boundary.
    await page.addInitScript(() => {
        const send = window.fetch;
        window.trafficReads = {};
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string"
            ) {
                const { operationName, variables } = JSON.parse(args[1].body);
                if (
                    ["TrafficOverview", "TrafficDistributions", "PacketHistory"].includes(
                        operationName,
                    )
                ) {
                    window.trafficReads[operationName] = {
                        variables,
                        result: await response.clone().json(),
                    };
                }
            }
            return response;
        };
    });
    async function read(name) {
        await page.waitForFunction((key) => window.trafficReads[key], name);
        return page.evaluate((key) => window.trafficReads[key], name);
    }
    async function checkSelection(change, days, count, packets, filter) {
        await page.evaluate(() => {
            window.trafficReads = {};
        });
        await change();
        const { variables, result: totals } = await read("TrafficOverview");
        const { variables: other, result: mix } = await read("TrafficDistributions");
        assert.deepEqual(other, variables);
        assert.equal(Date.parse(variables.to) - Date.parse(variables.from), days * 86400000);
        if (filter) assert.deepEqual(variables.filter, filter);
        assert.equal(totals.errors, undefined);
        assert.equal(mix.errors, undefined);
        const { meshTrafficSummary: summary, meshTrafficTrend: trend } = totals.data;
        assert.equal(summary.receptionCount, count);
        assert.equal(summary.wirePacketCount, packets);
        assert.equal(summary.sharedPayloadCount, 1);
        assert.equal(summary.rssi.sampleCount, count);
        assert.equal(summary.snr.sampleCount, count);
        assert.equal(
            trend.buckets.reduce((sum, b) => sum + b.receptionCount, 0),
            count,
        );
        const { frameSizeBytes, routing } = mix.data.meshTrafficDistributions;
        assert.equal(frameSizeBytes.sampleCount, packets);
        for (const bucket of trend.buckets.slice(1)) {
            assert.equal(Date.parse(bucket.from) % (trend.intervalSeconds * 1000), 0);
        }
        assert.equal(
            routing.pathCounts.reduce((sum, p) => sum + p.count, 0),
            count,
        );
        const cards = traffic.locator(".mesh-summary strong");
        await traffic.and(page.locator('[aria-busy="true"]')).waitFor({ state: "hidden" });
        await cards.first().waitFor();
        assert.deepEqual(await cards.allTextContents(), [
            String(count),
            String(packets),
            "1",
            String(summary.activeObserverCount),
        ]);
        const details = traffic.getByRole("button", { name: "Traffic, signal and path details" });
        if ((await details.getAttribute("aria-expanded")) !== "true") await details.click();
        const totalsPanel = traffic.getByRole("region", { name: "Traffic and signal trends" });
        await totalsPanel.getByText("Receptions", { exact: true }).waitFor();
        const values = totalsPanel.locator(".traffic-trends dd strong");
        const expected = [String(count), String(packets), "1", "8.5 dB", "-75 dBm"];
        assert.equal(await values.count(), expected.length);
        for (const [index, value] of expected.entries()) {
            assert.equal(await values.nth(index).innerText(), value);
        }
        assert.equal(await totalsPanel.getByText(`n = ${count}`, { exact: true }).count(), 2);
        await traffic.getByText(/History coverage is unknown/).waitFor();
        return variables;
    }

    const traffic = page.getByRole("tabpanel", { name: "Mesh" });
    const period = (name) => page.getByRole("radio", { name, exact: true }).click();
    await checkSelection(() => page.goto(`${origin}/analytics`), 7, 4, 2);
    await checkSelection(() => period("24h"), 1, 3, 2);
    await traffic.getByText("0.13 / hour", { exact: true }).waitFor();
    for (const label of ["Custom", "Flood", "Unscoped"]) {
        await traffic.getByText(label, { exact: true }).first().waitFor();
    }
    const lengths = traffic.getByRole("button", { name: "Path lengths by kind and prefix width" });
    await lengths.click();
    await traffic.getByRole("row", { name: "Flood history 1 1 byte 2" }).waitFor();
    await traffic.getByRole("row", { name: "Flood history 1 2 bytes 1" }).waitFor();
    await lengths.click();
    await checkSelection(() => period("30d"), 30, 5, 2);
    await checkSelection(() => period("24h"), 1, 3, 2);
    async function select(label, value) {
        await page.getByRole("combobox", { name: label }).click();
        await page.getByRole("option", { name: value, exact: true }).click();
    }
    await checkSelection(() => select(/Region/i, "TST"), 1, 2, 1);
    await traffic.getByRole("button", { name: "Bucket details" }).click();
    const buckets = traffic.getByRole("list", { name: "Arrivals by bucket" });
    await buckets.waitFor();
    assert.equal(await buckets.getByText("8.5 dB · n = 1", { exact: true }).count(), 2);
    await traffic.getByRole("button", { name: "Bucket details" }).click();
    await page.getByRole("button", { name: "More filters" }).click();
    await checkSelection(() => select(/Observer/i, "Station A"), 1, 1, 1);
    const filter = { regionCodes: ["TST"], observerIds: [observerId], packetTypes: ["RAW_CUSTOM"] };
    const range = await checkSelection(() => select(/Packet type/i, "Raw custom"), 1, 1, 1, filter);
    await traffic.getByText("View receptions", { exact: true }).click();
    const list = await read("PacketHistory");
    const { arrivedFrom, arrivedTo, ...selected } = list.variables.filter;
    assert.deepEqual(selected, filter);
    assert.equal(Date.parse(arrivedFrom), Date.parse(range.from));
    assert.equal(Date.parse(arrivedTo), Date.parse(range.to));
    const rows = page.locator("tr[data-reception-id]");
    await rows.first().waitFor();
    assert.equal(await rows.count(), 1);
    const [{ node }] = list.result.data.meshPacketReceptions.edges;
    assert.equal(node.observer.id, observerId);
    assert.equal(node.region.code, "TST");
    assert.equal(node.packet.payload.type, 15);
    assert.equal(await rows.first().getAttribute("data-reception-id"), node.id);
});
