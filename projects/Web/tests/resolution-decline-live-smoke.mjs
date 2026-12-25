import assert from "node:assert/strict";
import { checkLiveWeb } from "./check-live-web.mjs";

const [gateway] = process.argv.slice(2);
await checkLiveWeb(gateway, async (page, origin) => {
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = async (...args) => {
            const response = await send(...args);
            if (
                new URL(response.url).pathname === "/graphql" &&
                typeof args[1]?.body === "string" &&
                JSON.parse(args[1].body).operationName === "ResolutionDeclineHealth"
            ) {
                window.resolutionRead = await response.clone().json();
            }
            return response;
        };
    });
    await page.goto(`${origin}/network-health`);
    await page.waitForFunction(() => window.resolutionRead);
    const { data, errors } = await page.evaluate(() => window.resolutionRead);
    assert.equal(errors, undefined);
    const active = data.resolutionDeclineFindings.edges.filter(
        ({ node }) => !node.recoveredAt && !node.coverageUnknown,
    );
    assert.equal(active.length, 1);
    const { node } = active[0];
    assert.equal(node.regionCode, "TST");
    assert.ok(node.newCollisions.length > 0);
    assert.ok(node.baselineDays >= 3 && node.baselineDays <= 7);
    assert.equal(Date.parse(node.to) - Date.parse(node.from), 2 * 3_600_000);
    const report = page
        .getByRole("region", { name: "Warnings" })
        .getByRole("article")
        .filter({ hasText: "Hop resolution declined" });
    await report
        .getByRole("heading", {
            name: `TST · ${node.prefixBytes} ${node.prefixBytes === 1 ? "byte" : "bytes"}`,
            exact: true,
        })
        .waitFor();
    await report
        .getByText(`New collisions may explain the decline: ${node.newCollisions.join(", ")}`, {
            exact: true,
        })
        .waitFor();
    const prefixes = report.locator("dl > div").filter({ hasText: "Prefixes by increase" });
    await prefixes
        .getByText(node.prefixes.join(", ") || "None reported", { exact: true })
        .waitFor();
    await page.getByText(/Older summaries lack prefixes for unknown and unresolved hops/).waitFor();
    for (const [label, counts, from, to, days] of [
        ["Observed hours", node.current, node.from, node.to, 1],
        [
            `Matching hours · ${node.baselineDays} paired days`,
            node.baseline,
            node.baselineFrom,
            node.baselineTo,
            node.baselineDays,
        ],
    ]) {
        const eligible =
            Number(counts.resolved) +
            Number(counts.ambiguous) +
            Number(counts.unknown) +
            Number(counts.unresolved);
        assert.ok(eligible >= 60 * days);
        const share = await page.evaluate(
            (value) =>
                value.toLocaleString(undefined, { style: "percent", maximumFractionDigits: 1 }),
            Number(counts.resolved) / eligible,
        );
        const group = report.locator("dl > div").filter({ hasText: label });
        await group
            .getByText(`${counts.resolved} of ${eligible} (${share})`, { exact: true })
            .waitFor();
        assert.equal(await group.locator("time").first().getAttribute("datetime"), from);
        assert.equal(await group.locator("time").last().getAttribute("datetime"), to);
    }
    const table = report.getByRole("table");
    await table.getByRole("columnheader", { name: "Observed" }).waitFor();
    for (const [key, label] of [
        ["resolved", "Resolved"],
        ["ambiguous", "Ambiguous"],
        ["unknown", "Unknown"],
        ["unresolved", "Unresolved"],
        ["pending", "Unassessed / pending"],
        ["rejected", "Rejected advert"],
        ["unsupported", "Unsupported"],
        ["excluded", "Policy excluded"],
    ]) {
        const row = table.getByRole("row").filter({ has: page.getByText(label, { exact: true }) });
        assert.equal(await row.getByRole("cell").first().textContent(), String(node.current[key]));
        assert.equal(await row.getByRole("cell").last().textContent(), String(node.baseline[key]));
    }
    await page.setViewportSize({ width: 320, height: 640 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await report.getByRole("link", { name: /Path Quality/ }).click();
    await page.waitForURL(`${origin}/analytics`);
    await page.getByRole("tab", { name: "Path quality", selected: true }).waitFor();
    await page.getByRole("heading", { name: "Flood hop quality" }).waitFor();
});
