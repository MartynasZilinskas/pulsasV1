import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway, nodeId] = process.argv.slice(2);
assert.ok(nodeId, "Expected the repeater ID with recurring overnight gaps");
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "NightGapHealth"
            ) {
                window.nightRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.nightRead);
    const { data, errors } = await page.evaluate(() => window.nightRead);
    assert.equal(errors, undefined);
    const recurring = data.nightGapFindings.edges.filter(
        ({ node }) => !node.recoveredAt && !node.coverageUnknown,
    );
    assert.equal(recurring.length, 1);
    const { node } = recurring[0];
    assert.equal(node.nodeId, nodeId);
    assert.ok(
        node.affectedNights > 1 &&
            node.affectedNights <= node.coveredNights &&
            node.coveredNights <= 7,
    );
    assert.equal(node.periods.length, node.affectedNights);
    const warning = page
        .getByRole("region", { name: "Warnings" })
        .getByRole("article")
        .filter({ hasText: "Recurring overnight gaps" });
    await warning.waitFor();
    await warning
        .getByText(
            `${node.affectedNights} affected · ${node.coveredNights} with sufficient coverage`,
        )
        .waitFor();
    await warning
        .getByText(
            node.solar
                ? "Local sunset and sunrise shown in UTC"
                : "Fixed UTC windows · no solar comparison",
        )
        .waitFor();
    const nights = warning.getByRole("list", { name: /Overnight gaps/ }).getByRole("listitem");
    assert.equal(await nights.count(), node.periods.length);
    for (const [index, period] of node.periods
        .toSorted((a, b) => Date.parse(a.silentFrom) - Date.parse(b.silentFrom))
        .entries()) {
        const night = nights.nth(index);
        assert.ok(Date.parse(period.returnedAt) > Date.parse(period.silentFrom));
        for (const instant of [
            period.silentFrom,
            period.returnedAt,
            period.sunset,
            period.sunrise,
        ]) {
            await night.locator(`time[datetime="${instant}"]`).first().waitFor();
        }
        const text = await night.innerText();
        assert.ok(text.includes(`Reporting observers: ${period.reportingObservers}`));
        assert.ok(text.includes(`Forwarding hours: ${period.forwardingHours}`));
        assert.ok(text.includes(`Verified advert hours: ${period.advertHours}`));
        for (const [label, volts] of [
            ["Battery voltage", period.batteryVoltage],
            ["Supply voltage", period.supplyVoltage],
        ]) {
            if (volts == null) assert.ok(!text.includes(label));
            else assert.ok(text.includes(`${label}: ${volts} V`));
        }
        if (period.uptimeResetAt) {
            const reset = night.getByText(/^Uptime reset:/).locator("time");
            assert.equal(await reset.getAttribute("datetime"), period.uptimeResetAt);
        } else assert.ok(!text.includes("Uptime reset"));
    }
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await warning.getByRole("link", { name: /Node details/ }).click();
    await page.waitForURL(`${origin}/nodes/${nodeId}`);
});
