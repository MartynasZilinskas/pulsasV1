import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
await checkLiveWeb(gateway, async (page, origin) => {
    await page.goto(`${origin}/nodes/${nodeId}`);
    const telemetry = page.getByRole("region", { name: "Telemetry", exact: true });
    const latest = telemetry.getByRole("list", { name: "Latest readings" });
    async function select(name, value) {
        await telemetry.getByRole("combobox", { name }).click();
        await page.getByRole("option", { name: value, exact: true }).click();
    }
    const source = (value) => select("Telemetry source", value);
    const metric = (value) => select("History metric", value);
    const voltage = latest.getByRole("listitem").filter({ hasText: "Battery voltage" });
    await voltage.getByText("4 V", { exact: true }).waitFor();
    const at = await voltage.locator("time").getAttribute("datetime");
    assert.ok(Date.now() - Date.parse(at) > 5 * 3600000);
    await latest.getByText("-2.5 °C", { exact: true }).waitFor();
    await latest
        .getByRole("listitem")
        .filter({ hasText: "RSSI" })
        .getByText(/Received by Valley listener/)
        .waitFor();
    await source("Signed sensor advert");
    await voltage.getByText("3.84 V", { exact: true }).waitFor();
    const reporter = await voltage.getByRole("link").getAttribute("href");
    assert.match(reporter, /^\/nodes\/[0-9a-f-]{36}$/);
    assert.notEqual(reporter, `/nodes/${nodeId}`);
    await source("Observer status");
    await latest.getByText("0 °C", { exact: true }).waitFor();
    assert.equal(await voltage.locator("time").getAttribute("datetime"), at);
    await metric("Battery voltage");
    const history = telemetry.locator(".telemetry-history");
    for (const value of ["3.4 V", "3.833 V", "4.1 V"]) {
        await history.locator("dd").filter({ hasText: value }).waitFor();
    }
    await page.setViewportSize({ width: 360, height: 720 });
    await history.getByRole("button", { name: /Bucket details/ }).click();
    await history.getByText("No samples", { exact: true }).first().waitFor();
    assert.ok(await telemetry.evaluate((node) => node.scrollWidth <= node.clientWidth));
    await metric("Transmit airtime");
    for (const value of ["90 s", "1,500 s", "6 %"]) {
        await history.getByText(value, { exact: true }).waitFor();
    }
    await metric("Receive airtime");
    await history.getByText("Unavailable", { exact: true }).first().waitFor();
    for (const value of ["Device uptime", "Charging"]) {
        await metric(value);
        await history.locator("dd").last().waitFor();
        assert.equal(await history.locator("dd").last().innerText(), "1");
    }
    await metric("Supply voltage");
    await history.getByText("No samples in this period.").waitFor();
    for (const period of ["7d", "30d"]) {
        await telemetry.getByRole("radio", { name: period }).click();
        await history.locator("dd").filter({ hasText: "5 V" }).first().waitFor();
    }
    await page.goto(`${origin}${reporter}`);
    await telemetry.getByText("No telemetry recorded.").waitFor();
    await page.getByRole("heading", { name: "Observer info" }).waitFor();
});
