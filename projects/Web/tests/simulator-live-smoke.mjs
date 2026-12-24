// Run only from WorkerPipelineIntegrationTests against its disposable stack.
import assert from "node:assert/strict";
import { closeSync, openSync } from "node:fs";
import { createServer } from "vite";
import { chromium } from "playwright";

const [gateway, generator, scenario] = process.argv.slice(2);
for (const url of [gateway, generator]) assert.match(url, /^http:\/\/127\.0\.0\.1:\d+$/);
process.env.PULSAS_GATEWAY_URL = gateway;
process.env.PULSAS_SIMULATOR_URL = generator;
const origin = "http://127.0.0.1:5183";
const socketUrl = `${gateway.replace("http:", "ws:")}/graphql/ws`;
const server = await createServer({
    cacheDir: "../../.tmp/vite-simulator",
    server: { port: 5183, hmr: false },
    logLevel: "error",
});
let browser;
let directory;
const errors = [];
try {
    await server.listen();
    // Keep Chromium's Unix socket under the worktree scratch directory even on long checkouts.
    const scratch = process.env.TMPDIR;
    assert.ok(scratch?.includes("/.tmp/worker_pipeline_"));
    directory = openSync(scratch, "r");
    browser = await chromium.launch({
        env: { ...process.env, TMPDIR: `/proc/${process.pid}/fd/${directory}` },
        executablePath: "/usr/bin/chromium",
        args: [
            "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
            ...(scenario === "Lithuania"
                ? ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"]
                : []),
        ],
    });
    const context = await browser.newContext({ serviceWorkers: "block" });
    context.setDefaultTimeout(12000);
    await context.route("**/*", (route) => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        return route.abort();
    });
    let subscribed = false;
    const live = new Set();
    await context.routeWebSocket("**/*", (socket) => {
        if (socket.url() !== socketUrl) return socket.close();
        const upstream = socket.connectToServer();
        socket.onMessage((frame) => {
            if (String(frame).includes("meshPacketReceptionProcessed")) subscribed = true;
            upstream.send(frame);
        });
        upstream.onMessage((frame) => {
            const reception = JSON.parse(String(frame)).payload?.data?.meshPacketReceptionProcessed;
            if (reception) live.add(reception.id);
            socket.send(frame);
        });
    });
    const page = await context.newPage();
    const status = await context.newPage();
    for (const tab of [page, status]) tab.on("pageerror", (error) => errors.push(error.message));
    const history = `${origin}/packets?packetMode=receptions`;
    await status.goto(`${origin}/simulated-observers`);
    await status.getByRole("heading", { name: "Simulated observers" }).waitFor();
    if (scenario === "Repeater") await status.getByText("Stale", { exact: true }).waitFor();
    await page.goto(history);
    async function until(condition, message, timeout = 25000) {
        const deadline = Date.now() + timeout;
        while (!(await condition())) {
            assert.ok(Date.now() < deadline, `${message}: ${errors.join(", ")}`);
            await new Promise((resolve) => setTimeout(resolve, 100));
        }
    }
    await until(() => subscribed, "No reception subscription");
    const run = await fetch(`${generator}/traffic/start`, { method: "POST" });
    assert.ok(run.ok);
    const refresh = status.getByRole("button", { name: "Refresh" });
    await until(async () => {
        await refresh.click();
        return status.getByText("Online", { exact: true }).first().isVisible();
    }, "No online observer");
    await status
        .getByText(/pulsas-generator-/)
        .first()
        .waitFor();
    if (scenario === "Repeater")
        await status
            .getByRole("listitem")
            .filter({ hasText: "Relay" })
            .getByText("Online", { exact: true })
            .waitFor();
    await until(() => live.size > 0, "No live reception");
    await page.locator("[data-reception-id]").first().waitFor();
    await until(
        async () =>
            (await (await fetch(`${generator}/traffic/status`)).json()).state === "Completed",
        "Run did not finish",
        scenario === "Lithuania" ? 120000 : 25000,
    );
    if (scenario === "Repeater") await until(() => live.size === 3, "Missing live flood variant");
    await refresh.click();
    await status.getByText("Offline", { exact: true }).first().waitFor();
    await page.reload();
    const rows = page.locator("[data-reception-id]");
    await rows.first().waitFor();
    const ids = await rows.evaluateAll((elements) => elements.map((e) => e.dataset.receptionId));
    assert.ok(
        ids.some((id) => live.has(id)),
        "History did not include live evidence",
    );
    if (scenario === "Lithuania") {
        await page.goto(`${origin}/map`);
        await page.getByLabel("Node map", { exact: true }).waitFor();
        const panel = page.getByRole("region", { name: "What's active" });
        await panel.getByRole("button", { name: "Find node" }).click();
        const search = panel.getByRole("searchbox", { name: "Name or node ID" });
        for (const city of ["Vilnius", "Klaipėda", "Šiauliai", "Kaunas"]) {
            await search.fill(city);
            await panel.getByRole("option").getByText(city, { exact: true }).waitFor();
        }
    }
    if (scenario === "Repeater") {
        const result = await page.evaluate(
            async () =>
                (
                    await (
                        await fetch("/graphql", {
                            method: "POST",
                            headers: { "Content-Type": "application/json" },
                            body: JSON.stringify({
                                query: `{ meshPacketReceptions(first: 3) { edges { node { id sharedPayloadId packetId rssi snr observer {publicKey matchingNode { role publicKey }} packet { ... on MeshPacket {pathHops {prefix} payload { ... on AdvertPayload { name } } } } } } } }`,
                            }),
                        })
                    ).json()
                ).data,
        );
        const pair = result.meshPacketReceptions.edges
            .map((e) => e.node)
            .filter((n) => n.packet.payload.name === "Sender");
        assert.equal(pair.length, 2);
        assert.equal(pair[0].sharedPayloadId, pair[1].sharedPayloadId);
        assert.notEqual(pair[0].packetId, pair[1].packetId);
        for (const row of pair) {
            assert.ok(live.has(row.id));
            assert.ok(row.rssi < 0 && row.snr !== null);
            assert.equal(row.packet.pathHops.length, row.observer.matchingNode ? 0 : 1);
            await page.locator(`[data-reception-id="${row.id}"]`).first().click();
            const details = page
                .locator(`[data-overview-reception="${row.id}"]`)
                .getByRole("region", { name: "Reception", exact: true });
            if (row.observer.matchingNode) {
                assert.equal(row.observer.publicKey, row.observer.matchingNode.publicKey);
                await details.getByText("Matched by public key").waitFor();
                await details.getByText("Repeater", { exact: true }).first().waitFor();
            } else await details.getByText("Unknown — no matching advert").waitFor();
            await page.goto(history);
        }
    }
    assert.deepEqual(errors, []);
} finally {
    await browser?.close();
    if (directory !== undefined) closeSync(directory);
    await server.close();
}
