// Opt-in provider-backed smoke runner; invoked while the C# test owns Gateway/DB.
import assert from "node:assert/strict";
import { createServer } from "vite";
import { chromium } from "playwright";

const [gateway, channelId] = process.argv.slice(2);
assert.match(gateway ?? "", /^http:\/\/127\.0\.0\.1:\d+$/);
assert.match(channelId ?? "", /^[0-9a-f-]{36}$/);
process.env.PULSAS_GATEWAY_URL = gateway;
const origin = "http://127.0.0.1:5182";
const server = await createServer({
    cacheDir: "../../.tmp/vite-channels-live",
    server: { port: 5182, hmr: false },
    logLevel: "error",
});
let browser;
try {
    await server.listen();
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
    const page = await browser.newPage();
    page.setDefaultTimeout(15_000);
    const errors = [];
    const blocked = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.routeWebSocket("**/*", (socket) => socket.close());
    await page.route("**/*", (route) => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        blocked.push(route.request().url());
        return route.abort();
    });
    await page.goto(`${origin}/channels?channel=${channelId}`);
    const message = page.locator("[data-message-id]").filter({ hasText: "real channel test" });
    await message.waitFor();
    await message.getByRole("button").click();
    await page.getByRole("heading", { name: "Packet group overview" }).waitFor();
    const observations = page.getByRole("region", { name: "Observations" });
    for (const [path, count] of [
        [/^1H 11/, 2],
        [/^2H 11 22/, 1],
    ]) {
        await observations.getByRole("button", { name: path }).click();
        const receptions = observations.locator(".group-reception");
        await receptions.nth(count - 1).waitFor();
        assert.equal(await receptions.count(), count);
    }
    const successfulReads = await page.evaluate(async () => {
        const response = await fetch("/graphql", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ query: "{ meshChannels(first: 1) { edges { node { id } } } }" }),
        });
        const body = await response.json();
        return response.ok && !body.errors && body.data.meshChannels.edges.length === 1;
    });
    assert.equal(
        successfulReads,
        true,
        "Browser same-origin Origin passes both proxy and Gateway guards",
    );
    assert.deepEqual(errors, []);
    assert.deepEqual(blocked, []);
    for (const [path, options, status] of [
        ["/graphql", { method: "GET" }, 405],
        ["/graphql", { method: "POST", body: "{}" }, 415],
        [
            "/graphql?query=x",
            { method: "POST", headers: { "Content-Type": "application/json" }, body: "{}" },
            405,
        ],
    ]) {
        const response = await fetch(`${origin}${path}`, options);
        assert.equal(response.status, status);
    }
    assert.equal(
        await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
        true,
    );
    console.log(
        "PASS browser → Vite proxy → Gateway → disposable PostgreSQL; transport guards preserved",
    );
} finally {
    await browser?.close();
    await server.close();
}
