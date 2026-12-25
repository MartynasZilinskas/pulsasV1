// Run with the Worker path suite's disposable Gateway and database only.
import assert from "node:assert/strict";
import { createServer } from "vite";
import { chromium, firefox } from "playwright";

export async function checkLiveWeb(gateway, check) {
    assert.match(gateway, /^http:\/\/127\.0\.0\.1:\d+$/);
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
                await checkLivePage(browser, origin, check);
            } finally {
                await browser.close();
            }
        }
    } finally {
        await server.close();
    }
}

export async function checkLivePage(browser, origin, check) {
    const page = await browser.newPage({ serviceWorkers: "block" });
    try {
        const errors = [];
        page.on("pageerror", (error) => errors.push(error.message));
        page.setDefaultTimeout(12000);
        await page.routeWebSocket("**/*", (socket) => socket.close());
        await page.route("**/*", (route) =>
            new URL(route.request().url()).origin === origin ? route.continue() : route.abort(),
        );
        await check(page, origin);
        assert.deepEqual(errors, []);
    } finally {
        await page.close();
    }
}
