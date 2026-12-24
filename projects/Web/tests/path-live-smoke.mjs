// Run with the Worker path suite's disposable Gateway and database only.
import assert from "node:assert/strict";
import { createServer } from "vite";
import { chromium, firefox } from "playwright";

const [gateway, receptionId] = process.argv.slice(2);
assert.match(gateway, /^http:\/\/127\.0\.0\.1:\d+$/);
assert.match(receptionId, /^[0-9a-f-]{36}$/);
process.env.PULSAS_GATEWAY_URL = gateway;
const origin = "http://127.0.0.1:5182";
const server = await createServer({
    cacheDir: "../../.tmp/vite-path-live",
    server: { port: 5182, hmr: false },
    logLevel: "error",
});
try {
    await server.listen();
    for (const engine of [chromium, firefox]) {
        const browser = await engine.launch(
            engine === firefox
                ? { channel: "moz-firefox", executablePath: "/usr/bin/firefox" }
                : {},
        );
        try {
            const page = await browser.newPage({ serviceWorkers: "block" });
            const errors = [];
            page.on("pageerror", (error) => errors.push(error.message));
            page.setDefaultTimeout(12000);
            await page.routeWebSocket("**/*", (socket) => socket.close());
            await page.route("**/*", (route) =>
                new URL(route.request().url()).origin === origin ? route.continue() : route.abort(),
            );
            await page.goto(`${origin}/packets?packetMode=receptions&reception=${receptionId}`);
            const path = page.getByRole("region", { name: "Path", exact: true });
            await path
                .getByText(/policy|excluded/i)
                .first()
                .waitFor();
            assert.match(await path.innerText(), /00/);
            assert.deepEqual(errors, []);
        } finally {
            await browser.close();
        }
    }
} finally {
    await server.close();
}
