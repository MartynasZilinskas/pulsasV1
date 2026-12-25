import assert from "node:assert/strict";
import { createInterface } from "node:readline";
import { chromium, firefox } from "playwright";
import { createServer } from "vite";
import { channelProxy } from "../channel-proxy.ts";
import { checkLivePage } from "./check-live-web.mjs";
import { checkPanel } from "./network-health-live-smoke.mjs";

const port = 5182;
const origin = `http://127.0.0.1:${port}`;
// Vite keeps the proxy options for the server lifetime. Only the serial xUnit
// fixture can select a target. Never accept a destination from a browser request.
const proxies = [];
let upstream;
const dynamicProxy = {
    changeOrigin: true,
    configure(_proxy, options) {
        proxies.push(options);
    },
    bypass(request, response) {
        return upstream ? upstream.bypass(request, response) : false;
    },
};
const server = await createServer({
    cacheDir: "../../.tmp/vite-path-live",
    // Enable the registry's HTTP snapshot as in the single-Gateway tests.
    // checkLivePage blocks subscriptions for each isolated browser context.
    define: {
        "import.meta.env.PULSAS_GRAPHQL_SOCKET_URL": JSON.stringify(
            `ws://127.0.0.1:${port}/graphql/ws`,
        ),
    },
    server: {
        port,
        hmr: false,
        proxy: {
            "^/graphql(?:\\?|$)": dynamicProxy,
            "^/geography/areas\\.geojson$": dynamicProxy,
        },
    },
    logLevel: "error",
});
const browsers = [];
try {
    await server.listen();
    browsers.push(await chromium.launch());
    browsers.push(
        await firefox.launch({ channel: "moz-firefox", executablePath: "/usr/bin/firefox" }),
    );
    for await (const line of createInterface({ input: process.stdin })) {
        const { gateway: url, panel, id } = JSON.parse(line);
        assert.match(url, /^http:\/\/127\.0\.0\.1:\d+$/);
        upstream = channelProxy(url, () => port);
        for (const proxy of proxies) proxy.target = upstream.target;
        const failures = [];
        for (const browser of browsers) {
            try {
                await checkLivePage(browser, origin, (page) => checkPanel(page, origin, panel, id));
            } catch (error) {
                failures.push(`${browser.browserType().name()}: ${error.stack}`);
            }
        }
        upstream = undefined;
        process.stdout.write(`${failures.length ? JSON.stringify(failures) : panel}\n`);
    }
} finally {
    await Promise.all([...browsers.map((browser) => browser.close()), server.close()]);
}
