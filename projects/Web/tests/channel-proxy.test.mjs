import assert from "node:assert/strict";
import { createServer as createHttpServer, request } from "node:http";
import { after, test } from "node:test";
import { createServer } from "vite";
import { channelProxy, isLocalRequest } from "../channel-proxy.ts";

const incoming = (host = "127.0.0.1:5181", origin, extra = []) => ({
    headers: { host, ...(origin === undefined ? {} : { origin }) },
    rawHeaders: ["Host", host, ...(origin === undefined ? [] : ["Origin", origin]), ...extra],
});

test("only the configured loopback authority and exact single origin are accepted", () => {
    for (const host of ["127.0.0.1:5181", "localhost:5181", "[::1]:5181"]) {
        assert.equal(isLocalRequest(incoming(host), 5181), true);
        assert.equal(isLocalRequest(incoming(host, `http://${host}`), 5181), true);
    }
    for (const origin of [
        "null",
        "https://example.org",
        "http://127.0.0.1:5182",
        "garbage",
        "http://127.0.0.1:5181/",
    ]) {
        assert.equal(isLocalRequest(incoming(undefined, origin), 5181), false);
    }
    for (const host of [
        "evil.example:5181",
        "127.0.0.1:9999",
        "127.0.0.1:5181#x",
        "127.0.0.1:5181?x",
    ]) {
        assert.equal(isLocalRequest(incoming(host), 5181), false);
        assert.equal(isLocalRequest(incoming(host, `http://${host}`), 5181), false);
    }
    assert.equal(
        isLocalRequest(incoming(undefined, undefined, ["Host", "127.0.0.1:5181"]), 5181),
        false,
    );
    assert.equal(
        isLocalRequest(
            incoming(undefined, "http://127.0.0.1:5181", ["Origin", "http://127.0.0.1:5181"]),
            5181,
        ),
        false,
    );
    assert.equal(isLocalRequest(incoming("127.0.0.1:5173", "http://127.0.0.1:5173"), 5173), true);
});

test("upstream must be a credential-free HTTP loopback origin", () => {
    for (const target of [
        "https://127.0.0.1",
        "http://example.org",
        "http://user:pass@localhost",
        "http://localhost/path",
        "http://localhost/?x",
        "http://localhost/#x",
    ]) {
        assert.throws(() => channelProxy(target, () => 5181));
    }
});

const calls = [];
const upstream = createHttpServer((req, res) => {
    calls.push({ url: req.url, host: req.headers.host, origin: req.headers.origin });
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end('{"data":{"ok":true}}');
});
let vite;
after(async () => {
    await vite?.close();
    await new Promise((resolve) => upstream.close(resolve));
});

test("actual Vite proxy blocks invalid requests before forwarding and rewrites only accepted origins", async () => {
    await new Promise((resolve) => upstream.listen(0, "127.0.0.1", resolve));
    const target = `http://127.0.0.1:${upstream.address().port}`;
    process.env.PULSAS_GATEWAY_URL = target;
    vite = await createServer({
        cacheDir: "../../.tmp/vite-proxy-tests",
        server: { host: "127.0.0.1", port: 5181, strictPort: true, hmr: false, ws: false },
        logLevel: "silent",
    });
    await vite.listen();
    const send = (path, headers = {}) =>
        new Promise((resolve, reject) => {
            const req = request(
                {
                    hostname: "127.0.0.1",
                    port: 5181,
                    path,
                    method: "POST",
                    headers: { "Content-Type": "application/json", ...headers },
                },
                (res) => {
                    res.resume();
                    res.on("end", () => resolve(res.statusCode));
                },
            );
            req.on("error", reject);
            req.end('{"query":"{__typename}"}');
        });
    const duplicateHost = await new Promise((resolve, reject) => {
        const req = request(
            {
                hostname: "127.0.0.1",
                port: 5181,
                path: "/graphql",
                method: "POST",
                headers: [
                    "Host",
                    "127.0.0.1:5181",
                    "Host",
                    "127.0.0.1:5181",
                    "Content-Type",
                    "application/json",
                ],
            },
            (res) => {
                res.resume();
                res.on("end", () => resolve(res.statusCode));
            },
        );
        req.on("error", reject);
        req.end("{}");
    });
    assert.ok([400, 403].includes(duplicateHost));
    for (const headers of [
        { Host: "127.0.0.1:9999" },
        { Host: "127.0.0.1:9999", Origin: "http://127.0.0.1:9999" },
        { Origin: "https://example.org" },
        { Origin: "null" },
        { Origin: "bad" },
        { Origin: ["http://127.0.0.1:5181", "http://127.0.0.1:5181"] },
        { Host: "evil.example:5181" },
    ])
        assert.equal(await send("/graphql", headers), 403);
    await send("/graphql-extra");
    await send("/graphql/ui");
    assert.equal(calls.length, 0);
    assert.equal(await send("/graphql"), 200);
    assert.equal(await send("/graphql", { Origin: "http://127.0.0.1:5181" }), 200);
    assert.deepEqual(calls, [
        { url: "/graphql", host: new URL(target).host, origin: undefined },
        { url: "/graphql", host: new URL(target).host, origin: target },
    ]);
    await new Promise((resolve) => upstream.close(resolve));
    assert.equal(
        await send("/graphql"),
        502,
        "Unavailable Gateway must fail visibly, not return fixture data",
    );
    delete process.env.PULSAS_GATEWAY_URL;
});
