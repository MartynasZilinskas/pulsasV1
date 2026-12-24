import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";
import { emptyPacketHistogram } from "./empty-packet-histogram.mjs";

const uuid = (n) => `fea00000-0000-4000-8000-${String(n).padStart(12, "0")}`;
const group = uuid(10),
    rx = uuid(1),
    other = uuid(2),
    standalone = uuid(3);
const at = (second) => `2026-11-20T14:00:0${second}Z`;
const sequenceTime = (n) => new Date(Date.parse(at(0)) + n * 2).toISOString();
const observerKeyHex = `0c3222${"8".repeat(52)}c4878a`;
const observer = {
    id: uuid(20),
    name: "Vilnius 1",
    publicKey: observerKeyHex,
    matchingNode: {
        id: uuid(44),
        publicKey: observerKeyHex,
        name: "Vilnius tower",
        role: "REPEATER",
    },
};
const advertiser = {
    id: uuid(21),
    publicKey: `A1${"e".repeat(62)}`,
    name: "Hilltop",
    role: "REPEATER",
    advertPathPrefixWidth: "ONE_BYTE",
    sourceType: "ObservedAdvert",
    hasAcceptedAdvert: true,
    regionCode: "VNO",
    location: null,
};
const payload = {
    __typename: "AdvertPayload",
    type: 4,
    name: "LT-KM Panerys C14A 🦗",
    role: "REPEATER",
    publicKey: advertiser.publicKey.toLowerCase(),
    signatureStatus: "VERIFIED",
};
const relay = {
    ...advertiser,
    id: uuid(22),
    publicKey: `a1${"b".repeat(62)}`,
    name: "West relay",
    location: { longitude: 21, latitude: 55 },
};
const hearing = (id, pathHops = []) => ({
    __typename: "MeshPacketReception",
    id,
    sharedPayloadId: group,
    observer,
    region: { code: "VNO" },
    arrivedAt: at(id === rx ? 2 : 5),
    packet: {
        __typename: "MeshPacket",
        id: uuid(30),
        displayAlias: id === other ? "8WX2N7KM4P5" : "8WX2N7KM4P",
        shortHash: "wire",
        payload,
        routeType: "TRANSPORT_FLOOD",
        scopeName: "#lt",
        pathHops,
        pathPrefixWidth: "ONE_BYTE",
    },
    pathAssessment: null,
    rssi: -96,
    snr: 5.5,
    broker: null,
    heardAt: null,
});
const lateStandalone = {
    ...hearing(uuid(5001)),
    sharedPayloadId: null,
    packet: { __typename: "MeshPacketDecodeError", message: "Late decode failure" },
    arrivedAt: sequenceTime(956.5),
};
const summary = {
    firstReceptionId: rx,
    firstArrivedAt: at(2),
    lastArrivedAt: at(6),
    receptionCount: 7,
    pathCount: 3,
    unknownPathReceptionCount: 0,
    possibleRepeatCount: 1,
    regionCount: 2,
    firstRegionCodes: ["VNO", "KUN"],
    observerCount: 3,
    routeTypes: ["TRANSPORT_FLOOD"],
};
const path = (key, prefixes, count) => ({
    key,
    path: { kind: "FLOOD_HISTORY", prefixWidth: "ONE_BYTE", prefixes, progressLength: null },
    receptionCount: count,
    possibleRepeatCount: key === "long" ? 1 : 0,
});
const connection = (edges = [], cursor = null) => ({
    edges,
    pageInfo: {
        hasNextPage: !!cursor,
        endCursor: cursor,
        hasPreviousPage: false,
        startCursor: null,
    },
});
const nodes = (items, cursor) =>
    connection(
        items.map((node) => ({ node })),
        cursor,
    );

test("Groups use authoritative history, bounded evidence and shared reception selection", async (t) => {
    const vite = await createServer({
        envFile: false,
        cacheDir: "../../.tmp/vite-group-test",
        server: { port: 0, hmr: false, watch: null },
        define: { "import.meta.env.PULSAS_GRAPHQL_SOCKET_URL": '"ws://127.0.0.1:1/graphql/ws"' },
        logLevel: "silent",
    });
    t.after(() => vite.close());
    await vite.listen();
    const origin = `http://127.0.0.1:${vite.httpServer.address().port}`;
    const browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
        args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"],
    });
    t.after(() => browser.close());
    const page = await browser.newPage({
        viewport: { width: 1440, height: 900 },
        reducedMotion: "reduce",
        serviceWorkers: "block",
    });
    page.setDefaultTimeout(10000);
    await page.clock.setFixedTime(new Date("2026-11-20T14:01:03Z"));
    await page.addInitScript(() => {
        const interval = window.setInterval;
        const callbacks = new Map();
        const clear = window.clearInterval;
        window.setInterval = (callback, delay, ...args) => {
            const id = interval(delay === 30000 ? () => {} : callback, delay, ...args);
            if (delay === 30000) callbacks.set(id, callback);
            return id;
        };
        window.clearInterval = (id) => {
            callbacks.delete(id);
            clear(id);
        };
        window.reconcile = () => {
            for (const callback of callbacks.values()) callback();
        };
    });
    const requests = [],
        errors = [];
    page.on("pageerror", (error) => errors.push(error.message));
    let send,
        liveSocket,
        holdHistory,
        holdOverview,
        holdParent,
        holdPath,
        holdNextReception,
        failNextReception = false,
        holdMembership,
        holdReception,
        pathHops,
        minimumHopPrefixBytes = 1,
        mappedReception,
        displacePath = false,
        failPath = false,
        failOverview = false,
        sequence,
        holdHistogram,
        scopeName = "#lt",
        groupPayload = payload,
        missingHistoryPayload = false,
        lastArrival,
        adjacentGroup,
        updated = 0,
        offPage = false,
        failMembership = false,
        absentOverview = false,
        revoked = false,
        unmatched = false;
    await page.routeWebSocket("**/*", (socket) =>
        socket.onMessage((raw) => {
            const message = JSON.parse(raw);
            if (message.type === "connection_init") socket.send('{"type":"connection_ack"}');
            if (message.payload?.query?.includes("meshPacketReceptionProcessed")) {
                liveSocket = socket;
                send = (node) =>
                    socket.send(
                        JSON.stringify({
                            type: "next",
                            id: message.id,
                            payload: { data: { meshPacketReceptionProcessed: node } },
                        }),
                    );
            }
        }),
    );
    await page.route("**/*", async (route) => {
        const url = new URL(route.request().url());
        if (url.origin !== origin) return route.abort();
        if (url.pathname === "/geography/areas.geojson") return route.fulfill({ status: 404 });
        if (url.pathname === "/src/components/map/map-preview.tsx") {
            const response = await route.fetch();
            const source = await response.text();
            return route.fulfill({
                response,
                body: source.replace(
                    "map = new MapLibre(",
                    "map = window.workspaceMap = new MapLibre(",
                ),
            });
        }
        if (route.request().isNavigationRequest()) {
            const response = await route.fetch();
            return route.fulfill({
                response,
                body: (await response.text()).replace(
                    /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                    'src="/tests/app-agent.mjs"',
                ),
            });
        }
        if (url.pathname !== "/graphql") return route.continue();
        const { operationName, variables: v = {}, query } = route.request().postDataJSON();
        if (!operationName && query.startsWith("query Channels("))
            return route.fulfill({ json: { data: { meshChannels: nodes([]) } } });
        if (!operationName && query.startsWith("query ChannelMessages(")) {
            const chat = groupPayload.chatMessage;
            const message = {
                ...chat,
                sentAt: at(1),
                firstArrivedAt: at(2),
                lastArrivedAt: at(6),
                firstPacket: { ...hearing(rx).packet, payload: groupPayload },
                receptionCount: 7,
            };
            return route.fulfill({
                json: {
                    data: {
                        meshChannelById: {
                            ...chat.channel,
                            __typename: "MeshChannel",
                            kind: "HASHTAG",
                            latestMessage: message,
                            messages: nodes([
                                { ...message, id: uuid(94), text: "A different message" },
                                message,
                            ]),
                        },
                    },
                },
            });
        }
        if (!operationName && query.startsWith("query MessageGroup(")) {
            requests.push({ operationName: "MessageGroup", ...v });
            return route.fulfill({
                json: {
                    data: {
                        meshChannelMessageById: {
                            __typename: "MeshChannelMessage",
                            id: groupPayload.chatMessage.id,
                            channel: groupPayload.chatMessage.channel,
                            packetPayload: { id: group },
                        },
                    },
                },
            });
        }
        requests.push({ operationName, ...v });
        if (operationName === "GroupReceptions" && !/matchingNode\s*\{/.test(query))
            errors.push("Group receptions did not request the observer's matching node");
        if (operationName === "GroupOverview") {
            await holdOverview;
            if (failOverview)
                return route.fulfill({
                    json: { errors: [{ message: "Overview refresh unavailable" }] },
                });
        }
        if (operationName === "GroupPaths" && v.key) {
            await holdPath;
            if (failPath)
                return route.fulfill({ json: { errors: [{ message: "Path unavailable" }] } });
        }
        if (operationName === "GroupReceptions" && v.reception) {
            await holdMembership;
            if (revoked)
                return route.fulfill({
                    json: {
                        data: {
                            meshPacketGroupById: { __typename: "MeshPacketGroupNotFoundError" },
                        },
                    },
                });
        }
        if (operationName === "GroupReceptions" && v.after) {
            await holdNextReception;
            if (failNextReception) return route.fulfill({ status: 503 });
        }
        if (failMembership && operationName === "GroupReceptions" && v.reception)
            return route.fulfill({ json: { errors: [{ message: "Membership unavailable" }] } });
        if (operationName === "PacketHistory" || operationName === "PacketGroupHistory")
            await holdHistory;
        if (operationName.endsWith("Histogram")) await holdHistogram;
        const item = {
            __typename: "MeshPacketGroup",
            id: group,
            displayAlias: "G-7K3M9X2W",
            scopeName: updated ? null : scopeName,
            unresolvedScopeCode: updated ? "BEEF" : null,
            payload:
                missingHistoryPayload && operationName === "PacketGroupHistory"
                    ? null
                    : groupPayload,
            payloadType: groupPayload.type === 5 ? "GROUP_TEXT" : "ADVERT",
            payloadVersion: 0,
            summary:
                updated && !v.filter?.arrivedFrom
                    ? {
                          ...summary,
                          receptionCount: 7 + updated,
                          pathCount: 3 + updated,
                          firstArrivedAt: at(0),
                      }
                    : { ...summary, lastArrivedAt: lastArrival ?? summary.lastArrivedAt },
            full: {
                ...summary,
                lastArrivedAt: lastArrival ?? summary.lastArrivedAt,
                receptionCount: 11 + updated,
                pathCount: 4 + updated,
            },
        };
        const failure = {
            ...hearing(standalone),
            sharedPayloadId: null,
            arrivedAt: at(1),
            packet: { __typename: "MeshPacketDecodeError", message: "Decode error" },
        };
        const paths = [
            path("short", ["a1", "b2"], 2),
            path(
                "long",
                pathHops?.map((hop) => hop.prefix) ?? ["a1", "b2", "d4"],
                v.scope === "FULL" ? 3 : 2,
            ),
            path("third", ["a1", "c3", "a1"], 2),
        ];
        if (v.scope === "FULL") {
            const direct = path("empty", [], 2);
            if (displacePath) paths.unshift(direct);
            else paths.push(direct);
        }
        const edge = (id) => ({
            node: id === mappedReception?.id ? mappedReception : hearing(id),
            matchesWire: id === other,
            matchesSelection: !unmatched || id !== other,
            possibleRepeat: id === other,
            observerPathReceptionCount: 2,
            pathKey: "long",
        });
        const evidence = {
            paths: v.key
                ? nodes(paths.filter((p) => p.key === v.key))
                : nodes(v.after ? paths.slice(1) : paths.slice(0, 1), v.after ? null : "next-path"),
            regions: connection([
                {
                    node: { code: "VNO" },
                    receptionCount: 8 + updated,
                    firstArrivedAt: at(2),
                    firstReceptionId: rx,
                },
                {
                    node: { code: "KUN" },
                    receptionCount: 3,
                    firstArrivedAt: lastArrival ?? at(5),
                    firstReceptionId: other,
                },
            ]),
            receptions: v.reception
                ? connection([edge(v.reception)])
                : v.after
                  ? connection(v.scope === "FULL" ? [edge(other), edge(uuid(4))] : [edge(other)])
                  : connection([edge(rx)], "next-rx"),
        };
        let history = nodes(updated ? [failure, item] : [item, failure]);
        if (adjacentGroup) {
            item.summary = { ...summary, pathCount: 1, observerCount: 1 };
            evidence.paths = nodes(paths.slice(0, 1));
            history = nodes([item, { ...item, ...adjacentGroup }]);
        }
        if (sequence) {
            const makeRow = (n) =>
                n === 956.5
                    ? lateStandalone
                    : {
                          ...item,
                          summary: { ...item.summary, firstArrivedAt: sequenceTime(n) },
                          id: uuid(n),
                          displayAlias: `G-${String(n).padStart(8, "0")}`,
                      };
            const start = v.after ? sequence.indexOf(Number(v.after)) + 1 : 0;
            history = nodes(
                sequence.slice(start, start + 32).map(makeRow),
                start + 32 < sequence.length ? String(sequence[start + 31]) : null,
            );
        }
        if (offPage) {
            if (v.aroundReceptionId === rx) {
                history = nodes([item], "older");
                Object.assign(history.pageInfo, { startCursor: "newer", hasPreviousPage: true });
            } else if (v.after === "older") history = nodes([{ ...failure, id: uuid(999) }]);
            else history = nodes([failure]);
        }
        const data =
            {
                NodeRegistry: {
                    minimumAdvertPrefixBytes: 1,
                    minimumHopPrefixBytes,
                    meshNodes: nodes(
                        mappedReception
                            ? [
                                  { ...advertiser, location: { longitude: 24, latitude: 55 } },
                                  relay,
                                  {
                                      ...observer,
                                      id: uuid(44),
                                      role: null,
                                      actsAsObserver: true,
                                      hasAcceptedAdvert: false,
                                      location: groupPayload.chatMessage
                                          ? { longitude: 24, latitude: 55 }
                                          : null,
                                  },
                              ]
                            : [advertiser],
                    ),
                },
                InitialMapCenter: { initialMapCenter: null },
                NodeActivity: { meshNodeActivity: null },
                NodeAdvertReceptions: { meshNodeAdvertReceptions: nodes([]) },
                GroupMapAssessments: {
                    first: { ...hearing(v.id), pathAssessment: null },
                    second: v.pair ? { ...hearing(v.second), pathAssessment: null } : undefined,
                },
                PacketFilterOptions: {
                    observers: nodes([observer]),
                    regions: nodes([{ code: "VNO" }, { code: "KUN" }]),
                },
                PacketGroupHistory: { meshPacketGroups: revoked ? nodes([]) : history },
                GroupOverview: {
                    meshPacketGroupById:
                        revoked || absentOverview
                            ? { __typename: "MeshPacketGroupNotFoundError" }
                            : {
                                  ...item,
                                  ...(adjacentGroup?.id === v.id && adjacentGroup),
                                  evidence,
                              },
                },
                PacketGroup: {
                    meshPacketGroupById: revoked
                        ? { __typename: "MeshPacketGroupNotFoundError" }
                        : item,
                },
                PacketGroupHistogram: {
                    meshPacketGroupHistogram: {
                        ...emptyPacketHistogram,
                        sampledAt: at(0),
                        buckets: [
                            {
                                ...emptyPacketHistogram.buckets[0],
                                packetTypes: [{ packetType: "ADVERT", count: 2 }],
                            },
                        ],
                    },
                },
                PacketReceptionHistogram: { meshPacketReceptionHistogram: emptyPacketHistogram },
                PacketHistory: {
                    meshPacketReceptions: nodes([hearing(other), hearing(rx), failure]),
                },
                PacketReceptionOverview: {
                    minimumHopPrefixBytes,
                    meshPacketReceptionById:
                        v.id === standalone
                            ? failure
                            : v.id === mappedReception?.id
                              ? mappedReception
                              : hearing(v.id, pathHops),
                },
                PacketPathCandidates: { meshPacketReceptionById: mappedReception },
            }[operationName] ??
            (operationName.startsWith("Group")
                ? { meshPacketGroupById: { ...item, evidence } }
                : null);
        if (operationName === "PacketGroup") await holdParent;
        if (operationName === "PacketReceptionOverview") await holdReception;
        if (!data) errors.push(operationName);
        return route.fulfill({ json: { data } });
    });
    const row = page.locator(`[data-reception-id="${group}"]`);
    const table = page.locator("[data-packet-table-scroll] table");
    const mode = page.locator('[aria-label="Packet view"]');
    const panel = page.locator("[data-overview-group]");
    const hideInspector = page
        .locator(".panel-header")
        .getByRole("button", { name: "Hide details", exact: true });
    const checkIdentityLine = async () => {
        const line = panel.locator(".packet-identity-line");
        const code = await line.locator("h4").boundingBox();
        const badge = await line.locator("[data-packet-type]").boundingBox();
        assert.ok(code.x + code.width < badge.x);
        assert.ok(code.y < badge.y + badge.height && badge.y < code.y + code.height);
        assert.ok(await line.evaluate((el) => el.scrollWidth <= el.clientWidth));
    };
    const observations = panel.getByRole("region", { name: "Observations", exact: true });
    const directPath = observations.getByRole("button", { name: /^Direct\b/ });
    const shortPath = observations.getByRole("button", { name: /^2H a1 b2\b/i });
    const regionTotal = (total) =>
        panel.getByRole("button", { name: `Open first reception in VNO, ${total - 3} receptions` });
    const longPath = observations.getByRole("button", { name: /^3H a1 b2 d4\b/i });
    const advanceReconciliation = () => page.evaluate(() => window.reconcile());
    const assertNoGroupReads = async (start) => {
        await advanceReconciliation();
        await page.waitForTimeout(1400);
        assert.deepEqual(
            requests
                .slice(start)
                .map((r) => r.operationName)
                .filter((name) => name.includes("Group") && !name.endsWith("Histogram")),
            [],
        );
    };
    const reopen = async () => {
        await hideInspector.click();
        await page.getByRole("button", { name: "Show details", exact: true }).click();
    };
    const background = (card) => card.evaluate((el) => getComputedStyle(el).backgroundColor);
    const waitForLive = (id) =>
        page.waitForFunction(
            async (id) =>
                (await import("/src/receptions/live-receptions.ts")).liveReceptions.getState()
                    .receptions[0]?.id === id,
            id,
        );
    await t.test("filtered discovery still opens the full packet group", async () => {
        const start = requests.length;
        await page.goto(`${origin}/packets?group=${group}&regionCodes=%5B%22VNO%22%5D`);
        const regions = panel.getByRole("table", { name: "First receptions by region" });
        await regions.getByRole("button", { name: /Open first reception in KUN/ }).waitFor();
        await observations.getByRole("button", { name: /Load more paths/ }).click();
        await directPath.waitFor();
        assert.equal(await observations.locator(".group-path-dot").count(), 0);
        assert.equal((await shortPath.boundingBox()).height, 24);
        assert.equal(await panel.getByRole("radiogroup", { name: "Group evidence" }).count(), 0);
        const reads = requests.slice(start).filter((r) => r.operationName === "GroupOverview");
        assert.ok(reads.length && reads.every((r) => r.scope === "FULL"));
        assert.deepEqual(reads[0].filter.regionCodes, ["VNO"]);
        const kun = regions.getByRole("button", { name: /Open first reception in KUN/ });
        await kun.click();
        await page.locator(`[data-overview-reception="${other}"]`).waitFor();
        await page.getByRole("button", { name: "Back to group overview" }).click();
        await kun.and(page.locator(":focus")).waitFor();
        assert.equal(await observations.locator(".group-path-dot").count(), 0);
    });
    await t.test(
        "stepping along a path keeps the layout stable across loading and optional observer times",
        async (t) => {
            t.after(async () => {
                pathHops = undefined;
                mappedReception = undefined;
                await page.emulateMedia({ reducedMotion: "reduce" });
                await page.setViewportSize({ width: 1440, height: 900 });
            });
            pathHops = ["a1", "b2", "d4", "e5", "f6", "07", "18", "29", "30"].map((prefix) => ({
                prefix,
            }));
            mappedReception = {
                ...hearing(rx, pathHops),
                heardAt: at(1),
                observer: {
                    id: uuid(45),
                    name: "West",
                    publicKey: "ab".repeat(32),
                    matchingNode: null,
                },
            };
            await page.setViewportSize({ width: 1440, height: 540 });
            await page.goto(
                `${origin}/packets?group=${group}&reception=${other}&inspect=reception&path=long`,
            );
            const details = page.getByRole("region", { name: "Reception details", exact: true });
            await details.getByText("Load more receptions").click();
            await details.getByText("2 of 3", { exact: true }).waitFor();
            await details.locator(`[data-overview-reception="${other}"]`).waitFor();
            const heard = details.getByText("Heard by observer", { exact: true });
            assert.equal(await heard.count(), 1);
            await details
                .locator('dt:text-is("Heard by observer") + dd')
                .getByText("Unknown")
                .waitFor();
            assert.equal(await details.getByRole("button", { name: /Inspect hop/ }).count(), 9);
            await page.evaluate(() => document.fonts.ready.then(() => true));
            const layout = (panel = details) =>
                panel.evaluate((el) => {
                    const top = (selector) =>
                        el.querySelector(selector)?.getBoundingClientRect().top ?? null;
                    return {
                        toolbar: top(".ks-reception-browse"),
                        position: top(".packets-path-position"),
                        facts: top('[aria-label="Exact packet"]'),
                        arrival: top(".group-arrivals time"),
                        signal: [...el.querySelectorAll(".group-arrivals dt")]
                            .filter((term) => ["RSSI", "SNR"].includes(term.textContent))
                            .map((term) => term.getBoundingClientRect().top),
                        summary: top('[aria-label="Summary"]'),
                        observer: top('[aria-label="Observer"]'),
                        path: top('[aria-label="Path"]'),
                        scroll: el.querySelector("[data-overview-reception]")?.scrollTop,
                    };
                });
            const scroll = details.locator("[data-overview-reception]");
            await scroll.evaluate((el) => {
                el.scrollTop = 64;
            });
            assert.equal(await scroll.evaluate((el) => el.scrollTop), 64);
            const before = await layout();
            assert.equal(before.signal.length, 2);
            const membership = Promise.withResolvers();
            const overview = Promise.withResolvers();
            holdMembership = membership.promise;
            holdReception = overview.promise;
            try {
                const requested = (name) =>
                    page.waitForRequest(
                        (request) =>
                            request.url() === `${origin}/graphql` &&
                            request.postDataJSON().operationName === name,
                    );
                const checking = requested("GroupReceptions");
                const loading = requested("PacketReceptionOverview");
                const previous = details.getByRole("button", { name: "Previous", exact: true });
                const arrowBox = await previous.boundingBox();
                await previous.click();
                await checking;
                const duringCheck = await layout();
                assert.deepEqual(await previous.boundingBox(), arrowBox);
                assert.ok(await previous.isDisabled());
                assert.ok(await previous.evaluate((el) => el === document.activeElement));
                assert.equal(await previous.getAttribute("aria-busy"), "true");
                const spinner = previous.locator(".packets-path-spinner");
                assert.ok(await spinner.isVisible());
                assert.equal(await spinner.evaluate((el) => el.getAnimations().length), 0);
                await page.emulateMedia({ reducedMotion: "no-preference" });
                assert.ok(await spinner.evaluate((el) => el.getAnimations().length > 0));
                assert.equal(new URL(page.url()).searchParams.get("reception"), other);
                membership.resolve();
                await loading;
                assert.deepEqual(duringCheck, before);
                assert.deepEqual(await layout(), before);
                assert.equal(await previous.getAttribute("aria-busy"), "true");
                assert.equal(new URL(page.url()).searchParams.get("reception"), other);
                overview.resolve();
                await details.locator(`[data-overview-reception="${rx}"]`).waitFor();
                await details.getByText("1 of 3", { exact: true }).waitFor();
                assert.notEqual(await previous.getAttribute("aria-busy"), "true");
                assert.equal(await spinner.count(), 0);
                assert.equal(await details.getByText(/Possible repeat/).count(), 0);
                assert.ok(await heard.isVisible());
                assert.deepEqual(await layout(), before);
                const next = details.getByRole("button", { name: "Next", exact: true });
                await next.click();
                await details.locator(`[data-overview-reception="${other}"]`).waitFor();
                await details.getByText(/Possible repeat/).waitFor();
                assert.equal(await heard.count(), 1);
                assert.deepEqual(await layout(), before);

                // Removing the notices below Path must not clamp the scroll position.
                await scroll.evaluate((el) => {
                    el.scrollTop = el.scrollHeight;
                });
                const bottom = await layout();
                assert.ok(bottom.scroll > before.scroll);
                await previous.press("ArrowUp");
                await details.getByText("1 of 3", { exact: true }).waitFor();
                assert.deepEqual(await layout(), bottom);
                await next.press("ArrowDown");
                await details.getByText(/Possible repeat/).waitFor();
                assert.deepEqual(await layout(), bottom);

                await scroll.evaluate((el) => {
                    el.scrollTop = 0;
                });
                const grip = page.getByRole("separator", { name: "Resize reception details" });
                await grip.press("End");
                const narrow = await layout();
                await previous.click();
                await details.getByText("1 of 3", { exact: true }).waitFor();
                assert.deepEqual(await layout(), narrow);

                await page.setViewportSize({ width: 360, height: 800 });
                const drawer = page.getByRole("dialog", { name: "Reception details" });
                await drawer.getByText("1 of 3", { exact: true }).waitFor();
                const mobile = await layout(drawer);
                await drawer.getByRole("button", { name: "Next", exact: true }).click();
                await drawer.getByText(/Possible repeat/).waitFor();
                assert.deepEqual(await layout(drawer), mobile);
            } finally {
                holdMembership = undefined;
                holdReception = undefined;
                membership.resolve();
                overview.resolve();
            }
        },
    );
    await t.test("failed and abandoned steps keep the current reception selected", async () => {
        await page.goto(
            `${origin}/packets?group=${group}&reception=${rx}&inspect=reception&path=long`,
        );
        const details = page.getByRole("region", { name: "Reception details", exact: true });
        await details.getByText("1 of 3", { exact: true }).waitFor();
        await details.locator(`[data-overview-reception="${rx}"]`).waitFor();
        const gate = Promise.withResolvers();
        try {
            failMembership = true;
            await details.getByRole("button", { name: "Next", exact: true }).click();
            const retry = details.getByRole("button", { name: /retry/i });
            await retry.waitFor();
            assert.equal(new URL(page.url()).searchParams.get("reception"), rx);
            failMembership = false;
            holdReception = gate.promise;
            const requested = page.waitForRequest(
                (request) =>
                    request.url() === `${origin}/graphql` &&
                    request.postDataJSON().operationName === "PacketReceptionOverview",
            );
            await retry.click();
            await requested;
            await details.getByRole("button", { name: "Back to group overview" }).click();
            await panel.waitFor();
        } finally {
            failMembership = false;
            holdReception = undefined;
            gate.resolve();
        }
        await panel.locator('[aria-current="true"]').waitFor();
        const search = new URL(page.url()).searchParams;
        assert.equal(search.get("reception"), rx);
        assert.equal(search.get("inspect"), null);
    });
    await t.test("View on map isolates one reception and Back restores its group", async () => {
        const selected = hearing(other);
        mappedReception = {
            ...selected,
            observer: { ...observer, matchingNode: null },
            heardAt: at(4),
            packet: { ...selected.packet, pathHops: [{ prefix: "a1" }] },
            pathAssessment: {
                pathKind: "FLOOD_HISTORY",
                status: "RESOLVED",
                hops: [
                    {
                        position: 0,
                        prefix: "a1",
                        width: 1,
                        outcome: "RESOLVED",
                        selectedCandidate: { nodeId: advertiser.id },
                        preferredCandidate: { publicKey: advertiser.publicKey },
                        candidates: {
                            items: [relay, advertiser].map((node) => ({
                                nodeId: node.id,
                                publicKey: node.publicKey,
                                confidence: node === advertiser ? "STRONG" : "WEAK",
                                selected: node === advertiser,
                                supportCount: 1,
                                reasons: ["PREFIX_MATCH"],
                            })),
                            hasMore: false,
                        },
                    },
                ],
            },
        };
        try {
            await page.goto(
                `${origin}/packets?group=${group}&reception=${other}&inspect=reception&path=long&evidence=all&from=${at(0)}&to=${at(7)}`,
            );
            const inspector = page.locator(`[data-overview-reception="${other}"]`);
            const observerCard = inspector.getByRole("region", { name: "Observer", exact: true });
            const observerLink = observerCard.locator(`a[href="/nodes/${uuid(44)}"]`);
            await observerLink.waitFor();
            const route = inspector.getByRole("region", { name: "Path", exact: true });
            assert.doesNotMatch(await route.innerText(), /\bResolved\b|Assessed|not supported/i);
            await route.getByText("a1", { exact: true }).waitFor();
            assert.match(await observerCard.locator(".ks-role-badge").innerText(), /Unknown/);
            assert.match(
                await observerCard.locator(".ks-badge-modifiers").textContent(),
                /Observer/,
            );
            assert.doesNotMatch(await observerCard.innerText(), /Repeater|matching advert/);
            const summary = inspector.getByRole("region", { name: "Summary", exact: true });
            const summaryLink = summary.locator(`a[href="/nodes/${advertiser.id}"]`);
            await summaryLink.waitFor();
            assert.doesNotMatch(await summary.innerText(), /Signature|Verified/i);
            for (const colorScheme of ["dark", "light"]) {
                await page.emulateMedia({ colorScheme });
                await page.locator(`html[data-theme="${colorScheme}"]`).waitFor();
                await page.mouse.move(0, 0);
                const color = (element) => element.evaluate((el) => getComputedStyle(el).color);
                const ink = await color(inspector);
                for (const card of [summaryLink, observerLink]) {
                    assert.equal(await color(card.locator(".node-reference-heading strong")), ink);
                    const arrow = await color(card.locator(".node-reference-arrow"));
                    const muted = await color(card.locator(".ks-public-key"));
                    assert.ok(arrow === ink || arrow === muted, `Expected neutral arrow: ${arrow}`);
                }
                const summaryBackground = await background(summaryLink);
                assert.equal(
                    summaryBackground,
                    colorScheme === "light" ? "rgb(243, 245, 247)" : "rgb(24, 24, 24)",
                );
                const nameSize = (card) =>
                    card
                        .locator(".node-reference-heading strong")
                        .evaluate((el) => parseFloat(getComputedStyle(el).fontSize));
                assert.ok((await nameSize(summaryLink)) > (await nameSize(observerLink)));
                const hasAvatarOutline = await summaryLink
                    .locator('[data-slot="avatar"]')
                    .evaluate((el) => {
                        const style = getComputedStyle(el);
                        return (
                            style.outlineStyle !== "none" &&
                            style.outlineColor !== "rgba(0, 0, 0, 0)"
                        );
                    });
                assert.equal(hasAvatarOutline, colorScheme === "light");
                const resting = await background(observerLink);
                await summaryLink.hover();
                const highlight = await background(summaryLink);
                assert.notEqual(highlight, summaryBackground);
                await observerLink.hover();
                assert.notEqual(await background(observerLink), resting);
                assert.equal(await background(observerLink), highlight);
                await page.mouse.move(0, 0);
                assert.equal(await background(observerLink), resting);
            }
            for (const [label, second] of [
                ["Server arrival", 5],
                ["Heard by observer", 4],
            ]) {
                const time = inspector.locator(`dt:text-is("${label}") + dd time`);
                assert.equal(await time.getAttribute("datetime"), at(second));
                assert.doesNotMatch(await time.innerText(), /2026|GMT|Unknown/);
                await time.hover();
                const hint = page.getByRole("tooltip").filter({ hasText: `16:00:0${second}` });
                await hint.waitFor();
                assert.match(await hint.innerText(), /2026.*GMT\+2/);
            }
            const viewPath = inspector.getByRole("button", { name: "View path on map" });
            const hop = inspector.getByRole("button", { name: /Inspect hop 1/ });
            await hop.click();
            const chooseWest = page.getByRole("radio", { name: /West relay/ });
            await chooseWest.click();
            await page.keyboard.press("Escape");
            await hideInspector.click();
            await page.getByRole("button", { name: "Show details" }).click();
            await inspector.getByRole("radio", { name: "Vertical path" }).click();
            const pin = inspector.getByRole("button", { name: /Focus hop 1 on map: West relay/ });
            await pin.click();
            await page.waitForFunction(
                () => window.workspaceMap?.getZoom() > 14 && !window.workspaceMap.isMoving(),
            );
            assert.ok(
                await page.evaluate(() => Math.abs(window.workspaceMap.getCenter().lng - 21) < 0.1),
            );
            assert.equal(new URL(page.url()).searchParams.get("node"), null);
            await page.goBack();
            await pin.waitFor();
            await viewPath.click();
            await page.getByRole("region", { name: "Map workspace" }).waitFor();
            const waitForWholePath = () =>
                page.waitForFunction(() => {
                    const map = window.workspaceMap;
                    return (
                        map?.loaded() &&
                        !map.isMoving() &&
                        map.getZoom() > 5 &&
                        map.getZoom() < 12 &&
                        map.getBounds().contains([21, 55]) &&
                        map.getBounds().contains([24, 55])
                    );
                });
            await waitForWholePath();
            const search = new URL(page.url()).searchParams;
            assert.equal(search.get("reception"), other);
            assert.equal(search.get("packetMode"), "receptions");
            assert.equal(Date.parse(search.get("from")), Date.parse(at(0)));
            assert.equal(Date.parse(search.get("to")), Date.parse(at(7)));
            for (const key of ["group", "path", "evidence", "inspect"]) assert.ok(!search.has(key));
            const mapUrl = page.url();
            const focusedAt = (longitude) =>
                page.waitForFunction((lng) => {
                    const map = window.workspaceMap;
                    return (
                        map &&
                        !map.isMoving() &&
                        map.getZoom() > 14 &&
                        Math.abs(map.getCenter().lng - lng) < 0.1
                    );
                }, longitude);
            await hop.click();
            await focusedAt(21);
            await page.getByRole("radio", { name: /Hilltop/ }).click();
            await focusedAt(24);
            await chooseWest.click();
            await focusedAt(21);
            await page.keyboard.press("Escape");
            assert.equal(page.url(), mapUrl);
            await inspector.getByRole("button", { name: "Focus path", exact: true }).click();
            await page.waitForFunction(() => {
                const map = window.workspaceMap;
                return (
                    !map.isMoving() &&
                    map.getBounds().contains([21, 55]) &&
                    map.getBounds().contains([24, 55])
                );
            });
            await page.goBack();
            await pin.waitFor();
            assert.equal(new URL(page.url()).searchParams.get("group"), group);
            await page.getByRole("separator", { name: "Resize reception details" }).press("End");
            await hop.click();
            await page.getByRole("button", { name: "Open Node overview for Hilltop" }).click();
            const nodeHeader = page
                .getByRole("region", { name: "Node overview", exact: true })
                .locator(".panel-header");
            assert.ok(
                await nodeHeader.evaluate(
                    (el) =>
                        el.scrollWidth <= el.clientWidth &&
                        el.querySelector(".panel-header-title").clientWidth > 0,
                ),
            );
            await nodeHeader.getByRole("button", { name: "Back to reception" }).click();
            await hop.and(page.locator(":focus")).waitFor();
            await pin.waitFor();
            const navigation = page.getByRole("navigation", { name: "Main navigation" });
            const groupedSearch = new URL(page.url()).searchParams;
            await navigation.getByRole("link", { name: "Map", exact: true }).click();
            await page.getByRole("region", { name: "What's active", exact: true }).waitFor();
            assert.deepEqual(new URL(page.url()).searchParams, groupedSearch);
            await navigation.getByRole("link", { name: "Packets", exact: true }).click();
            await pin.waitFor();
            await page.reload();
            const preferred = inspector.getByRole("button", {
                name: /Focus hop 1 on map: Hilltop/,
            });
            const override = async () => {
                await preferred.waitFor();
                await hop.click();
                await chooseWest.click();
                await page.keyboard.press("Escape");
                await pin.waitFor();
            };
            await override();
            const details = page.getByRole("region", { name: "Reception details", exact: true });
            await details.getByText("Load more receptions").click();
            await details.getByRole("button", { name: "Previous", exact: true }).click();
            await page.locator(`[data-overview-reception="${rx}"]`).waitFor();
            await details.getByRole("button", { name: "Next", exact: true }).click();
            await override();
            await page.getByRole("button", { name: "Back to group overview" }).click();
            await panel.locator('[aria-current="true"]').waitFor();
            await panel.locator('[aria-current="true"]').click();
            await override();
            await details.getByRole("button", { name: "Close reception details" }).click();
            await details.waitFor({ state: "hidden" });
            assert.equal(new URL(page.url()).searchParams.has("reception"), false);
            await row.click();
            await panel.getByRole("button", { name: /Open first reception in KUN/ }).click();
            await preferred.waitFor();
            const chat = {
                id: uuid(92),
                claimedSenderName: "Ieva",
                text: "Ieva: Relay check",
                channel: { id: uuid(93), name: "#test" },
            };
            groupPayload = {
                __typename: "GroupTextPayload",
                type: 5,
                channelHash: "d9",
                chatMessage: chat,
            };
            mappedReception.packet.payload = groupPayload;
            await page.goto(`${origin}/channels?channel=${chat.channel.id}&message=${chat.id}`);
            await panel.getByRole("button", { name: /Open first reception in KUN/ }).click();
            await override();
            await hop.click();
            await page.getByRole("button", { name: "Open Node overview for Hilltop" }).click();
            await page.getByRole("button", { name: "Back to reception" }).click();
            await hop.and(page.locator(":focus")).waitFor();
            const channelUrl = page.url();
            await pin.click();
            await focusedAt(21);
            assert.deepEqual(Object.fromEntries(new URL(page.url()).searchParams), {
                packetMode: "receptions",
                reception: other,
            });
            await page.goBack();
            await pin.waitFor();
            assert.equal(page.url(), channelUrl);
            await viewPath.click();
            await waitForWholePath();
            await page.goBack();
            await pin.waitFor();
            assert.equal(page.url(), channelUrl);
        } finally {
            mappedReception = undefined;
            groupPayload = payload;
            await page.evaluate(() => localStorage.removeItem("pulsas.pathMode"));
        }
    });
    await t.test(
        "the drilldown browses only the verified path and scope across pages",
        async () => {
            const details = page.getByRole("region", { name: "Reception details", exact: true });
            const previous = details.getByRole("button", { name: "Previous", exact: true });
            const next = details.getByRole("button", { name: "Next", exact: true });
            const location = () => new URL(page.url()).searchParams;
            const open = (id) =>
                page.goto(
                    `${origin}/packets?group=${group}&reception=${id}&inspect=reception&evidence=all`,
                );
            const start = requests.length;
            await open(other);
            await details.getByText("Load more receptions").click();
            await details.getByText("2 of 3", { exact: true }).waitFor();
            assert.equal(location().get("reception"), other);
            await next.click();
            await details.getByText("3 of 3", { exact: true }).waitFor();
            assert.equal(location().get("reception"), uuid(4));
            assert.equal(location().get("path"), "long");
            assert.equal(location().get("evidence"), "all");
            assert.ok(await next.isDisabled());
            await next.press("ArrowUp");
            await details.getByText("2 of 3", { exact: true }).waitFor();
            assert.equal(location().get("reception"), other);
            await open(rx);
            await details.getByText("1 of 3", { exact: true }).waitFor();
            const context = details.locator(".packets-path-browse");
            const position = context.getByText(/1 of 3 on this path/i);
            await position.waitFor();
            assert.deepEqual(
                await context
                    .getByRole("button")
                    .evaluateAll((buttons) => buttons.map((b) => b.getAttribute("aria-label"))),
                ["Previous", "Next"],
            );
            assert.ok(await context.evaluate((el) => el.scrollWidth <= el.clientWidth));
            assert.ok(await previous.isDisabled());
            failNextReception = true;
            try {
                await next.click();
                await details.getByRole("button", { name: /retry/i }).waitFor();
                assert.equal(location().get("reception"), rx);
            } finally {
                failNextReception = false;
            }
            await details.getByRole("button", { name: /retry/i }).click();
            await details.getByText("2 of 3", { exact: true }).waitFor();
            assert.equal(location().get("reception"), other);
            const pages = requests
                .slice(start)
                .filter((r) => r.operationName === "GroupReceptions" && !r.reception);
            assert.ok(pages.some((r) => r.after === "next-rx"));
            assert.ok(pages.every((r) => r.path === "long" && r.scope === "FULL"));
            try {
                await page.setViewportSize({ width: 360, height: 800 });
                const mobile = page.getByRole("dialog").locator(".packets-path-browse");
                await mobile.getByText(/2 of 3 on this path/i).waitFor();
                assert.ok(await mobile.evaluate((el) => el.scrollWidth <= el.clientWidth));
                const drawer = page.getByRole("dialog");
                const strip = await mobile.boundingBox();
                await drawer.getByRole("button", { name: "Previous", exact: true }).click();
                await mobile.getByText(/1 of 3 on this path/i).waitFor();
                assert.deepEqual(await mobile.boundingBox(), strip);
            } finally {
                await page.setViewportSize({ width: 1440, height: 900 });
            }
        },
    );
    await t.test("leaving the drilldown cancels a pending page step", async () => {
        const gate = Promise.withResolvers();
        await page.goto(
            `${origin}/packets?group=${group}&reception=${rx}&inspect=reception&path=long`,
        );
        const details = page.getByRole("region", { name: "Reception details", exact: true });
        await details.getByText("1 of 3", { exact: true }).waitFor();
        holdNextReception = gate.promise;
        try {
            const requested = page.waitForRequest(
                (request) =>
                    request.url() === `${origin}/graphql` &&
                    request.postDataJSON().variables?.after === "next-rx",
            );
            const next = details.getByRole("button", { name: "Next", exact: true });
            await next.press("ArrowDown");
            await requested;
            assert.equal(await next.getAttribute("aria-busy"), "true");
            assert.ok(await next.locator(".packets-path-spinner").isVisible());
            await details.getByRole("button", { name: "Back to group overview" }).click();
            await panel.waitFor();
        } finally {
            holdNextReception = undefined;
            gate.resolve();
        }
        await panel.locator('[aria-current="true"]').waitFor();
        const search = new URL(page.url()).searchParams;
        assert.equal(search.get("reception"), rx);
        assert.equal(search.get("inspect"), null);
    });
    await t.test("only a repeated prefix shows a warning callout in both themes", async () => {
        await page.goto(`${origin}/packets?group=${group}&path=third`);
        const warning = observations.getByRole("note", { name: "Warning" });
        const title = warning.getByText("Repeated prefix", { exact: true });
        const explanation =
            "The path may loop back to the same node, or different nodes may share this prefix.";
        await title.waitFor();
        assert.equal(await warning.innerText(), `Repeated prefix\n${explanation}`);
        const weight = (text) => text.evaluate((el) => Number(getComputedStyle(el).fontWeight));
        assert.ok((await weight(title)) > (await weight(warning.getByText(explanation))));
        await warning.locator('svg[aria-hidden="true"]').waitFor();
        assert.ok(
            await warning.evaluate((el) => {
                const style = getComputedStyle(el);
                return parseFloat(style.borderLeftWidth) > parseFloat(style.borderRightWidth);
            }),
        );
        const fills = new Set();
        for (const colorScheme of ["dark", "light"]) {
            await page.emulateMedia({ colorScheme });
            await page.locator(`html[data-theme="${colorScheme}"]`).waitFor();
            fills.add(await background(warning));
            assert.ok(await warning.evaluate((el) => el.scrollWidth <= el.clientWidth));
        }
        assert.equal(fills.size, 2);
        try {
            await page.setViewportSize({ width: 360, height: 800 });
            await page.getByRole("dialog").getByRole("note", { name: "Warning" }).waitFor();
            assert.ok(await warning.evaluate((el) => el.scrollWidth <= el.clientWidth));
        } finally {
            await page.setViewportSize({ width: 1440, height: 900 });
        }
        await shortPath.click();
        await warning.waitFor({ state: "hidden" });
    });
    await t.test("a cached parent group refreshes without flashing a status line", async () => {
        await page.goto(`${origin}/packets?packetMode=receptions&reception=${other}`);
        const details = page.getByRole("region", { name: "Reception details", exact: true });
        const parent = details.getByRole("region", { name: "Packet group", exact: true });
        await parent.getByText(/11 receptions/).waitFor();
        const height = (await parent.boundingBox()).height;
        const gate = Promise.withResolvers();
        try {
            holdParent = gate.promise;
            updated = 1;
            const refresh = page.waitForRequest(
                (request) =>
                    request.url() === `${origin}/graphql` &&
                    request.postDataJSON().operationName === "PacketGroup",
            );
            await table.locator(`[data-reception-id="${rx}"]`).press("Enter");
            await refresh;
            await details.locator(`[data-overview-reception="${rx}"]`).waitFor();
            await parent.getByText(/11 receptions/).waitFor();
            assert.equal((await parent.boundingBox()).height, height);
            const status = parent.getByRole("status");
            assert.match(await status.textContent(), /Refreshing parent group/);
            assert.ok(await status.evaluate((el) => getComputedStyle(el).clipPath !== "none"));
            gate.resolve();
            await parent.getByText(/12 receptions/).waitFor();
        } finally {
            gate.resolve();
            holdParent = undefined;
            updated = 0;
        }
    });
    await t.test(
        "excluded prefixes retain the wire route and signed advert, never candidate actions",
        async () => {
            const selected = hearing(other, [{ prefix: "a1" }, { prefix: "a1" }]);
            try {
                for (const historical of [false, true]) {
                    minimumHopPrefixBytes = historical ? 2 : 1;
                    mappedReception = {
                        ...selected,
                        pathAssessment: {
                            pathKind: "FLOOD_HISTORY",
                            status: historical ? "RESOLVED" : "POLICY_EXCLUDED",
                            hops: selected.packet.pathHops.map(({ prefix }, position) => ({
                                position,
                                width: 1,
                                prefix,
                                outcome: historical ? "RESOLVED" : "POLICY_EXCLUDED",
                                selectedCandidate: historical ? { nodeId: relay.id } : null,
                                preferredCandidate: historical
                                    ? { publicKey: relay.publicKey }
                                    : null,
                            })),
                        },
                    };
                    const start = requests.length;
                    await page.goto(`${origin}/packets?packetMode=receptions&reception=${other}`);
                    const inspector = page.locator(`[data-overview-reception="${other}"]`);
                    const path = inspector.getByRole("region", { name: "Path", exact: true });
                    await path.getByText(/Excluded by policy: these prefixes/).waitFor();
                    assert.match(await path.innerText(), /2 hops/);
                    assert.match(await path.innerText(), /Prefix width 1 byte/);
                    assert.deepEqual(await path.locator(".ks-hop-prefix").allTextContents(), [
                        "a1",
                        "a1",
                    ]);
                    await inspector
                        .getByRole("region", { name: "Summary", exact: true })
                        .locator(`a[href="/nodes/${advertiser.id}"]`)
                        .waitFor();
                    const result = await page.evaluate(async () => {
                        const { agent } = await import("/tests/app-agent.mjs");
                        const hop = agent
                            .snapshot()
                            .find(
                                (item) =>
                                    item.component === "button" &&
                                    /Inspect hop 1.*Excluded by policy/.test(item.label),
                            );
                        return hop && agent.act({ steps: [{ ref: hop.ref, action: "press" }] });
                    });
                    assert.ok(result?.ok, result?.error?.message);
                    const picker = page.getByRole("dialog", { name: /^Hop 1/ });
                    await picker.getByText(/too short for hop matching/).waitFor();
                    assert.equal(await picker.getByRole("radio").count(), 0);
                    assert.equal(
                        await picker.getByRole("button", { name: /Evidence|Open Node/ }).count(),
                        0,
                    );
                    await page.keyboard.press("Escape");
                    assert.ok(
                        !requests
                            .slice(start)
                            .some(({ operationName }) => operationName === "PacketPathCandidates"),
                    );
                }
            } finally {
                mappedReception = undefined;
                minimumHopPrefixBytes = 1;
            }
        },
    );
    await t.test("an empty direct route only reports that no hops remain", async () => {
        const selected = hearing(other);
        mappedReception = {
            ...selected,
            packet: { ...selected.packet, routeType: "DIRECT", pathHops: [] },
            pathAssessment: {
                pathKind: "DIRECT_REMAINING_ROUTE",
                status: "UNSUPPORTED_DIRECT_ASSESSMENT",
                hops: [],
            },
        };
        try {
            await page.goto(`${origin}/packets?packetMode=receptions&reception=${other}`);
            const route = page.getByRole("region", { name: "Path", exact: true });
            assert.equal((await route.innerText()).replace(/\s+/g, " "), "Path No remaining hops");
        } finally {
            mappedReception = undefined;
        }
    });
    await t.test("unassessed prefixes do not imply an empty or unsupported path", async () => {
        const selected = hearing(other);
        mappedReception = {
            ...selected,
            packet: { ...selected.packet, pathHops: [{ prefix: "a1" }] },
        };
        try {
            await page.goto(`${origin}/packets?packetMode=receptions&reception=${other}`);
            const route = page.getByRole("region", { name: "Path", exact: true });
            await route.getByText("a1", { exact: true }).waitFor();
            assert.doesNotMatch(
                await route.innerText(),
                /no hops|not supported|path unavailable|no assessment|assessed/i,
            );
        } finally {
            mappedReception = undefined;
        }
    });
    await t.test(
        "group transport adapts to the space left by Scope without moving the row",
        async () => {
            const routing = panel.locator(".group-routing");
            const label = routing.locator(".ks-route-label");
            const grip = page.getByRole("separator", { name: "Resize group overview" });
            try {
                await page.goto(`${origin}/packets?group=${group}`);
                await shortPath.waitFor();
                await page.evaluate(() => document.fonts.ready.then(() => true));
                assert.equal(await label.innerText(), "Transport Flood");
                const height = (await routing.boundingBox()).height;
                scopeName = "#the-western-baltics-extra-long";
                await page.reload();
                await shortPath.waitFor();
                for (const width of ["End", "Home"]) {
                    await grip.press(width);
                    assert.equal(await label.innerText(), "T-Flood");
                    const transport = await label.boundingBox();
                    const scope = await routing.locator(".group-scope").boundingBox();
                    assert.ok(transport.x + transport.width < scope.x);
                    assert.equal((await routing.boundingBox()).height, height);
                    assert.ok(await routing.evaluate((el) => el.scrollWidth <= el.clientWidth));
                }
            } finally {
                scopeName = "#lt";
            }
        },
    );
    await t.test("Last heard and regional offsets start at First heard", async () => {
        const times = panel.locator(".group-arrivals time");
        const regionalTimes = panel.getByRole("region", { name: "Regions" }).locator("time");
        try {
            lastArrival = "2026-11-20T14:00:02.201Z";
            await page.goto(`${origin}/packets?group=${group}`);
            await shortPath.waitFor();
            assert.deepEqual(await times.allInnerTexts(), ["1m ago", "+201ms"]);
            assert.deepEqual(await regionalTimes.allInnerTexts(), ["1m ago", "+201ms"]);
            assert.equal(await times.last().getAttribute("datetime"), lastArrival);
            lastArrival = at(2);
            await page.reload();
            await shortPath.waitFor();
            assert.deepEqual(await times.allInnerTexts(), ["1m ago", "+0ms"]);
            assert.deepEqual(await regionalTimes.allInnerTexts(), ["1m ago", "+0ms"]);
        } finally {
            lastArrival = undefined;
        }
    });
    await t.test(
        "unverified adverts show the signature warning and never link to the advertised node",
        async () => {
            try {
                groupPayload = {
                    ...payload,
                    name: "LT-KM Panerys C14A",
                    signatureStatus: "NOT_CHECKED",
                };
                await page.goto(`${origin}/packets?group=${group}`);
                await shortPath.waitFor();
                assert.equal(
                    await panel.locator('[data-packet-type="0x04"]').innerText(),
                    "Node advert",
                );
                assert.equal(await row.locator('[data-packet-type="0x04"]').innerText(), "Advert");
                const summary = panel.getByRole("region", { name: "Summary" });
                await summary.getByText("PC", { exact: true }).waitFor();
                await summary.getByText("a1eeee..eeeeee", { exact: true }).waitFor();
                assert.match(await summary.innerText(), /Signature\s*:?\s*Not checked/i);
                assert.equal(await summary.getByRole("link").count(), 0);
                assert.equal(await summary.locator('[data-glyph="arrow-up-right"]').count(), 0);
                groupPayload = {
                    ...groupPayload,
                    name: null,
                    publicKey: null,
                    signatureStatus: "MALFORMED",
                };
                await page.reload();
                await shortPath.waitFor();
                await summary.locator(".ks-role-badge").filter({ hasText: "Repeater" }).waitFor();
                assert.match(await summary.innerText(), /Signature\s*:?\s*Malformed/i);
                assert.equal(await summary.getByRole("link").count(), 0);
                assert.equal(await summary.locator(".ks-public-key").count(), 0);
                const selected = hearing(other);
                mappedReception = {
                    ...selected,
                    packet: {
                        ...selected.packet,
                        payload: { ...payload, signatureStatus: "INVALID_SIGNATURE" },
                    },
                };
                await page.goto(`${origin}/packets?packetMode=receptions&reception=${other}`);
                const details = page.locator(`[data-overview-reception="${other}"]`);
                const advert = details.getByRole("region", { name: "Summary", exact: true });
                assert.match(await advert.innerText(), /Signature\s*:?\s*Invalid signature/i);
                assert.equal(await advert.getByRole("link").count(), 0);
            } finally {
                mappedReception = undefined;
                groupPayload = payload;
            }
        },
    );
    await t.test(
        "switching groups renders the final Summary and reserves evidence rows",
        async () => {
            const chat = {
                id: uuid(92),
                claimedSenderName: "Rūta",
                text: "Rūta: Labas vakaras! Can anyone hear me? (6c7c01b881bdc5b2)",
                channel: { id: uuid(93), name: "#test" },
            };
            adjacentGroup = {
                id: uuid(11),
                displayAlias: "G-00000011",
                payloadType: "GROUP_TEXT",
                payload: {
                    __typename: "GroupTextPayload",
                    type: 5,
                    channelHash: "d9",
                    chatMessage: chat,
                },
            };
            try {
                await page.goto(`${origin}/packets`);
                await row.waitFor();
                const chatRow = table.locator(`tr[data-reception-id="${adjacentGroup.id}"]`);
                const chatSummary = chatRow.locator(".packet-reception-summary").first();
                assert.equal(await chatSummary.getAttribute("title"), `#test ${chat.text}`);
                const checkSummaryAlignment = async () => {
                    assert.equal((await chatRow.boundingBox()).height, 40);
                    for (const [badge, text] of [
                        [".packet-advert-summary .ks-role-badge", ".packet-advert-name"],
                        [".packet-channel-badge", ".packet-chat-sender"],
                    ]) {
                        const badgeBox = await table.locator(badge).boundingBox();
                        const textBox = await table.locator(text).boundingBox();
                        const delta =
                            badgeBox.y + badgeBox.height / 2 - (textBox.y + textBox.height / 2);
                        assert.ok(Math.abs(delta) < 1, `${badge} is off center by ${delta}px`);
                    }
                };
                await page.evaluate(() => document.fonts.ready.then(() => true));
                await checkSummaryAlignment();
                const summary = panel.getByRole("region", { name: "Summary" });
                const snapshot = async () => ({
                    text: await summary.innerText(),
                    bounds: await summary.boundingBox(),
                    href: await summary.getByRole("link").getAttribute("href"),
                    regions: (await panel.getByRole("region", { name: "Regions" }).boundingBox()).y,
                    observations: (await observations.boundingBox()).y,
                });
                for (const id of [group, adjacentGroup.id, group]) {
                    const gate = Promise.withResolvers();
                    holdOverview = gate.promise;
                    const requested = page.waitForRequest((request) => {
                        if (request.url() !== `${origin}/graphql`) return false;
                        const { operationName, variables } = request.postDataJSON();
                        return operationName === "GroupOverview" && variables.id === id;
                    });
                    let before;
                    try {
                        await page.locator(`tr[data-reception-id="${id}"]`).click();
                        await requested;
                        await page.locator(`[data-overview-group="${id}"]`).waitFor();
                        before = await snapshot();
                        assert.equal(
                            before.href,
                            id === group
                                ? `/nodes/${advertiser.id}`
                                : `/channels?channel=${chat.channel.id}&message=${chat.id}`,
                        );
                        assert.match(
                            before.text,
                            id === group ? /a1eeee\.\.eeeeee/ : /Labas vakaras!/,
                        );
                    } finally {
                        gate.resolve();
                        holdOverview = undefined;
                    }
                    await shortPath.waitFor();
                    await panel
                        .getByText(/Refreshing (paths|regions)…/)
                        .first()
                        .waitFor({ state: "detached" });
                    assert.deepEqual(await snapshot(), before);
                    await checkSummaryAlignment();
                }
            } finally {
                adjacentGroup = undefined;
            }
        },
    );
    await t.test("group chat links select the decoded message, never a hash match", async () => {
        const body = "Ready at the station (6c7c01b881bdc5b2)";
        const chat = {
            id: uuid(92),
            claimedSenderName: "Ąžuolas",
            text: `Ąžuolas: ${body}`,
            channel: { id: uuid(93), name: "#test" },
        };
        const url = `${origin}/packets?group=${group}`;
        try {
            groupPayload = {
                __typename: "GroupTextPayload",
                type: 5,
                channelHash: "d9",
                chatMessage: null,
            };
            await page.goto(url);
            await shortPath.waitFor();
            await panel
                .locator('[data-tone="amber"]')
                .filter({ hasText: "Channel hash d9" })
                .waitFor();
            assert.equal(await panel.locator('a[href^="/channels"]').count(), 0);
            groupPayload = { ...groupPayload, chatMessage: chat };
            await page.reload();
            const preview = row.getByText(`#test ${chat.text}`, { exact: true });
            await preview.waitFor();
            assert.equal(await preview.getAttribute("title"), `#test ${chat.text}`);
            const channel = preview.getByText("#test", { exact: true });
            assert.equal(await channel.getAttribute("data-tone"), "blue");
            const compactType = row.locator('[data-packet-type="0x05"]');
            const fullType = panel.locator('[data-packet-type="0x05"]');
            assert.equal(await compactType.innerText(), "Text");
            assert.equal(await fullType.innerText(), "Group text");
            assert.equal(
                await fullType.getAttribute("data-tone"),
                await compactType.getAttribute("data-tone"),
            );
            assert.ok(await fullType.locator('[data-glyph="users"]').isVisible());
            const resize = page.getByRole("separator", { name: "Resize group overview" });
            await resize.press("End");
            await checkIdentityLine();
            await resize.press("Home");
            assert.equal(
                await channel.evaluate((badge) => getComputedStyle(badge).borderWidth),
                "0px",
            );
            await panel.getByText(body, { exact: true }).waitFor();
            await panel.getByText(chat.claimedSenderName, { exact: true }).waitFor();
            assert.doesNotMatch(await panel.innerText(), /Claimed sender|Ąžuolas:/i);
            const evidenceRequest = page.waitForRequest(
                (request) =>
                    request.url() === `${origin}/graphql` &&
                    request.postDataJSON().query.startsWith("query MessageGroup("),
            );
            await panel.locator('a[href^="/channels"]').click();
            await page.waitForURL(
                (url) =>
                    url.pathname === "/channels" &&
                    url.searchParams.get("channel") === chat.channel.id &&
                    url.searchParams.get("message") === chat.id,
            );
            await page.locator(`[data-message-id="${chat.id}"] [aria-expanded="true"]`).waitFor();
            await panel.getByText(chat.text, { exact: true }).waitFor();
            assert.equal((await evidenceRequest).postDataJSON().variables.id, chat.id);
            assert.equal(await panel.getAttribute("data-overview-group"), group);
            const kun = panel.getByRole("button", { name: /Open first reception in KUN/ });
            await kun.click();
            await page.locator(`[data-overview-reception="${other}"]`).waitFor();
            assert.equal(new URL(page.url()).searchParams.get("message"), chat.id);
            await page.getByRole("button", { name: "Back to group overview" }).click();
            await kun.and(page.locator(":focus")).waitFor();
            await panel.getByText("View on map").click();
            await page.getByRole("region", { name: "Map workspace" }).waitFor();
            assert.deepEqual(Object.fromEntries(new URL(page.url()).searchParams), {
                group,
                evidence: "all",
            });
            await page.goBack();
            await kun.waitFor();
        } finally {
            groupPayload = payload;
        }
    });
    await t.test(
        "bounded history and selected evidence are snapshots until explicitly reopened",
        async () => {
            await page.goto(
                `${origin}/packets?group=${group}&from=${at(0)}&to=${at(7)}&evidence=all`,
            );
            await shortPath.waitFor();
            const beforeRange = requests.length;
            updated = 1;
            await assertNoGroupReads(beforeRange);
            await row.getByText("3/4").waitFor();
            await reopen();
            await regionTotal(12).waitFor();
            await row.getByText("3/5").waitFor();
            assert.ok(
                requests
                    .slice(beforeRange)
                    .some((r) => r.operationName === "GroupOverview" && r.scope === "FULL"),
            );
            assert.ok(
                !requests.slice(beforeRange).some((r) => r.operationName === "PacketGroupHistory"),
            );
        },
    );
    updated = 0;
    const scroll = page.locator("[data-packet-table-scroll]");
    const bottom = () =>
        scroll.evaluate((el) => {
            el.scrollTop = el.scrollHeight;
        });
    const waitCount = (minimum) =>
        page.waitForFunction(
            (count) =>
                Number(
                    document
                        .querySelector("[data-packet-table-scroll] table")
                        ?.getAttribute("aria-rowcount"),
                ) > count,
            minimum,
        );
    await t.test("jumping from group history keeps the selected group open", async () => {
        offPage = true;
        try {
            await page.goto(`${origin}/packets?group=${group}`);
            await row.waitFor();
            await shortPath.waitFor();
            await page.locator(`[data-reception-id="${standalone}"]`).waitFor();
            const jump = page.getByRole("button", { name: "Jump to start" });
            await jump.click();
            await jump.waitFor({ state: "hidden" });
            await row.waitFor({ state: "detached" });
            assert.ok(await shortPath.isVisible());
            assert.equal(new URL(page.url()).searchParams.get("group"), group);
            send({ ...lateStandalone, arrivedAt: at(9) });
            await page.locator(`[data-reception-id="${lateStandalone.id}"]`).waitFor();
            assert.equal(await scroll.evaluate((el) => el.scrollTop), 0);
        } finally {
            offPage = false;
        }
    });
    await t.test("only changed group values pulse on desktop and mobile", async () => {
        const pulses = () =>
            row.evaluate((el) =>
                el
                    .getAnimations({ subtree: true })
                    .filter((a) => a.id.startsWith("packet-group-"))
                    .map((a) => (a.effect.target === el ? "row" : a.effect.target.className)),
            );
        try {
            await page.emulateMedia({ reducedMotion: "no-preference" });
            for (const width of [1440, 390]) {
                await page.setViewportSize({ width, height: 900 });
                updated = 0;
                await page.goto(`${origin}/packets`);
                await row.getByText("3/4", { exact: true }).waitFor();
                assert.deepEqual(await pulses(), []);
                send({ ...hearing(uuid(7073)), arrivedAt: at(1) });
                await row.locator(`time[datetime="${at(1)}"]`).waitFor();
                const active = await pulses();
                assert.ok(active.includes("row"));
                assert.ok(active.includes("packet-reception-age"));
                assert.ok(!active.includes("packet-group-paths"));
                assert.ok(!active.includes("packet-group-observers"));
                // Seek into the hold and fade instead of racing the browser's frame clock.
                const original = await row.evaluateHandle((el) =>
                    el
                        .getAnimations({ subtree: true })
                        .filter((a) => a.id.startsWith("packet-group-")),
                );
                for (const [elapsed, expected, arrivedAt] of [
                    [500, 225, at(0)],
                    [800, 100, sequenceTime(-1)],
                ]) {
                    await original.evaluate((animations, elapsed) => {
                        for (const animation of animations) {
                            animation.pause();
                            animation.currentTime = elapsed;
                        }
                    }, elapsed);
                    send({ ...hearing(uuid(7100 + elapsed)), arrivedAt });
                    await row.locator(`time[datetime="${arrivedAt}"]`).waitFor();
                    assert.deepEqual(await pulses(), active);
                    assert.ok(
                        await original.evaluate(
                            (animations, expected) =>
                                animations.every(
                                    (a) => a.playState === "paused" && a.currentTime === expected,
                                ),
                            expected,
                        ),
                    );
                }
                await original.evaluate((animations) => animations.forEach((a) => a.play()));
                await original.dispose();
                await row.evaluate((el) =>
                    Promise.all(el.getAnimations({ subtree: true }).map((a) => a.finished)),
                );
                assert.deepEqual(await pulses(), []);
            }
        } finally {
            updated = 0;
            await page.emulateMedia({ reducedMotion: "reduce" });
            await page.setViewportSize({ width: 1440, height: 900 });
        }
    });
    await t.test("a new packet separates pauses, repeated toggles do not", async () => {
        await page.goto(`${origin}/packets`);
        await row.waitFor();
        const toggle = page.getByRole("button", { name: /^Live updates/ });
        const pauses = scroll.locator('[data-feed-status="paused"] time');
        const first = new Date("2026-11-20T14:01:03Z");
        const later = new Date("2026-11-20T14:01:05Z");
        try {
            await toggle.click();
            await toggle.click();
            await page.clock.setFixedTime(later);
            await toggle.click();
            assert.equal(await pauses.getAttribute("datetime"), first.toISOString());
            await toggle.click();
            send({ ...lateStandalone, arrivedAt: at(9) });
            await scroll.locator(`[data-reception-id="${lateStandalone.id}"]`).waitFor();
            await toggle.click();
            assert.deepEqual(await pauses.evaluateAll((times) => times.map((t) => t.dateTime)), [
                later.toISOString(),
                first.toISOString(),
            ]);
        } finally {
            await page.clock.setFixedTime(first);
        }
    });
    await t.test(
        "a processed reception fills its existing group summary without a read",
        async () => {
            missingHistoryPayload = true;
            try {
                await page.goto(`${origin}/packets`);
                await row.getByText("Summary unavailable", { exact: true }).waitFor();
                const start = requests.length;
                send(hearing(rx));
                await row.getByText(payload.name, { exact: true }).waitFor();
                assert.equal(await row.count(), 1);
                await row.getByText("3/4", { exact: true }).waitFor();
                await assertNoGroupReads(start);
            } finally {
                missingHistoryPayload = false;
            }
        },
    );
    await t.test("a busy group updates after resume without backend reads", async () => {
        await page.goto(`${origin}/packets`);
        await row.getByText("3/4", { exact: true }).waitFor();
        const toggle = page.getByRole("button", { name: /^Live updates/ });
        const start = requests.length;
        await toggle.click();
        await page.locator('[data-feed-status="paused"]').waitFor();
        send(hearing(uuid(7070)));
        await waitForLive(uuid(7070));
        await toggle.click();
        await page.locator('[data-feed-status="resumed"]').waitFor();
        send({ ...hearing(uuid(7071)), arrivedAt: at(8) });
        send({ ...hearing(uuid(7072)), arrivedAt: at(0) });
        await row.locator(`time[datetime="${at(0)}"]`).waitFor();
        assert.equal(await row.evaluate((el) => el.getAnimations({ subtree: true }).length), 0);
        await assertNoGroupReads(start);
    });
    await t.test("after a pause even a burst admits only newly heard group IDs", async () => {
        sequence = [1000, 999];
        await page.goto(`${origin}/packets`);
        await waitCount(2);
        const toggle = page.getByRole("button", { name: /^Live updates/ });
        const start = requests.length;
        await toggle.click();
        send({ ...hearing(uuid(8000)), sharedPayloadId: uuid(1001) });
        await waitForLive(uuid(8000));
        await toggle.click();
        await page.locator('[data-feed-status="resumed"]').waitFor();
        await page.locator('[data-feed-status="paused"]').waitFor();
        for (let i = 1; i <= 66; i++) {
            send({
                ...hearing(uuid(8000 + i)),
                sharedPayloadId: uuid(1001 + i),
                arrivedAt: sequenceTime(1001 + i),
            });
        }
        await waitForLive(uuid(8066));
        send({ ...lateStandalone, arrivedAt: sequenceTime(1068) });
        await waitForLive(lateStandalone.id);
        await waitCount(71);
        await page.locator(`[data-reception-id="${lateStandalone.id}"]`).waitFor();
        await assertNoGroupReads(start);
        assert.equal(
            await page.locator("[data-packet-table-scroll] table").getAttribute("aria-rowcount"),
            "72",
        );
        await bottom();
        await page.locator(`[data-reception-id="${uuid(999)}"]`).waitFor();
        assert.equal(await page.locator(`[data-reception-id="${uuid(1001)}"]`).count(), 0);
        await page.getByRole("button", { name: "Jump to start" }).waitFor();
        const jump = await page.evaluate(async () => {
            const { agent } = await import("/tests/app-agent.mjs");
            return agent.act({ steps: [{ ref: "Jump to start", action: "press" }] });
        });
        assert.ok(jump.ok);
        await page.locator(`[data-reception-id="${lateStandalone.id}"]`).waitFor();
        assert.equal(await scroll.evaluate((el) => el.scrollTop), 0);
    });
    await t.test("arrivals leave search pagination alone", async () => {
        sequence = Array.from({ length: 96 }, (_, index) => 1000 - index);
        await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
        await waitCount(32);
        const gate = Promise.withResolvers();
        holdHistory = gate.promise;
        const start = requests.length;
        send(hearing(uuid(7010)));
        await waitForLive(uuid(7010));
        await assertNoGroupReads(start);
        await bottom();
        const older = page.getByRole("button", { name: "Load older groups" });
        await older.waitFor();
        assert.ok(await older.isDisabled());
        gate.resolve();
        await waitCount(64);
        await older.evaluate((button) => button.click());
        await waitCount(96);
    });
    await t.test(
        "mobile scrolling after live traffic loads the next search page once",
        async () => {
            await page.setViewportSize({ width: 390, height: 844 });
            const gate = Promise.withResolvers();
            try {
                await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
                const cards = page.locator("[data-packet-cards-scroll]");
                await cards.locator("[data-reception-id]").first().waitFor();
                const start = requests.length;
                holdHistory = gate.promise;
                send(hearing(uuid(7011)));
                await waitForLive(uuid(7011));
                await cards.evaluate((el) => {
                    el.scrollTop = el.scrollHeight;
                });
                const older = page.getByRole("button", { name: "Load older groups" });
                await older.waitFor();
                assert.ok(await older.isDisabled());
                gate.resolve();
                await cards.locator(`[data-reception-id="${uuid(937)}"]`).waitFor();
                assert.equal(requests.slice(start).filter((r) => r.after === "969").length, 1);
            } finally {
                gate.resolve();
                await page.setViewportSize({ width: 1440, height: 900 });
            }
        },
    );
    await t.test(
        "a search result stays selected and focused until an explicit new search",
        async () => {
            sequence = Array.from({ length: 64 }, (_, index) => 64 - index);
            await page.goto(`${origin}/packets?packetSearch=abcdefgh`);
            await waitCount(32);
            await bottom();
            await waitCount(64);
            await scroll.evaluate((el) => {
                el.scrollTop = 46 * 40;
            });
            await row.click();
            await panel.waitFor();
            await row.focus();
            const y = (await row.boundingBox()).y;
            const start = requests.length;
            sequence.unshift(...Array.from({ length: 24 }, (_, i) => 88 - i));
            send({ ...hearing(uuid(7020)), sharedPayloadId: uuid(88) });
            await waitForLive(uuid(7020));
            await assertNoGroupReads(start);
            assert.equal((await row.boundingBox()).y, y);
            assert.equal(new URL(page.url()).searchParams.get("group"), group);
            assert.ok(!requests.slice(start).some((r) => r.aroundReceptionId));
            assert.ok(await row.evaluate((el) => el === document.activeElement));
            sequence = sequence.filter((n) => n !== 10);
            absentOverview = true;
            await page.getByRole("searchbox", { name: /^Search packets/ }).press("Enter");
            await page.getByText("No group matches this selection.").waitFor();
            assert.equal(await row.count(), 0);
            absentOverview = false;
        },
    );
    await t.test(
        "a standalone arrival inside the second page retains focus and scroll",
        async () => {
            sequence = Array.from({ length: 96 }, (_, index) => 1000 - index);
            await page.goto(`${origin}/packets`);
            await waitCount(32);
            await bottom();
            await waitCount(64);
            await bottom();
            await waitCount(96);
            await scroll.evaluate((el) => {
                el.scrollTop = 46 * 40;
            });
            const readingRow = page.locator(`[data-reception-id="${uuid(950)}"]`);
            await readingRow.focus();
            const readingY = (await readingRow.boundingBox()).y;
            const beforeStandalone = requests.length;
            sequence.splice(sequence.indexOf(956), 0, 956.5);
            send(lateStandalone);
            await waitForLive(lateStandalone.id);
            await advanceReconciliation();
            const failureRow = page.locator(`[data-reception-id="${lateStandalone.id}"]`);
            await failureRow.waitFor();
            assert.equal(await failureRow.getAttribute("aria-rowindex"), "46");
            assert.equal(await readingRow.getAttribute("aria-rowindex"), "53");
            assert.ok(await readingRow.evaluate((el) => el === document.activeElement));
            assert.equal((await readingRow.boundingBox()).y, readingY);
            assert.ok(
                !requests
                    .slice(beforeStandalone)
                    .some((r) => r.operationName === "PacketGroupHistory"),
            );
        },
    );
    sequence = undefined;
    for (const state of ["pending", "failed", "cached"]) {
        await t.test(`confirmed group absence overrides ${state} membership`, async () => {
            const gate = Promise.withResolvers();
            const overview = Promise.withResolvers();
            holdOverview = overview.promise;
            holdMembership = state === "pending" ? gate.promise : undefined;
            failMembership = state === "failed";
            absentOverview = true;
            const membership = (request) =>
                request.url() === `${origin}/graphql` &&
                request.postDataJSON().operationName === "GroupReceptions" &&
                !!request.postDataJSON().variables.reception;
            const ready =
                state === "pending"
                    ? page.waitForRequest(membership)
                    : page.waitForResponse((response) => membership(response.request()));
            await page.goto(`${origin}/packets?group=${group}&reception=${rx}`);
            await ready;
            overview.resolve();
            await page.getByText("No group matches this selection.").waitFor();
            try {
                await mode.getByRole("radio", { name: "Receptions" }).click();
                await page.waitForURL(
                    (url) => url.searchParams.get("packetMode") === "receptions",
                    { timeout: 2000 },
                );
                assert.equal(new URL(page.url()).searchParams.has("reception"), false);
            } finally {
                gate.resolve();
                failMembership = absentOverview = false;
            }
        });
    }
    await t.test(
        "excluded arrivals cannot refresh selected evidence or search history",
        async () => {
            const params = new URLSearchParams({
                group,
                packetSearch: "abcdefgh",
                observerIds: JSON.stringify([observer.id]),
                regionCodes: JSON.stringify(["VNO"]),
                packetTypes: JSON.stringify(["ADVERT"]),
            });
            await page.goto(`${origin}/packets?${params}`);
            await panel.waitFor();
            await row.waitFor();
            const start = requests.length;
            send({ ...hearing(uuid(7030)), observer: { id: uuid(42) }, sharedPayloadId: uuid(87) });
            send({
                ...hearing(uuid(7033)),
                packet: { ...hearing(rx).packet, payload: { __typename: "TracePayload", type: 9 } },
                sharedPayloadId: uuid(88),
            });
            send({ ...hearing(uuid(7031)), region: { code: "KUN" } });
            await waitForLive(uuid(7031));
            send({ ...hearing(uuid(7032)), packet: { ...hearing(rx).packet, payload: null } });
            await waitForLive(uuid(7032));
            await assertNoGroupReads(start);
        },
    );
    await t.test(
        "a typed group nonmatch permits switching without a selected reception",
        async () => {
            revoked = true;
            await page.goto(
                `${origin}/packets?group=${group}&reception=${rx}&packetSearch=excluded`,
            );
            await page.getByText("No group matches this selection.").waitFor();
            await mode.getByRole("radio", { name: "Receptions" }).click();
            await page.waitForURL(
                (url) =>
                    url.searchParams.get("packetMode") === "receptions" &&
                    !url.searchParams.has("reception"),
            );
            await page.locator(`[data-reception-id="${other}"]`).waitFor();
        },
    );
    revoked = false;
    const defaultStart = requests.length;
    await page.goto(`${origin}/packets?regionCodes=${encodeURIComponent('["VNO","KUN"]')}`);
    await row.getByText("3/4", { exact: true }).waitFor();
    assert.ok(!requests.slice(defaultStart).some((r) => r.operationName === "PacketHistory"));
    send({ ...lateStandalone, region: { code: "OUT" } });
    await waitForLive(lateStandalone.id);
    assert.equal(await page.locator(`[data-reception-id="${lateStandalone.id}"]`).count(), 0);
    const transportSize = () =>
        row.locator(".ks-route-badge code").evaluate((el) => {
            const cell = el.closest("td");
            return {
                width: cell.getBoundingClientRect().width,
                right: cell.getBoundingClientRect().right - el.getBoundingClientRect().right,
                fits: el.scrollWidth <= el.clientWidth,
            };
        });
    await page.evaluate(() => document.fonts.ready.then(() => true));
    const compact = await transportSize();
    assert.ok(compact.fits && compact.right < 18, JSON.stringify(compact));
    await page.locator("[data-histogram-bucket]").first().waitFor();
    scopeName = "#baltics";
    for (const [view, target, operation] of [
        ["Receptions", rx, "PacketHistory"],
        ["Groups", group, "PacketGroupHistory"],
    ]) {
        const gate = Promise.withResolvers();
        const chart = Promise.withResolvers();
        holdHistory = gate.promise;
        holdHistogram = chart.promise;
        const requested = page.waitForRequest(
            (request) =>
                request.url() === `${origin}/graphql` &&
                request.postDataJSON()?.operationName === operation,
        );
        await mode.getByRole("radio", { name: view, exact: true }).click();
        await requested;
        const outgoing = view === "Receptions" ? "Groups" : "Receptions";
        const paintedRows = await page.evaluate(async () => {
            await new Promise((resolve) =>
                requestAnimationFrame(() => requestAnimationFrame(resolve)),
            );
            return [
                ...document.querySelectorAll("[data-packet-table-scroll] tr[data-reception-id]"),
            ]
                .filter(
                    (el) =>
                        el.checkVisibility() &&
                        el.closest("[inert]") &&
                        el.closest('[aria-busy="true"]'),
                )
                .map((el) => el.dataset.receptionId);
        });
        gate.resolve();
        assert.ok(
            paintedRows.includes(view === "Receptions" ? group : rx),
            `Expected visible, inactive ${outgoing} rows while switching to ${view}`,
        );
        await table.locator(`[data-reception-id="${target}"]`).waitFor();
        const chartVisible = await page.locator("[data-histogram-bucket]").first().isVisible();
        const measure = await page.locator(".time-histogram figcaption").first().textContent();
        chart.resolve();
        assert.ok(chartVisible, `Blank histogram while switching to ${view}`);
        assert.ok(measure.startsWith(`${outgoing} over time`), measure);
        await page
            .locator("figcaption")
            .filter({ hasText: `${view} over time` })
            .waitFor({ state: "attached" });
    }
    const expanded = await transportSize();
    t.diagnostic(JSON.stringify({ compact, expanded }));
    assert.ok(!expanded.fits && expanded.width > compact.width);
    const checkColumns = async (stacked) => {
        const headers = [
            "Code",
            ...(stacked ? ["TypeTransport"] : ["Type", "Transport"]),
            "Summary",
            "Regions",
            "Obs",
            "Paths",
            "First heard",
        ];
        await table.locator(`thead th:nth-child(${headers.length}):last-child`).waitFor();
        assert.deepEqual(await table.locator("thead th").allTextContents(), headers);
        const cells = row.locator("td");
        assert.equal(await cells.count(), headers.length);
        const transport = row.locator(".ks-route-badge");
        assert.match(await transport.innerText(), /T·Flood/);
        const scope = transport.getByText(scopeName, { exact: true });
        assert.ok(
            await scope.evaluate((el) => {
                const box = el.getBoundingClientRect();
                const cell = el.closest("td").getBoundingClientRect();
                return (
                    box.width > 0 &&
                    box.right <= cell.right &&
                    box.bottom <= cell.bottom &&
                    el.scrollWidth > el.clientWidth &&
                    getComputedStyle(el).textOverflow === "ellipsis" &&
                    el.title === el.textContent
                );
            }),
        );
        assert.equal(await cells.nth(headers.indexOf("Regions")).innerText(), "VNO, KUN");
        const obs = headers.indexOf("Obs");
        assert.equal(await cells.nth(obs).innerText(), "3");
        assert.equal(
            await table.locator(`[data-reception-id="${standalone}"] td`).nth(obs).innerText(),
            "1",
        );
        assert.equal(await row.locator("time").count(), 1);
        assert.equal(await row.locator("time").getAttribute("datetime"), at(2));
        await page.evaluate(() => document.fonts.ready.then(() => true));
        const trailing = await table.locator("thead th:nth-last-child(-n+3)").evaluateAll((cells) =>
            cells.map((cell) => {
                const range = document.createRange();
                range.selectNodeContents(cell);
                const text = range.getBoundingClientRect();
                const css = getComputedStyle(cell);
                return {
                    heading: cell.innerText,
                    width: cell.getBoundingClientRect().width,
                    spare:
                        cell.clientWidth -
                        parseFloat(css.paddingLeft) -
                        parseFloat(css.paddingRight) -
                        text.width,
                    singleLine: text.height <= parseFloat(css.lineHeight) + 2,
                };
            }),
        );
        t.diagnostic(JSON.stringify({ stacked, trailing }));
        for (const column of trailing) {
            assert.ok(
                column.singleLine && column.spare >= -1 && column.spare < 12,
                JSON.stringify(column),
            );
        }
        const gaps = await row.locator(".packet-reception-code").evaluate((code) => {
            const cell = code.closest("td").getBoundingClientRect();
            const range = document.createRange();
            range.selectNodeContents(code);
            const text = range.getBoundingClientRect();
            return {
                left: text.left - cell.left,
                right: cell.right - text.right,
                fits: code.clientWidth >= code.scrollWidth,
            };
        });
        assert.ok(gaps.fits && Math.abs(gaps.left - gaps.right) <= 2, JSON.stringify(gaps));
    };
    await checkColumns(false);
    const controlLabels = () =>
        page.evaluate(async () =>
            (await import("/tests/app-agent.mjs")).agent
                .snapshot()
                .filter((entry) => !entry.offPage)
                .map((entry) => entry.label),
        );
    const labels = await controlLabels();
    assert.ok(labels.includes("Packet view"), labels.join(","));
    const opening = requests.length;
    const firstOverview = Promise.withResolvers();
    holdOverview = firstOverview.promise;
    try {
        await row.press("Enter");
        await panel.getByText(scopeName, { exact: true }).waitFor();
        assert.equal(await panel.getByText("Refreshing group…").count(), 0);
    } finally {
        firstOverview.resolve();
        holdOverview = undefined;
    }
    await shortPath.waitFor();
    await row.press("ArrowRight");
    await page
        .getByRole("region", { name: "Packet group overview", exact: true })
        .and(page.locator(":focus"))
        .waitFor();
    await row.focus();
    await shortPath.getByText("2H", { exact: true }).waitFor();
    assert.deepEqual(await shortPath.locator("code").allInnerTexts(), ["a1", "b2"]);
    assert.doesNotMatch(await shortPath.innerText(), /→/);
    assert.equal(await observations.getByRole("button", { name: /Inspect hop/i }).count(), 0);
    const advert = panel.getByRole("region", { name: "Summary" });
    const nodeLink = advert.locator(`a[href="/nodes/${advertiser.id}"]`);
    await nodeLink.waitFor();
    assert.doesNotMatch(await advert.innerText(), /Signature|Verified/i);
    const advertTitle = advert.getByText(payload.name, { exact: true });
    await advert.getByText("🦗", { exact: true }).waitFor();
    const advertRole = advert.locator(".ks-role-badge");
    await advertRole.getByText("Repeater", { exact: true }).waitFor();
    const advertKey = advert.locator(".ks-public-key");
    assert.equal(await advertKey.innerText(), "a1eeee..eeeeee");
    assert.equal(await advertKey.getAttribute("title"), payload.publicKey);
    const titleBox = await advertTitle.boundingBox();
    const keyBox = await advertKey.boundingBox();
    const roleBox = await advertRole.boundingBox();
    assert.ok(titleBox.y < roleBox.y && Math.abs(titleBox.x - roleBox.x) < 1);
    assert.ok(keyBox.x > roleBox.x + roleBox.width && roleBox.y < keyBox.y + keyBox.height);
    const region = panel.getByRole("region", { name: "Regions" });
    assert.ok((await advert.boundingBox()).y < (await region.boundingBox()).y);
    assert.ok((await region.boundingBox()).y < (await observations.boundingBox()).y);
    assert.equal(await region.getByRole("button", { name: /Open first reception in/ }).count(), 2);
    assert.equal(await panel.getByRole("heading", { name: "Observers" }).count(), 0);
    assert.equal(await shortPath.getAttribute("aria-expanded"), "false");
    assert.doesNotMatch(await observations.innerText(), /Heard by|Flood history|byte prefixes/);
    const overviewLabels = await controlLabels();
    assert.ok(overviewLabels.includes("Path receptions"), overviewLabels.join(","));
    const center = async (label) => {
        const box = await label.boundingBox();
        return box.y + box.height / 2;
    };
    const checkArrow = async (link, label) => {
        const arrow = link.locator('[data-glyph="arrow-up-right"]');
        const text = await label.boundingBox();
        assert.ok((await arrow.boundingBox()).x > text.x + text.width);
        assert.ok(Math.abs((await center(arrow)) - (await center(label))) < 2);
    };
    await checkArrow(nodeLink, advertTitle);
    assert.doesNotMatch(await advert.innerText(), /Public key/i);
    assert.equal(await advert.getByRole("button", { name: "Copy public key" }).count(), 0);
    const codeStyle = (root) =>
        root.locator(".packet-reception-code").evaluate((el) => {
            const { color, font } = getComputedStyle(el);
            return { color, font };
        });
    assert.deepEqual(await codeStyle(panel), await codeStyle(row));
    const checkRouting = async () => {
        const tops = await panel
            .locator(".group-routing dd")
            .evaluateAll((cells) => cells.map((cell) => cell.offsetTop));
        assert.equal(tops.length, 2);
        assert.equal(tops[0], tops[1]);
        assert.ok(
            await panel
                .locator(".group-routing")
                .evaluate(
                    (line) =>
                        Math.abs(
                            line.getBoundingClientRect().right -
                                line.querySelector(".group-scope").getBoundingClientRect().right,
                        ) < 1,
                ),
        );
        assert.ok(await panel.evaluate((element) => element.scrollWidth <= element.clientWidth));
    };
    await checkRouting();
    const arrivals = panel.locator(".group-arrivals");
    assert.deepEqual(await arrivals.locator("dt").allInnerTexts(), ["First heard", "Last heard"]);
    assert.deepEqual(await arrivals.locator("time").allInnerTexts(), ["1m ago", "+4s"]);
    assert.deepEqual(await region.locator("time").allInnerTexts(), ["1m ago", "+3s"]);
    assert.ok(
        (await arrivals.boundingBox()).y <
            (await panel.getByRole("heading", { name: "Summary" }).boundingBox()).y,
    );
    const openRegion = region.getByRole("button", { name: /Open first reception in VNO/ });
    assert.equal(
        await openRegion.evaluate((button) => getComputedStyle(button).borderBlockStartWidth),
        "0px",
    );
    for (const [time, expected] of [
        [arrivals.locator("time").first(), /16:00:02/],
        [arrivals.locator("time").last(), /16:00:06/],
        [region.getByRole("button", { name: /VNO first arrival/ }).locator("time"), /16:00:02/],
        [region.getByRole("button", { name: /KUN first arrival/ }).locator("time"), /16:00:05/],
    ]) {
        assert.doesNotMatch(await time.innerText(), /2026|GMT/);
        await time.hover();
        const hint = page.getByRole("tooltip").filter({ hasText: expected });
        await hint.waitFor();
        assert.match(await hint.innerText(), /2026.*GMT\+2/);
        assert.doesNotMatch(await hint.innerText(), /First heard|Last heard|First arrival/i);
        assert.ok(
            await hint.evaluate((element) => {
                const range = document.createRange();
                range.selectNodeContents(element);
                const rect = element.getBoundingClientRect();
                return (
                    range.getBoundingClientRect().height <=
                        parseFloat(getComputedStyle(element).lineHeight) + 1 &&
                    rect.left >= 0 &&
                    rect.right <= innerWidth
                );
            }),
        );
    }
    await page.mouse.move(1, 1);
    assert.doesNotMatch(
        await panel.innerText(),
        /Technical details|Vilnius time|\bEvidence\b|All \w+ shown\.|Hops show registry/,
    );
    assert.deepEqual(
        requests
            .slice(opening)
            .filter((r) => r.operationName.startsWith("Group"))
            .map((r) => r.operationName),
        ["GroupOverview"],
    );
    await panel.getByText(scopeName, { exact: true }).waitFor();
    await row.press("ArrowDown");
    const undecoded = page.locator(`[data-overview-reception="${standalone}"]`);
    await undecoded.getByText("Decode error").waitFor();
    assert.equal(await undecoded.getByText("View packet group").count(), 0);
    assert.equal(await page.getByRole("button", { name: "Back to group overview" }).count(), 0);
    await page.keyboard.press("ArrowUp");
    await shortPath.waitFor();
    assert.ok(!requests.slice(defaultStart).some((r) => r.operationName === "GroupReceptions"));
    const grip = page.getByRole("separator", { name: "Resize group overview" });
    const start = await grip.boundingBox();
    await grip.press("ArrowLeft");
    const moved = await grip.boundingBox();
    assert.ok(moved.x < start.x);
    await page.mouse.move(moved.x + moved.width / 2, moved.y + 20);
    await page.mouse.down();
    await page.mouse.move(moved.x + 45, moved.y + 20, { steps: 5 });
    await page.mouse.up();
    assert.ok((await grip.boundingBox()).x > moved.x);
    await grip.press("End");
    await checkIdentityLine();
    await checkRouting();
    assert.equal(
        await advertKey.evaluate((key) => {
            const text = document.createRange();
            text.selectNodeContents(key);
            return text.getClientRects().length;
        }),
        1,
    );
    assert.ok(await advert.evaluate((el) => el.scrollWidth <= el.clientWidth));
    await grip.press("Home");
    await checkRouting();
    await page.setViewportSize({ width: 1100, height: 900 });
    await checkColumns(true);
    await page.setViewportSize({ width: 1440, height: 900 });
    const firstHeard = row.locator("time");
    const age = await firstHeard.evaluate((time) => time.firstChild.textContent);
    assert.equal(
        age,
        new Intl.RelativeTimeFormat("en-US", { style: "narrow", numeric: "auto" }).format(
            -1,
            "minute",
        ),
    );
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await observations.getByRole("button", { name: "Load more paths (3 left)" }).click();
    await directPath.waitFor();
    await longPath.waitFor();
    assert.equal(await panel.getByText("All paths shown.").count(), 0);
    await longPath.getByText("3H", { exact: true }).waitFor();
    const restingPath = await longPath.boundingBox();
    await longPath.hover();
    assert.deepEqual(await longPath.boundingBox(), restingPath);
    await longPath.press("Enter");
    await panel.getByText("Load more receptions").click();
    await panel.getByText("Matching wire packet").waitFor();
    const receptionCards = panel.locator("button.group-reception");
    const receptionCard = receptionCards.first();
    assert.doesNotMatch(await observations.innerText(), /Heard by|Flood history|byte prefixes/);
    const observerName = receptionCard.getByText(observer.name, { exact: true });
    const observerKey = receptionCard.locator(".ks-public-key");
    const observerRole = receptionCard.locator(".ks-role-badge");
    const observerRegion = receptionCard.getByText("VNO", { exact: true });
    await checkArrow(receptionCard, observerRegion);
    const checkObserver = async (card) => {
        await card.getByText(observer.name, { exact: true }).waitFor();
        assert.equal(await card.locator("a, button").count(), 0);
        assert.match(await card.locator(".ks-role-badge").innerText(), /Repeater/);
        assert.match(await card.locator(".ks-badge-modifiers").textContent(), /Observer/);
        assert.equal(await card.locator(".ks-badge").count(), 1);
        assert.equal(
            await card.locator(".ks-public-key").getAttribute("title"),
            observer.publicKey,
        );
    };
    await checkObserver(receptionCard);
    assert.equal(await receptionCard.locator('[data-slot="avatar"]').count(), 0);
    assert.ok(Math.abs((await center(observerName)) - (await center(observerRegion))) < 2);
    assert.ok(Math.abs((await center(observerKey)) - (await center(observerRole))) < 2);
    assert.ok((await observerRole.boundingBox()).x < (await observerKey.boundingBox()).x);
    assert.ok((await center(observerRole)) > (await center(observerName)));
    assert.match(await receptionCard.innerText(), /0c3222\.\.c4878a/);
    assert.doesNotMatch(await receptionCard.innerText(), /8WX2N7KM4P|2026/);
    assert.match(await receptionCard.innerText(), /-96 dBm.*5\.5 dB/s);
    const rxTime = receptionCard.locator("time");
    assert.equal(await rxTime.innerText(), age);
    assert.match(await rxTime.getAttribute("title"), /16:00:02/);
    for (const metric of ["RSSI -96 dBm", "SNR 5.5 dB"]) {
        assert.ok(
            Math.abs((await center(receptionCard.getByText(metric))) - (await center(rxTime))) < 2,
        );
    }
    assert.ok(!(await receptionCard.innerText()).includes(observer.publicKey));
    assert.equal(await panel.getByText("All receptions shown.").count(), 0);
    await panel.getByText(/Possible repeat · 2 receptions/).waitFor();
    const receptionGate = Promise.withResolvers();
    const matchingCard = receptionCards.filter({ hasText: "Matching wire packet" });
    await page.mouse.move(0, 0);
    const restingColor = await background(matchingCard);
    await matchingCard.hover();
    assert.notEqual(await background(matchingCard), restingColor);
    const checkReceptionDetails = async (details) => {
        const identity = details.getByRole("region", { name: "Observer", exact: true });
        await checkObserver(identity.locator(`a[href="/nodes/${observer.matchingNode.id}"]`));
        assert.doesNotMatch(await identity.innerText(), /RSSI|SNR/);
        const facts = details.getByRole("region", { name: "Exact packet" });
        assert.equal(await facts.locator('dt:text-is("RSSI") + dd').innerText(), "-96 dBm");
        assert.equal(await facts.locator('dt:text-is("SNR") + dd').innerText(), "5.5 dB");
        const heard = facts.locator('dt:text-is("Heard by observer") + dd');
        if (await details.getAttribute("data-overview-reception"))
            assert.equal(await heard.innerText(), "Unknown");
        else assert.equal(await heard.locator(".ks-visually-hidden").innerText(), "Loading");
    };
    holdReception = receptionGate.promise;
    try {
        await matchingCard.getByText(observer.name, { exact: true }).click();
        const preview = page.locator(".ks-reception-details-scroll");
        await checkReceptionDetails(preview);
        await preview.getByText(hearing(other).packet.displayAlias, { exact: true }).waitFor();
    } finally {
        receptionGate.resolve();
        holdReception = undefined;
    }
    const child = page.locator(`[data-overview-reception="${other}"]`);
    await child.waitFor();
    await checkReceptionDetails(child);
    const emptyPath = child.getByRole("region", { name: "Path", exact: true });
    assert.match(await emptyPath.innerText(), /no hops/i);
    assert.doesNotMatch(await emptyPath.innerText(), /\bEmpty\b|Assessed|not supported/i);
    assert.doesNotMatch(await child.innerText(), /Matching 7/);
    await child.getByText("Matching wire packet").waitFor();
    await child.getByText(/Possible repeat/).waitFor();
    await page.evaluate(() => {
        Object.defineProperty(navigator, "clipboard", {
            value: { writeText: async (value) => (window.copied = value) },
        });
    });
    const drilldown = page.getByRole("region", { name: "Reception details", exact: true });
    const actions = await controlLabels();
    for (const label of ["Previous", "Next", "Copy link", "Back to group overview"])
        assert.ok(actions.includes(label), actions.join(","));
    assert.ok(!actions.includes("Copy public key"));
    const previousReception = drilldown.getByRole("button", { name: "Previous", exact: true });
    const nextReception = drilldown.getByRole("button", { name: "Next", exact: true });
    await drilldown.getByText("2 of 3", { exact: true }).waitFor();
    assert.ok(await nextReception.isEnabled());
    await previousReception.click();
    await page.locator(`[data-overview-reception="${rx}"]`).waitFor();
    await drilldown.getByText("1 of 3", { exact: true }).waitFor();
    assert.ok(await previousReception.isDisabled());
    assert.equal(new URL(page.url()).searchParams.get("path"), "long");
    assert.equal(new URL(page.url()).searchParams.get("reception"), rx);
    await previousReception.press("ArrowDown");
    await child.waitFor();
    await drilldown.getByText("2 of 3", { exact: true }).waitFor();
    assert.doesNotMatch(await child.innerText(), /matching advert|Advertised node|Broker/i);
    await drilldown.getByRole("button", { name: "Copy link", exact: true }).click();
    assert.equal(await page.evaluate(() => window.copied), page.url());
    assert.equal(new URL(page.url()).searchParams.get("reception"), other);
    assert.equal(await child.getByText("Technical details").count(), 0);
    assert.equal(await child.getByText("View on map").count(), 0);
    assert.equal(await page.getByText("View packet group").count(), 0);
    await page.getByRole("button", { name: "Back to group overview" }).click();
    await matchingCard.and(panel.locator('[aria-current="true"]')).waitFor();
    assert.notEqual(await background(matchingCard), restingColor);
    assert.doesNotMatch(await matchingCard.innerText(), /\bSelected\b/);
    await longPath.click();
    await page.waitForURL(
        (url) => !url.searchParams.has("reception") && !url.searchParams.has("path"),
    );
    await directPath.click();
    const pathGate = Promise.withResolvers();
    holdOverview = pathGate.promise;
    failOverview = true;
    const pathRequest = page.waitForRequest(
        (r) =>
            r.url() === `${origin}/graphql` && r.postDataJSON().operationName === "GroupOverview",
    );
    await hideInspector.click();
    await page.getByRole("button", { name: "Show details", exact: true }).click();
    await pathRequest;
    assert.equal(new URL(page.url()).searchParams.get("path"), "empty");
    pathGate.resolve();
    const retryPath = panel.getByRole("button", { name: "Retry refreshing group", exact: true });
    await retryPath.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("path"), "empty");
    failOverview = false;
    await retryPath.click();
    await retryPath.waitFor({ state: "hidden" });
    assert.equal(new URL(page.url()).searchParams.get("path"), "empty");
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.locator(`[data-reception-id="${other}"][data-selected]`).waitFor();
    const first = table.locator(`[data-reception-id="${rx}"]`);
    assert.equal(await first.locator("time").evaluate((time) => time.firstChild.textContent), age);
    for (const [id, code] of [
        [rx, "8WX2N7KM4P"],
        [other, "8WX2N7KM4P5"],
    ]) {
        const cell = table.locator(`[data-reception-id="${id}"] .packet-reception-code`);
        assert.equal(await cell.getAttribute("title"), code);
        assert.equal(
            await cell.evaluate((el) => el.scrollWidth > el.clientWidth),
            code.length > 10,
            code,
        );
        assert.equal(await cell.evaluate((el) => getComputedStyle(el).textOverflow), "ellipsis");
    }
    await child.waitFor();
    const parentGroup = child.getByRole("region", { name: "Packet group", exact: true });
    await parentGroup.getByRole("button", { name: "View packet group" }).waitFor();
    assert.ok(
        (await child.getByRole("region", { name: "Path", exact: true }).boundingBox()).y <
            (await parentGroup.boundingBox()).y,
    );
    const expectRetained = async (navigate) => {
        const gate = Promise.withResolvers();
        holdHistory = gate.promise;
        const request = page.waitForRequest(
            (r) =>
                r.url() === `${origin}/graphql` &&
                r.postDataJSON().operationName === "PacketGroupHistory",
        );
        await navigate();
        await request;
        try {
            await first.waitFor();
            assert.ok(await first.evaluate((el) => !!el.closest("[inert]")));
            assert.ok(await page.locator("[data-histogram-bucket]").first().isVisible());
        } finally {
            gate.resolve();
        }
        await row.waitFor();
    };
    await expectRetained(() => page.getByText("View packet group").click());
    await panel.locator('[aria-current="true"]').waitFor();
    await page.goBack();
    await first.waitFor();
    await expectRetained(() => page.goForward());
    await panel.locator('[aria-current="true"]').waitFor();
    await page.reload();
    await panel.locator('[aria-current="true"]').waitFor();
    assert.ok(requests.some((r) => r.operationName === "GroupPaths" && r.key === "long"));
    assert.ok(requests.some((r) => r.operationName === "GroupReceptions" && r.reception === other));
    const liveStart = requests.length;
    updated = 1;
    send(hearing(other));
    send(hearing(other));
    await waitForLive(other);
    await assertNoGroupReads(liveStart);
    await reopen();
    await row.getByText("4/5", { exact: true }).waitFor();
    await row.locator('.ks-route-badge [title="Unresolved MeshCore scope: BEEF"]').waitFor();
    await regionTotal(12).waitFor();
    await checkRouting();
    const refresh = requests.slice(liveStart);
    assert.equal(
        refresh.filter((r) => r.operationName === "GroupOverview" && r.id === group).length,
        1,
    );
    assert.equal(refresh.filter((r) => r.operationName === "PacketGroupHistory").length, 0);
    assert.equal(await firstHeard.getAttribute("datetime"), at(0));
    assert.equal(
        await page.locator("[data-reception-id]").first().getAttribute("data-reception-id"),
        group,
    );
    await page.locator("[data-histogram-bucket]").last().hover();
    await page.getByText("2 groups", { exact: true }).waitFor();
    updated = 2;
    const gapStart = requests.length;
    const interruptedSocket = liveSocket;
    await liveSocket.close({ code: 4000, reason: "Test reconnect" });
    await page.waitForFunction(
        async () =>
            (await import("/src/live-activity.ts")).liveActivityStore.getState().transportStatus ===
            "disconnected",
    );
    await page.evaluate(async () =>
        (await import("/src/nodes/node-registry-sync.ts")).reconnectNodeRegistry(),
    );
    const toggleLive = page.getByRole("button", { name: /^Live updates/ });
    await toggleLive.getByText("Live", { exact: true }).waitFor();
    await page.locator('[data-feed-status="lost-connection"]').waitFor();
    assert.notEqual(interruptedSocket, liveSocket);
    await row.getByText("4/5", { exact: true }).waitFor();
    send(hearing(uuid(7061)));
    await waitForLive(uuid(7061));
    await assertNoGroupReads(gapStart);
    await reopen();
    await row.getByText("5/6", { exact: true }).waitFor();
    await regionTotal(13).waitFor();
    assert.equal(await row.count(), 1);
    await toggleLive.click();
    await page.locator('[data-feed-status="paused"]').waitFor();
    offPage = true;
    updated = 3;
    send(hearing(uuid(7062)));
    await waitForLive(uuid(7062));
    await regionTotal(13).waitFor();
    await row.getByText("5/6", { exact: true }).waitFor();
    await toggleLive.click();
    await row.getByText("5/6", { exact: true }).waitFor();
    send(hearing(uuid(7063)));
    await waitForLive(uuid(7063));
    await reopen();
    await row.getByText("6/7", { exact: true }).waitFor();
    assert.ok(!requests.slice(gapStart).some((r) => r.operationName === "PacketGroupHistory"));
    assert.equal(
        await page.locator("[data-reception-id]").first().getAttribute("data-reception-id"),
        group,
    );
    assert.ok(
        !requests
            .slice(defaultStart)
            .some((r) => r.operationName === "PacketGroupHistory" && r.aroundReceptionId),
    );
    await row.press("ArrowDown");
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    await row.getByText("6/7", { exact: true }).waitFor();
    const whileClosed = requests.length;
    send(hearing(uuid(61)));
    send(hearing(uuid(62)));
    await waitForLive(uuid(62));
    await assertNoGroupReads(whileClosed);
    await row.getByText("6/7", { exact: true }).waitFor();
    offPage = false;
    await page.keyboard.press("ArrowUp");
    await shortPath.waitFor();
    await observations.getByRole("button", { name: /Load more paths/i }).click();
    await longPath.click();
    await panel.getByText("Load more receptions").click();
    await matchingCard.locator(".ks-public-key").click();
    await page.getByRole("button", { name: "Back to group overview" }).click();
    unmatched = true;
    await hideInspector.click();
    await page.getByRole("button", { name: "Show details", exact: true }).click();
    await panel.getByText("Outside current filters or search").waitFor();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.locator(`[data-reception-id="${rx}"][data-selected]`).waitFor();
    await mode.getByRole("radio", { name: "Groups" }).click();
    await panel.locator('[aria-current="true"]').waitFor();
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    const term = "G-7K3M9X2W";
    const search = page.getByRole("searchbox", { name: /^Search packets/ });
    await search.fill(term);
    await search.press("Enter");
    await page.waitForURL((url) => url.searchParams.get("packetSearch") === term);
    await row.waitFor();
    assert.ok(
        requests.some((r) => r.operationName === "PacketGroupHistory" && r.search?.term === term),
    );
    assert.ok(
        requests
            .filter((r) => r.operationName.endsWith("Histogram"))
            .every((r) => !r.search && !r.refreshCursor),
    );
    revoked = true;
    await search.press("Enter");
    await page.getByText("No group matches this selection.").waitFor();
    assert.equal(await row.count(), 0);
    assert.equal(await panel.count(), 0);
    revoked = false;
    await search.press("Enter");
    await panel.locator('[aria-current="true"]').waitFor();
    const startUnrelated = requests.length;
    for (let i = 0; i < 40; i++)
        send({ ...hearing(uuid(6000 + i)), sharedPayloadId: uuid(7000 + i) });
    await waitForLive(uuid(6039));
    send(hearing(uuid(6040)));
    await waitForLive(uuid(6040));
    await assertNoGroupReads(startUnrelated);
    revoked = true;
    send({ ...hearing(uuid(67)), sharedPayloadId: uuid(700) });
    await waitForLive(uuid(67));
    await search.press("Enter");
    await page.getByText("No group matches this selection.").waitFor();
    assert.equal(await row.count(), 0);
    assert.equal(await panel.count(), 0);
    revoked = false;
    await search.press("Enter");
    await panel.locator('[aria-current="true"]').waitFor();
    offPage = true;
    await page.reload();
    await row.waitFor();
    await page.locator(`[data-reception-id="${uuid(999)}"]`).waitFor();
    await page.locator(`[data-reception-id="${standalone}"]`).waitFor();
    assert.ok(
        requests.some(
            (r) =>
                r.aroundReceptionId === rx &&
                r.search?.term === term &&
                r.filter.regionCodes.length === 2,
        ),
    );
    assert.ok(requests.some((r) => r.before === "newer" && r.first === null && r.last === 32));
    assert.equal(await row.count(), 1);
    await panel.locator('[aria-current="true"]').click();
    await page.getByRole("button", { name: "Back to group overview" }).click();
    await panel.getByText("View on map").click();
    await page.getByRole("region", { name: "Map workspace" }).waitFor();
    const mapSearch = new URL(page.url()).searchParams;
    assert.equal(mapSearch.get("group"), group);
    assert.equal(mapSearch.get("path"), "long");
    assert.equal(mapSearch.get("reception"), rx);
    assert.equal(mapSearch.get("packetSearch"), term);
    await page.getByRole("link", { name: "Packets", exact: true }).click();
    await panel.locator('[aria-current="true"]').waitFor();
    await page.locator(`[data-reception-id="${standalone}"]`).waitFor();
    await page.locator(`[data-reception-id="${standalone}"]`).click();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.locator(`[data-reception-id="${standalone}"][data-selected]`).waitFor();
    await mode.getByRole("radio", { name: "Groups" }).click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    offPage = false;
    updated = 1234;
    await page.goto(`${origin}/packets`);
    const manyPaths = row.getByText("1237/1238", { exact: true });
    await manyPaths.waitFor();
    assert.ok(
        await manyPaths.evaluate(
            (el) => el.getBoundingClientRect().width <= el.closest("td").clientWidth,
        ),
    );
    updated = 3;
    const summaryGate = Promise.withResolvers();
    holdOverview = summaryGate.promise;
    failOverview = true;
    await page.goto(`${origin}/packets?group=${group}`);
    await panel.waitFor();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await page.getByText("Checking which reception to show…").waitFor({ state: "attached" });
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    summaryGate.resolve();
    const retrySummary = page.getByRole("button", { name: "Retry reception check" });
    await retrySummary.waitFor();
    await page.getByRole("button", { name: "Cancel reception check" }).click();
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await retrySummary.waitFor();
    failOverview = false;
    await retrySummary.click();
    await page.locator(`[data-reception-id="${rx}"][data-selected]`).waitFor();
    const authoritative = Promise.withResolvers();
    holdOverview = authoritative.promise;
    await page.goto(`${origin}/packets`);
    await row.getByText("6/7", { exact: true }).waitFor();
    await row.click();
    await panel.waitFor();
    updated = 4;
    authoritative.resolve();
    await regionTotal(15).waitFor();
    await row.getByText("7/8", { exact: true }).waitFor();
    await shortPath.click();
    const pathButton = receptionCards.first();
    await pathButton.focus();
    const failedRefresh = Promise.withResolvers();
    holdOverview = failedRefresh.promise;
    failOverview = true;
    const incoming = { ...hearing(uuid(82)), arrivedAt: at(8) };
    send(incoming);
    send(incoming);
    await waitForLive(incoming.id);
    await reopen();
    await panel.getByText("Refreshing group…").waitFor();
    await pathButton.waitFor();
    failedRefresh.resolve();
    const retryOverview = panel.getByRole("button", {
        name: "Retry refreshing group",
        exact: true,
    });
    await retryOverview.waitFor();
    assert.ok(await pathButton.isVisible());
    failOverview = false;
    updated = 5;
    await retryOverview.click();
    await row.getByText("8/9", { exact: true }).waitFor();
    assert.ok(await pathButton.isVisible());
    const whileOpen = requests.length;
    send({ ...hearing(uuid(83)), arrivedAt: at(7) });
    send({ ...hearing(uuid(84)), arrivedAt: at(9) });
    await waitForLive(uuid(84));
    await assertNoGroupReads(whileOpen);
    await row.getByText("8/9", { exact: true }).waitFor();
    const standaloneRow = page.locator(`[data-reception-id="${standalone}"]`);
    await standaloneRow.click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    send(hearing(uuid(86)));
    await waitForLive(uuid(86));
    updated = 8;
    await row.click();
    await row.getByText("11/12", { exact: true }).waitFor();
    await standaloneRow.click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    await page.evaluate(
        () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))),
    );
    assert.ok(await row.getByText("11/12", { exact: true }).isVisible());
    updated = 3;
    failMembership = true;
    await page.goto(`${origin}/packets?group=${group}&reception=${other}`);
    await panel.getByText("Couldn’t load paths.").waitFor();
    await mode.getByRole("radio", { name: "Receptions" }).click();
    const retry = page.getByRole("button", { name: "Retry reception check" });
    await retry.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("group"), group);
    failMembership = false;
    unmatched = false;
    await retry.click();
    await page.locator(`[data-reception-id="${other}"][data-selected]`).waitFor();
    await page.goto(`${origin}/packets?group=${group}&reception=${rx}`);
    await panel.locator('[aria-current="true"]').waitFor();
    await page.setViewportSize({ width: 390, height: 844 });
    await page.getByRole("dialog").locator("[data-overview-group]").waitFor();
    await panel.locator('[aria-current="true"]').waitFor();
    assert.ok((await region.boundingBox()).y < (await observations.boundingBox()).y);
    assert.doesNotMatch(await observations.innerText(), /Heard by|Flood history|byte prefixes/);
    assert.equal(await longPath.getAttribute("aria-expanded"), "true");
    assert.ok(await panel.evaluate((el) => el.scrollWidth <= el.clientWidth + 1));
    await page.getByRole("dialog").getByRole("button", { name: "Hide details" }).click();
    await row.locator('.ks-route-badge [title="Unresolved MeshCore scope: BEEF"]').waitFor();
    assert.equal(await row.locator("time").count(), 1);
    assert.doesNotMatch(await row.innerText(), /\bRx\b|Vilnius 1/);
    await page.locator(`[data-reception-id="${standalone}"]`).click();
    await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
    assert.equal(await page.getByText("View packet group").count(), 0);
    await page.goto(`${origin}/packets`);
    await row.waitFor();
    const pending = Promise.withResolvers();
    holdHistory = pending.promise;
    const switching = page.waitForRequest(
        (request) =>
            request.url() === `${origin}/graphql` &&
            request.postDataJSON()?.operationName === "PacketHistory",
    );
    await mode.getByRole("radio", { name: "Receptions" }).click();
    await switching;
    assert.ok(await row.isVisible());
    await mode.getByRole("radio", { name: "Groups" }).click();
    await page.waitForURL((url) => url.searchParams.get("packetMode") === "groups");
    pending.resolve();
    await row.click();
    await page.getByRole("dialog").locator("[data-overview-group]").waitFor();
    await page.setViewportSize({ width: 1440, height: 900 });
    sequence = Array.from({ length: 128 }, (_, index) => 1000 - index);
    const paginationStart = requests.length;
    await page.goto(`${origin}/packets`);
    await waitCount(32);
    const beforeTraffic = requests.length;
    for (let i = 0; i < 100; i++)
        send({
            ...hearing(uuid(3000 + i)),
            arrivedAt: `2026-11-20T14:00:07.${String(i).padStart(3, "0")}Z`,
            sharedPayloadId: uuid(1000 - (i % 32)),
        });
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("3099"),
    );
    assert.ok(
        !requests
            .slice(beforeTraffic)
            .some((r) =>
                ["PacketGroup", "PacketGroupsByIds", "GroupOverview"].includes(r.operationName),
            ),
    );
    await assertNoGroupReads(beforeTraffic);
    const focused = page.locator(`[data-reception-id="${uuid(990)}"]`);
    await focused.focus();
    const liveUpdate = (id, n) =>
        send({ ...hearing(uuid(n)), sharedPayloadId: uuid(id), arrivedAt: sequenceTime(id) });
    await bottom();
    await waitCount(64);
    const beforeSplit = requests.length;
    for (let i = 0; i < 33; i++) liveUpdate(1000 - i, 4000 + i);
    await page.waitForFunction(async () =>
        (await import("/src/receptions/live-receptions.ts")).liveReceptions
            .getState()
            .receptions[0]?.id.endsWith("4032"),
    );
    await assertNoGroupReads(beforeSplit);
    await scroll.evaluate((el) => {
        el.scrollTop = 40 * 38;
    });
    const reading = page.locator(`[data-reception-id="${uuid(960)}"]`);
    const position = (await reading.boundingBox()).y;
    const beforeBurst = Number(await table.getAttribute("aria-rowcount"));
    sequence.unshift(...Array.from({ length: 72 }, (_, i) => 1072 - i));
    for (let i = 0; i < 72; i++) liveUpdate(1001 + i, 5000 + i);
    await waitCount(beforeBurst + 71);
    assert.ok(await focused.evaluate((el) => document.activeElement === el));
    assert.equal((await reading.boundingBox()).y, position);
    // The table may already have prefetched a page near the bottom of the viewport.
    for (const count of [168, 200]) {
        await bottom();
        await waitCount(count);
    }
    assert.deepEqual(
        requests
            .slice(paginationStart)
            .filter((r) => r.operationName === "PacketGroupHistory" && r.after)
            .map((r) => r.after),
        ["969", "937", "905"],
    );
    await bottom();
    await page.locator(`[data-reception-id="${uuid(873)}"]`).waitFor();
    assert.equal(await table.getAttribute("aria-rowcount"), "201");
    assert.equal(await focused.count(), 1);
    const late = uuid(950);
    sequence = sequence.filter((number) => number !== 950);
    await page.reload();
    await waitCount(32);
    for (let count = 64; count <= 128; count += 32) {
        await bottom();
        await waitCount(count);
    }
    sequence.splice(sequence.indexOf(949), 0, 950);
    const beforeLate = Number(await table.getAttribute("aria-rowcount"));
    liveUpdate(950, 94);
    await waitCount(beforeLate);
    await scroll.evaluate((el) => {
        el.scrollTop = 118 * 40;
    });
    const lateRow = page.locator(`[data-reception-id="${late}"]`);
    await lateRow.waitFor();
    assert.equal(await lateRow.getAttribute("aria-rowindex"), "124");
    sequence = undefined;
    updated = 0;
    await t.test("reopening hidden details refreshes the cached group exactly once", async () => {
        await page.goto(`${origin}/packets?group=${group}`);
        await shortPath.waitFor();
        await hideInspector.click();
        const reopen = Promise.withResolvers();
        holdOverview = reopen.promise;
        const beforeReopen = requests.length;
        await page.getByRole("button", { name: "Show details" }).click();
        await regionTotal(11).waitFor();
        await panel.getByText("Refreshing group…").waitFor({ timeout: 2000 });
        scopeName = "#reopened";
        reopen.resolve();
        await panel.getByText(scopeName, { exact: true }).waitFor();
        assert.equal(
            requests.slice(beforeReopen).filter((r) => r.operationName === "GroupOverview").length,
            1,
        );
    });
    holdOverview = undefined;
    await t.test(
        "a displaced path stays expanded and focused during lookup and failure",
        async () => {
            await page.goto(`${origin}/packets?group=${group}`);
            await shortPath.click();
            const readingPath = receptionCards.first();
            await readingPath.focus();
            const readingY = (await readingPath.boundingBox()).y;
            const displaced = Promise.withResolvers();
            holdPath = displaced.promise;
            displacePath = failPath = true;
            const lookupPath = page.waitForRequest(
                (r) =>
                    r.url() === `${origin}/graphql` && r.postDataJSON().variables.key === "short",
            );
            await reopen();
            await lookupPath;
            await readingPath.focus();
            assert.ok(await readingPath.evaluate((el) => document.activeElement === el));
            assert.equal((await readingPath.boundingBox()).y, readingY);
            displaced.resolve();
            const retryLookup = panel.getByRole("button", { name: "Retry loading paths" });
            await retryLookup.waitFor();
            assert.ok(await readingPath.evaluate((el) => document.activeElement === el));
            assert.equal((await readingPath.boundingBox()).y, readingY);
            failPath = false;
            await retryLookup.click();
            await retryLookup.waitFor({ state: "hidden" });
            await readingPath.waitFor();
        },
    );
    displacePath = failPath = false;
    await t.test("a pending mode switch survives a full path lookup", async () => {
        updated = 1;
        const membershipGate = Promise.withResolvers();
        holdMembership = membershipGate.promise;
        const cleanupGate = Promise.withResolvers();
        holdPath = cleanupGate.promise;
        await page.goto(`${origin}/packets?group=${group}&reception=${other}&path=empty`);
        await shortPath.waitFor();
        await mode.getByRole("radio", { name: "Receptions" }).click();
        await page.getByText("Checking which reception to show…").waitFor({ state: "attached" });
        cleanupGate.resolve();
        await directPath.waitFor();
        assert.equal(new URL(page.url()).searchParams.get("path"), "empty");
        await page.getByText("Checking which reception to show…").waitFor({ state: "attached" });
        membershipGate.resolve();
        await page.locator(`[data-reception-id="${other}"][data-selected]`).waitFor();
    });
    await t.test("choosing another row cancels a pending mode switch", async () => {
        const membershipGate = Promise.withResolvers();
        holdMembership = membershipGate.promise;
        await page.goto(`${origin}/packets?group=${group}&reception=${rx}`);
        await regionTotal(12).waitFor();
        await mode.getByRole("radio", { name: "Receptions" }).click();
        const checking = page.getByText("Checking which reception to show…");
        await checking.waitFor({ state: "attached" });
        await standaloneRow.click();
        await checking.waitFor({ state: "detached" });
        membershipGate.resolve();
        await page.locator(`[data-overview-reception="${standalone}"]`).waitFor();
        assert.equal(new URL(page.url()).searchParams.get("packetMode"), "groups");
    });
    assert.deepEqual(errors, []);
});
