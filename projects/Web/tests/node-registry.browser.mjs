import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";

test(
    "Nodes searches the shared registry and reflects live changes without resubscribing",
    { timeout: 30000 },
    async (t) => {
        const gateway = "http://127.0.0.1:5100";
        const savedGateway = process.env.PULSAS_GATEWAY_URL;
        process.env.PULSAS_GATEWAY_URL = gateway;
        t.after(() => {
            if (savedGateway === undefined) delete process.env.PULSAS_GATEWAY_URL;
            else process.env.PULSAS_GATEWAY_URL = savedGateway;
        });
        const vite = await createServer({
            cacheDir: "../../.tmp/vite-node-registry-test",
            server: { port: 0, hmr: false, watch: null },
            logLevel: "silent",
        });
        t.after(() => vite.close());
        await vite.listen();
        const origin = `http://127.0.0.1:${vite.httpServer.address().port}`;
        const browser = await chromium.launch({
            executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
        });
        t.after(() => browser.close());
        const page = await browser.newPage();
        page.setDefaultTimeout(5000);
        const errors = [];
        page.on("pageerror", (error) => errors.push(error.message));

        let pages = 0;
        const node = {
            id: "node-id",
            name: "Snapshot",
            publicKey: "abcd",
            role: null,
            sourceType: "ObservedAdvert",
            location: null,
        };
        await page.route("**/*", async (route) => {
            const url = new URL(route.request().url());
            if (url.origin !== origin) return route.abort();
            if (url.pathname !== "/graphql") return route.continue();
            const { operationName, query } = route.request().postDataJSON();
            const empty = { edges: [], pageInfo: { hasNextPage: false, endCursor: null } };
            if (operationName === "PacketHistory")
                return route.fulfill({ json: { data: { meshPacketReceptions: empty } } });
            if (operationName === "PacketFilterOptions")
                return route.fulfill({ json: { data: { observers: empty, regions: empty } } });
            if (operationName === "PacketReceptionHistogram")
                return route.fulfill({
                    json: { data: { meshPacketReceptionHistogram: emptyPacketHistogram } },
                });
            pages++;
            assert.match(query, /meshNodes/);
            return route.fulfill({
                json: {
                    data: {
                        meshNodes: {
                            edges: [{ node }],
                            pageInfo: { hasNextPage: false, endCursor: null },
                        },
                    },
                },
            });
        });

        const subscriptions = [];
        await page.routeWebSocket("**/*", (socket) => {
            if (socket.url() !== "ws://127.0.0.1:5100/graphql/ws") return socket.close();
            const operation = { socket };
            subscriptions.push(operation);
            socket.onMessage((raw) => {
                const message = JSON.parse(raw);
                if (message.type === "connection_init")
                    socket.send(JSON.stringify({ type: "connection_ack" }));
                if (
                    message.type === "subscribe" &&
                    message.payload.query.includes("meshNodeChanged")
                )
                    operation.id = message.id;
                if (message.type === "complete" && message.id === operation.id)
                    operation.completed = true;
            });
        });

        await page.goto(`${origin}/packets`);
        await page.getByRole("heading", { name: "Packets", level: 1 }).waitFor();
        const readRegistry = () =>
            page.evaluate(async () => {
                const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
                const { nodesById, loadStatus, loadGeneration } = nodeRegistryStore.getState();
                return { name: nodesById.get("node-id")?.name, loadStatus, loadGeneration };
            });
        await page.waitForFunction(async () => {
            const { nodeRegistryStore } = await import("/src/nodes/node-registry.ts");
            const { liveActivityStore } = await import("/src/live-activity.ts");
            return (
                nodeRegistryStore.getState().loadStatus === "complete" &&
                liveActivityStore.getState().transportStatus === "connected"
            );
        });
        assert.deepEqual(await readRegistry(), {
            name: "Snapshot",
            loadStatus: "complete",
            loadGeneration: 1,
        });
        const active = subscriptions.filter((operation) => operation.id);
        assert.equal(active.length, 1, "StrictMode must leave only one subscribed socket");
        assert.equal(pages, 1, "StrictMode must not start a throwaway HTTP load");
        const pagesBeforeNavigation = pages;

        await page.getByRole("link", { name: "Nodes", exact: true }).click();
        await page.waitForURL(`${origin}/nodes`);
        const main = page.getByRole("main");
        await main.getByRole("heading", { name: "Nodes", level: 1 }).waitFor();
        const search = main.getByRole("searchbox", { name: "Search nodes" });
        const snapshot = main.getByText("Snapshot", { exact: true });
        await snapshot.waitFor();
        await search.fill("live");
        await snapshot.waitFor({ state: "hidden" });
        assert.deepEqual(await readRegistry(), {
            name: "Snapshot",
            loadStatus: "complete",
            loadGeneration: 1,
        });
        const [{ socket, id }] = active;
        socket.send(
            JSON.stringify({
                type: "next",
                id,
                payload: { data: { meshNodeChanged: { ...node, name: "Live relay" } } },
            }),
        );
        await main.getByText("Live relay", { exact: true }).waitFor();
        assert.equal((await readRegistry()).name, "Live relay");

        assert.equal(active[0].completed, undefined);
        assert.equal(subscriptions.filter((operation) => operation.id).length, 1);
        assert.equal(pages, pagesBeforeNavigation);
        assert.deepEqual(errors, []);
    },
);
