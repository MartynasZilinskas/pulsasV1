import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import { mkdir } from "node:fs/promises";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5179}`;
let browser;
before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
});
after(async () => {
    await browser?.close();
});

const instant = (index) => new Date(Date.UTC(2026, 10, 20, 10, index)).toISOString();
const packet = (id = "packet-a", routeType = "FLOOD") => ({
    __typename: "MeshPacket",
    id,
    shortHash: id === "packet-a" ? "A47048" : "A47049",
    routeType,
    payload: { type: 5 },
    pathPrefixWidth: "ONE_BYTE",
    pathHops: [{ prefix: "4A" }, { prefix: "B7" }],
});
const channel = (id = "public", name = "Public") => ({
    __typename: "MeshChannel",
    id,
    name,
    kind: id === "field-test" ? "UNKNOWN" : "STANDARD_PUBLIC",
    latestMessage: { firstArrivedAt: instant(48) },
});
const diagnosticMessage = "Packet text stays text: <img src=x onerror=alert(1)>";
const message = (index) => ({
    id: `message-${index}`,
    text: index === 47 ? diagnosticMessage : `Arrival message ${index}`,
    claimedSenderName: index === 44 ? null : "Claimed sender",
    sentAt: instant(48 - index),
    firstArrivedAt: index === 47 ? "2026-11-20T10:47:00.123Z" : instant(index),
    lastArrivedAt: instant(index + 1),
    firstPacket: packet(),
    receptions: { totalCount: index === 47 ? 6 : index === 46 ? 1 : 0 },
});
const reception = (index) => ({
    id: `reception-${index}`,
    arrivedAt: instant(index),
    heardAt: index === 0 ? null : instant(index - 1),
    rssi: index === 0 ? null : -83,
    snr: index === 0 ? null : 8.5,
    observer:
        index === 0
            ? null
            : {
                  id: `observer-${index % 2}`,
                  name: `Observer ${index % 2}`,
                  publicKey: "A".repeat(64),
              },
    packet:
        index === 0
            ? { __typename: "MeshPacketDecodeError", message: "Packet decoding failed" }
            : packet(
                  index % 3 === 0 ? "packet-b" : "packet-a",
                  index % 3 === 0 ? "DIRECT" : "FLOOD",
              ),
});
const connection = (items, hasNextPage, cursor) => ({
    edges: items.map((node, index) => ({ node, cursor: `${cursor}-${index}` })),
    pageInfo: { hasNextPage, endCursor: hasNextPage ? cursor : null },
});

async function withChannels(options, verify, search = "", scenario = {}) {
    const page = await browser.newPage({
        viewport: { width: 1440, height: 900 },
        reducedMotion: "reduce",
        ...options,
    });
    const errors = [];
    const blocked = [];
    const calls = [];
    const failures = new Set();
    page.on("pageerror", (error) => errors.push(error.message));
    await page.routeWebSocket("**/*", (socket) => {
        if (!socket.url().startsWith(origin.replace("http:", "ws:"))) blocked.push(socket.url());
        socket.close();
    });
    await page.route("**/*", async (route) => {
        const request = route.request();
        const target = new URL(request.url());
        if (target.origin !== origin) {
            blocked.push(target.href);
            return route.abort();
        }
        if (target.pathname === "/graphql") {
            const body = request.postDataJSON();
            calls.push(body);
            const query = body.query;
            assert.match(
                query,
                /^query (Channels|ChannelMessages|MessageReceptions)\(/,
                "Only named read queries are mocked",
            );
            const variables = body.variables ?? {};
            const kind = query.includes("meshChannelMessageById")
                ? "receptions"
                : query.includes("meshChannelById")
                  ? "messages"
                  : "directory";
            const after = variables.after ?? null;
            const failure = `${kind}-${Boolean(after)}`;
            if (
                scenario.fail === failure ||
                (scenario.failOnce === failure && !failures.has(failure))
            ) {
                failures.add(failure);
                return route.fulfill({
                    json: { errors: [{ message: "Test connection failure" }] },
                });
            }
            if (scenario.delay) await new Promise((resolve) => setTimeout(resolve, scenario.delay));
            let data;
            if (kind === "directory") {
                const items = scenario.emptyDirectory
                    ? []
                    : after
                      ? [channel("quiet", "#off-grid")]
                      : [channel(), channel("field-test", "Field test")];
                data = {
                    meshChannels: connection(
                        items,
                        !scenario.emptyDirectory && !after,
                        "directory-next",
                    ),
                };
            } else if (kind === "messages") {
                const id = variables.id ?? variables.channelId;
                const items =
                    id === "quiet"
                        ? []
                        : id === "field-test"
                          ? [message(47), message(46)]
                          : Array.from({ length: after === "history-2" ? 8 : 20 }, (_, index) =>
                                message((after === "history-2" ? 7 : after ? 27 : 47) - index),
                            );
                if (scenario.messageText !== undefined && items[0]?.id === "message-47")
                    items[0].text = scenario.messageText;
                if (scenario.duplicates && after) items.unshift(message(28));
                data = {
                    meshChannelById:
                        id === "missing"
                            ? { __typename: "MeshChannelNotFoundError", message: "Not found" }
                            : {
                                  ...channel(
                                      id,
                                      id === "quiet"
                                          ? "#off-grid"
                                          : id === "field-test"
                                            ? "Field test"
                                            : "Public",
                                  ),
                                  messages: connection(
                                      items,
                                      id === "public" && after !== "history-2",
                                      after ? "history-2" : "history-1",
                                  ),
                              },
                };
            } else {
                const items = scenario.emptyEvidence
                    ? []
                    : after
                      ? [reception(2), reception(1), reception(0)]
                      : [reception(5), reception(4), reception(3)];
                if (scenario.duplicates && after) items.unshift(reception(3));
                data = {
                    meshChannelMessageById: {
                        __typename: "MeshChannelMessage",
                        ...message(47),
                        receptions: {
                            ...connection(
                                items,
                                !scenario.emptyEvidence && !after,
                                "receptions-next",
                            ),
                            totalCount: scenario.emptyEvidence ? 0 : 6,
                        },
                    },
                };
            }
            return route.fulfill({ json: { data } });
        }
        if (
            /^\/(api|graphql)(\/|$)/.test(target.pathname) ||
            (["fetch", "xhr"].includes(request.resourceType()) &&
                !target.pathname.startsWith("/src/"))
        ) {
            blocked.push(target.href);
            return route.abort();
        }
        if (scenario.agent && request.isNavigationRequest()) {
            const response = await route.fetch();
            const html = await response.text();
            const body = html.replace(
                /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                'src="/tests/app-agent.mjs"',
            );
            assert.notEqual(body, html);
            return route.fulfill({ response, body });
        }
        return route.continue();
    });
    try {
        assert.equal((await page.goto(`${origin}/channels${search}`)).status(), 200);
        await page.getByRole("region", { name: "Channels workspace", exact: true }).waitFor();
        await verify(page, calls);
        assert.deepEqual(errors, []);
        assert.deepEqual(blocked, []);
    } finally {
        await page.close();
    }
}

const timeline = (page) => page.getByLabel("Message timeline", { exact: true });
const evidence = (page) =>
    page
        .getByRole("region", { name: "Packet evidence", exact: true })
        .or(page.getByRole("dialog", { name: "Packet evidence", exact: true }));
const rows = (page) => page.locator("[data-message-id]");
const browseChannel = (page, name) =>
    page.getByRole("button", {
        name: new RegExp(`^Browse ${RegExp.escape(name)} (?:Arrived |No messages$)`),
    });
const settled = (page) =>
    page.evaluate(
        () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))),
    );
async function noOverflow(page) {
    assert.ok(
        await page.evaluate(
            () =>
                document.documentElement.scrollWidth <= innerWidth &&
                document.documentElement.scrollHeight <= innerHeight,
        ),
        "Only workspace panes scroll",
    );
}
async function waitRows(page, count) {
    await page.waitForFunction(
        (count) => document.querySelectorAll("[data-message-id]").length === count,
        count,
    );
}

test("production channel directory uses read-only API data, URL selection and reachable paging", async () => {
    await withChannels({}, async (page, calls) => {
        await page
            .getByRole("button", { name: "Browse Public Arrived 10:48 UTC", exact: true })
            .waitFor();
        assert.ok(await page.getByText("Select a channel", { exact: true }).isVisible());
        assert.equal(await page.getByText("Fixture", { exact: true }).count(), 0);
        await page.getByRole("button", { name: "More channels", exact: true }).press("Enter");
        await browseChannel(page, "#off-grid").waitFor();
        await browseChannel(page, "Public").click();
        await waitRows(page, 20);
        assert.equal(new URL(page.url()).searchParams.get("channel"), "public");
        assert.equal(
            await rows(page).first().getAttribute("data-message-id"),
            "message-28",
            "First-arrival pages are reversed to chronological order, not sender time",
        );
        assert.equal(await rows(page).last().getAttribute("data-message-id"), "message-47");
        const latest = rows(page)
            .last()
            .getByRole("button", {
                name: /^Inspect message from Claimed sender .+ Packet text stays text: <img /,
            });
        await latest.waitFor();
        assert.equal(
            await latest.getAttribute("aria-description"),
            "First arrived 2026-11-20T10:47:00.123Z · 6 receptions",
        );
        assert.equal(
            await page.locator(".channel-message-counts").count(),
            0,
            "No inferred variant or observer totals",
        );
        assert.equal(await page.getByRole("textbox").count(), 0);
        assert.equal(await page.getByRole("button", { name: /^(send|send message)$/i }).count(), 0);
        assert.ok(calls.every((call) => !/\b(mutation|subscription)\b/.test(call.query)));
        assert.ok(
            await timeline(page).evaluate(
                (node) => node.scrollHeight - node.scrollTop - node.clientHeight < 2,
            ),
        );
        await noOverflow(page);
    });
});

test("channel and evidence headings show focus outlines only for keyboard navigation", async () => {
    await withChannels({}, async (page) => {
        const focusState = (locator) =>
            locator.evaluate((node) => ({
                focused: node === document.activeElement,
                focusVisible: node.matches(":focus-visible"),
                outlined:
                    getComputedStyle(node).outlineStyle !== "none" &&
                    parseFloat(getComputedStyle(node).outlineWidth) > 0,
            }));
        const channelHeading = page.getByRole("heading", { name: "Field test", exact: true });
        const evidenceHeading = evidence(page).getByRole("heading", {
            name: "Packet evidence",
            exact: true,
        });

        await browseChannel(page, "Field test").click();
        await waitRows(page, 2);
        assert.deepEqual(
            await focusState(channelHeading),
            { focused: true, focusVisible: false, outlined: false },
            "Pointer channel selection moves focus without a heading outline",
        );
        await rows(page).last().getByRole("button").click();
        await page.waitForFunction(() => document.activeElement?.id === "channels-evidence-title");
        assert.deepEqual(
            await focusState(evidenceHeading),
            { focused: true, focusVisible: false, outlined: false },
            "Pointer message inspection moves focus without a heading outline",
        );
        await page.getByRole("button", { name: "Close packet evidence", exact: true }).click();

        const publicChannel = browseChannel(page, "Public");
        await publicChannel.focus();
        await page.keyboard.press("Enter");
        await waitRows(page, 20);
        assert.deepEqual(
            await focusState(page.getByRole("heading", { name: "Public", exact: true })),
            { focused: true, focusVisible: true, outlined: true },
            "Keyboard channel selection keeps a visible heading focus indicator",
        );
        await rows(page).last().getByRole("button").press("Enter");
        await page.waitForFunction(() => document.activeElement?.id === "channels-evidence-title");
        assert.deepEqual(
            await focusState(evidenceHeading),
            { focused: true, focusVisible: true, outlined: true },
            "Keyboard message inspection keeps a visible heading focus indicator",
        );
        await page.keyboard.press("Escape");
        await evidence(page).waitFor({ state: "hidden" });
    });
});

test("asynchronous history preserves anchor and keyboard focus without initial drain", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 20);
            await settled(page);
            assert.equal(
                calls.filter(
                    (call) => call.query.includes("meshChannelById") && call.variables.after,
                ).length,
                0,
            );
            await timeline(page).focus();
            const anchor = await timeline(page).evaluate((node) => {
                node.scrollTop = 80;
                const row = [...node.querySelectorAll("[data-message-id]")].find(
                    (row) => row.getBoundingClientRect().bottom > node.getBoundingClientRect().top,
                );
                const result = {
                    id: row.dataset.messageId,
                    offset: row.getBoundingClientRect().top - node.getBoundingClientRect().top,
                };
                node.dispatchEvent(new Event("scroll"));
                return result;
            });
            await waitRows(page, 40);
            await settled(page);
            const offset = await page
                .locator(`[data-message-id="${anchor.id}"]`)
                .evaluate(
                    (node) =>
                        node.getBoundingClientRect().top -
                        node.closest(".channels-message-scroll").getBoundingClientRect().top,
                );
            assert.ok(Math.abs(offset - anchor.offset) < 1);
            assert.ok(await timeline(page).evaluate((node) => node === document.activeElement));
            await page.getByRole("button", { name: "Latest messages", exact: true }).click();
            assert.ok(
                await timeline(page).evaluate(
                    (node) =>
                        node.scrollHeight - node.scrollTop - node.clientHeight < 2 &&
                        node === document.activeElement,
                ),
            );
            await page.keyboard.press("Home");
            await waitRows(page, 48);
            await page.getByText("Beginning of history", { exact: true }).waitFor();
            assert.equal(await page.getByRole("button", { name: /load older/i }).count(), 0);
            await noOverflow(page);
        },
        "?channel=public",
        { delay: 100, duplicates: true },
    );
});

test("wheel, native scrolling, resize and evidence do not drain history", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            await page.setViewportSize({ width: 1400, height: 920 });
            await rows(page).last().getByRole("button").click();
            await evidence(page).waitFor();
            await page.getByRole("button", { name: "Close packet evidence", exact: true }).click();
            assert.equal(await rows(page).count(), 20);
            await timeline(page).evaluate((node) => {
                node.scrollTop = 130;
            });
            await timeline(page).hover();
            await page.mouse.wheel(0, -40);
            await waitRows(page, 40);
            await settled(page);
            assert.equal(await rows(page).count(), 40);
            await page.setViewportSize({ width: 1440, height: 900 });
            await settled(page);
            assert.equal(await rows(page).count(), 40);
        },
        "?channel=public",
        { delay: 60 },
    );
});

test("a message reveals Show packet beneath its timestamp on hover and keyboard focus", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            await settled(page);
            const row = rows(page).last().getByRole("button");
            const action = row.getByText("Show packet →", { exact: true });
            const isRevealed = () =>
                action.evaluate((node) =>
                    node.checkVisibility({ opacityProperty: true, visibilityProperty: true }),
                );
            const original = await row.boundingBox();
            assert.equal(await isRevealed(), false);
            await row.hover();
            assert.equal(await isRevealed(), true);
            const [time, cue] = await Promise.all([
                row.locator("time").boundingBox(),
                action.boundingBox(),
            ]);
            assert.ok(cue.y >= time.y + time.height - 1, "The action is below relative time");
            assert.ok(
                Math.abs(cue.x + cue.width - time.x - time.width) <= 1,
                "The action and time share a right edge",
            );
            assert.deepEqual(
                await row.boundingBox(),
                original,
                "Revealing the action does not shift the row",
            );
            await page.mouse.move(0, 0);
            await page.keyboard.press("Tab");
            await row.focus();
            assert.equal(await isRevealed(), true);
            await row.press("Enter");
            await evidence(page).waitFor();
        },
        "?channel=public",
    );
});

test("sender metadata uses the total reception count before loading any evidence", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 20);
            for (const [id, label] of [
                [47, "6 receptions"],
                [46, "1 reception"],
                [45, "0 receptions"],
            ]) {
                const row = page.locator(`[data-message-id="message-${id}"]`).getByRole("button");
                assert.ok(await row.getByText(label, { exact: true }).isVisible());
            }
            const history = calls.filter((call) => call.query.startsWith("query ChannelMessages"));
            assert.ok(history.length > 0);
            assert.ok(
                history.every((call) =>
                    /receptions\(first: 1\)\s*\{\s*totalCount\s*\}/.test(call.query),
                ),
            );
            assert.ok(calls.every((call) => !call.query.startsWith("query MessageReceptions")));
            await rows(page).last().getByRole("button").press("Enter");
            await evidence(page)
                .getByText(/3 loaded of 6 receptions/)
                .waitFor();
            assert.ok(
                await rows(page).last().getByText("6 receptions", { exact: true }).isVisible(),
            );
        },
        "?channel=public",
    );
});

test("message line breaks and blank lines render in the timeline and packet evidence", async () => {
    const lines = ["First line", "Second line", "After a blank line"];
    const messageText = `${lines[0]}\r\n${lines[1]}\n\n${lines[2]}`;
    const assertLines = async (text) => {
        const { content, lineHeight, tops } = await text.evaluate((element, lines) => {
            const content = element.textContent;
            const range = document.createRange();
            const tops = lines.map((line) => {
                const start = content.indexOf(line);
                range.setStart(element.firstChild, start);
                range.setEnd(element.firstChild, start + 1);
                return range.getBoundingClientRect().top;
            });
            return { content, lineHeight: parseFloat(getComputedStyle(element).lineHeight), tops };
        }, lines);
        assert.equal(content, messageText);
        assert.ok(Math.abs(tops[1] - tops[0] - lineHeight) <= 1, "CRLF starts a new line");
        assert.ok(
            Math.abs(tops[2] - tops[1] - 2 * lineHeight) <= 1,
            "A blank line keeps its vertical space",
        );
    };
    for (const width of [1440, 390]) {
        await withChannels(
            { viewport: { width, height: 900 }, hasTouch: width === 390 },
            async (page) => {
                await waitRows(page, 20);
                const row = rows(page).last().getByRole("button");
                await assertLines(row.locator(".channel-message-text"));
                if (width === 390) await row.tap();
                else await row.press("Enter");
                const text = evidence(page).locator(".channel-evidence-text");
                await text.waitFor();
                await assertLines(text);
                await noOverflow(page);
            },
            "?channel=public",
            { messageText },
        );
    }
});

test("desktop message evidence is an in-flow inspector with a keyboard and pointer resize grip", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            const opener = rows(page).last().getByRole("button");
            await opener.press("Enter");
            const panel = page.getByRole("region", { name: "Packet evidence", exact: true });
            await panel.waitFor();
            const grip = page.getByRole("separator", { name: /resize.*evidence/i });
            await grip.waitFor();
            const [initial, thread, handle] = await Promise.all([
                panel.boundingBox(),
                timeline(page).boundingBox(),
                grip.boundingBox(),
            ]);
            assert.ok(
                handle.width > 0 &&
                    thread.x + thread.width <= handle.x + 1 &&
                    handle.x + handle.width <= initial.x + 1,
            );
            await grip.press("ArrowLeft");
            assert.ok(
                (await panel.boundingBox()).width > initial.width,
                "Keyboard can widen evidence",
            );
            const resized = await panel.boundingBox();
            const target = await grip.boundingBox();
            await page.mouse.move(target.x + target.width / 2, target.y + target.height / 2);
            await page.mouse.down();
            await page.mouse.move(target.x + target.width / 2 + 20, target.y + target.height / 2, {
                steps: 4,
            });
            await page.mouse.up();
            const finalWidth = (await panel.boundingBox()).width;
            assert.ok(finalWidth < resized.width, "Dragging can narrow evidence");
            assert.equal(
                (await grip.boundingBox()).width,
                handle.width,
                "The grip reserves the same space throughout resize",
            );
            await panel.getByRole("button", { name: "Close packet evidence", exact: true }).click();
            await panel.waitFor({ state: "hidden" });
            assert.ok(await opener.evaluate((node) => node === document.activeElement));
            assert.equal(await grip.count(), 0);
            await opener.press("Enter");
            await panel.waitFor();
            assert.ok(
                Math.abs((await panel.boundingBox()).width - finalWidth) < 1,
                "Evidence keeps its preferred width when reopened",
            );
            await noOverflow(page);
        },
        "?channel=public",
    );
});

test("an open message keeps its evidence and conversation when crossing the packet breakpoint", async () => {
    await withChannels(
        { viewport: { width: 1024, height: 844 } },
        async (page, calls) => {
            await waitRows(page, 20);
            const scroller = page.locator(".channels-message-scroll");
            const original = await scroller.elementHandle();
            const opener = rows(page).last().getByRole("button");
            const inspector = page.getByRole("region", { name: "Packet evidence", exact: true });
            const drawer = page.getByRole("dialog", { name: "Packet evidence", exact: true });
            await opener.press("Enter");
            await inspector.getByText(diagnosticMessage, { exact: true }).waitFor();
            await inspector.getByRole("article").first().waitFor();
            await page.setViewportSize({ width: 1023, height: 844 });
            await drawer.getByText(diagnosticMessage, { exact: true }).waitFor();
            assert.ok(await original.evaluate((node) => node.isConnected && node.clientHeight > 0));
            await page.setViewportSize({ width: 1024, height: 844 });
            await inspector.getByRole("article").first().waitFor();
            assert.ok(await original.evaluate((node) => node.isConnected && node.clientHeight > 0));
            assert.equal(
                calls.filter((call) => call.query.includes("meshChannelMessageById")).length,
                1,
            );
            await inspector
                .getByRole("button", { name: "Close packet evidence", exact: true })
                .click();
            await inspector.waitFor({ state: "hidden" });
            assert.ok(await opener.evaluate((node) => node === document.activeElement));
            await noOverflow(page);
        },
        "?channel=public",
    );
});

test("direct receptions retain exact packet identity, observer clocks and honest partial totals", async () => {
    await withChannels(
        {},
        async (page) => {
            await waitRows(page, 20);
            const trigger = rows(page).last().getByRole("button");
            await trigger.press("Enter");
            await evidence(page).getByText("3 loaded of 6 receptions.", { exact: false }).waitFor();
            assert.equal(await page.locator("[data-reception-id]").count(), 3);
            assert.equal(await evidence(page).getByRole("article").count(), 2);
            assert.equal(await evidence(page).getByText("Flood", { exact: true }).count(), 1);
            assert.equal(await evidence(page).getByText("Direct", { exact: true }).count(), 1);
            assert.ok(
                await evidence(page)
                    .getByText("Claimed sender · not a verified node identity", { exact: true })
                    .isVisible(),
            );
            for (const label of ["Sent", "First arrived", "Last arrived"])
                assert.ok(await evidence(page).getByText(label, { exact: true }).isVisible());
            await evidence(page)
                .getByRole("button", { name: "More receptions", exact: true })
                .press("Enter");
            await page.waitForFunction(
                () => document.querySelectorAll("[data-reception-id]").length === 6,
            );
            await evidence(page).getByText("All receptions loaded", { exact: true }).waitFor();
            assert.equal(await evidence(page).getByRole("article").count(), 3);
            assert.ok(
                await evidence(page).getByText("Unknown observer", { exact: true }).isVisible(),
            );
            assert.ok(
                await evidence(page)
                    .getByText("Packet decoding failed", { exact: true })
                    .isVisible(),
            );
            assert.equal(await evidence(page).getByRole("link").count(), 0);
            await page.keyboard.press("Escape");
            await evidence(page).waitFor({ state: "hidden" });
            assert.ok(await trigger.evaluate((node) => node === document.activeElement));
            assert.equal(await page.locator(".channels-workspace img").count(), 0);
            await noOverflow(page);
        },
        "?channel=public",
        { duplicates: true },
    );
});

test("failed history keeps loaded messages and retries only on explicit action", async () => {
    await withChannels(
        {},
        async (page, calls) => {
            await waitRows(page, 20);
            await timeline(page).focus();
            await page.keyboard.press("Home");
            await page.getByRole("button", { name: "Retry history", exact: true }).waitFor();
            assert.equal(await rows(page).count(), 20);
            const failedCount = calls.length;
            await page.keyboard.press("Home");
            await page.setViewportSize({ width: 1400, height: 900 });
            await settled(page);
            assert.equal(calls.length, failedCount);
            await page.getByRole("button", { name: "Retry history", exact: true }).click();
            await waitRows(page, 40);
        },
        "?channel=public",
        { failOnce: "messages-true" },
    );
});

test("directory, message and evidence failures have bounded recovery", async () => {
    for (const kind of ["directory", "messages", "receptions"]) {
        const scenario = { fail: `${kind}-false` };
        await withChannels(
            {},
            async (page) => {
                if (kind === "receptions") {
                    await waitRows(page, 20);
                    await rows(page).last().getByRole("button").click();
                }
                const label =
                    kind === "directory"
                        ? "Retry channels"
                        : kind === "messages"
                          ? "Retry messages"
                          : "Retry receptions";
                await page.getByRole("button", { name: label, exact: true }).waitFor();
                scenario.fail = null;
                await page.getByRole("button", { name: label, exact: true }).press("Enter");
                if (kind === "directory") await browseChannel(page, "Public").waitFor();
                else if (kind === "messages") await waitRows(page, 20);
                else await evidence(page).getByRole("article").first().waitFor();
                await noOverflow(page);
            },
            kind === "directory" ? "" : "?channel=public",
            scenario,
        );
    }
});

test("empty channels, empty evidence and missing URL channel remain distinct", async () => {
    await withChannels(
        {},
        async (page) => {
            await page.getByText("Channel unavailable", { exact: true }).waitFor();
            await page.getByRole("button", { name: "Back to channels", exact: true }).click();
            await page.getByRole("button", { name: "More channels", exact: true }).click();
            await browseChannel(page, "#off-grid").click();
            await page.getByText("No messages in this channel", { exact: true }).waitFor();
            await browseChannel(page, "Field test").click();
            await waitRows(page, 2);
            await rows(page).last().getByRole("button").click();
            await page.getByText("No reception evidence available", { exact: true }).waitFor();
        },
        "?channel=missing",
        { emptyEvidence: true },
    );
    await withChannels(
        {},
        async (page) => {
            await page.getByText("No public channels available", { exact: true }).waitFor();
        },
        "",
        { emptyDirectory: true },
    );
});

test("mobile evidence opens as a drawer over an unchanged conversation", async () => {
    for (const width of [320, 390])
        for (const hasTouch of [false, true]) {
            await withChannels({ viewport: { width, height: 844 }, hasTouch }, async (page) => {
                const directory = page.getByRole("region", { name: "Channels", exact: true });
                const thread = page.getByRole("region", { name: "Public", exact: true });
                const channel = browseChannel(page, "Public");
                const activate = (control) => (hasTouch ? control.tap() : control.press("Enter"));
                await channel.waitFor();
                const bounds = await directory.boundingBox();
                const checkPane = async (pane) => {
                    await pane.waitFor();
                    assert.deepEqual(await pane.boundingBox(), bounds);
                    assert.equal((await pane.locator("header").boundingBox()).height, 56);
                };
                await checkPane(directory);
                await activate(channel);
                await checkPane(thread);
                const back = thread.getByRole("button", { name: "Back to channels", exact: true });
                const backBox = await back.boundingBox();
                assert.equal(backBox.width, 44);
                assert.equal(backBox.height, backBox.width);
                const opener = rows(page).last().getByRole("button");
                const messageTimeline = page.locator(".channels-message-scroll");
                const originalTimeline = await messageTimeline.elementHandle();
                const previousScroll = await messageTimeline.evaluate((node) => node.scrollTop);
                await activate(opener);
                const drawer = page.getByRole("dialog", { name: "Packet evidence", exact: true });
                await drawer.waitFor();
                await drawer.evaluate((node) =>
                    Promise.allSettled(node.getAnimations().map((animation) => animation.finished)),
                );
                assert.equal(await drawer.getAttribute("data-side"), "right");
                assert.equal(await drawer.getAttribute("aria-modal"), "true");
                const drawerBox = await drawer.boundingBox();
                assert.ok(Math.abs(drawerBox.x) <= 1 && Math.abs(drawerBox.y) <= 1);
                assert.ok(
                    Math.abs(drawerBox.width - width) <= 1 && Math.abs(drawerBox.height - 844) <= 1,
                );
                assert.ok(
                    await originalTimeline.evaluate(
                        (node) => node.isConnected && node.clientHeight > 0,
                    ),
                );
                const close = drawer.getByRole("button", {
                    name: "Close packet evidence",
                    exact: true,
                });
                const closeBox = await close.boundingBox();
                assert.ok(closeBox.height >= 44 && closeBox.width >= 44);
                await close.focus();
                await page.keyboard.press("Shift+Tab");
                assert.ok(
                    await drawer.evaluate((node) => node.contains(document.activeElement)),
                    "Keyboard focus stays in the modal",
                );
                if (hasTouch) await close.tap();
                else await page.keyboard.press("Escape");
                await drawer.waitFor({ state: "hidden" });
                await page.waitForFunction(
                    () =>
                        document.activeElement
                            ?.closest("[data-message-id]")
                            ?.getAttribute("data-message-id") === "message-47",
                );
                assert.equal(
                    await messageTimeline.evaluate((node) => node.scrollTop),
                    previousScroll,
                );
                assert.notEqual(await opener.getAttribute("aria-expanded"), "true");
                assert.equal(
                    await page
                        .getByRole("button", { name: /show (details|packet evidence)/i })
                        .count(),
                    0,
                );
                await checkPane(thread);
                await activate(back);
                await checkPane(directory);
                assert.ok(await channel.evaluate((node) => node === document.activeElement));
                await noOverflow(page);
            });
        }
});

test("mobile drill-down, focus recovery, enlarged text and both themes", async () => {
    for (const width of [320, 390, 900, 1440]) {
        for (const colorScheme of ["light", "dark"]) {
            await withChannels(
                {
                    viewport: { width, height: 900 },
                    colorScheme,
                    isMobile: width < 1024,
                    hasTouch: width < 1024,
                },
                async (page) => {
                    await page.evaluate(() => {
                        document.documentElement.style.fontSize = "20px";
                    });
                    const directory = page.getByRole("region", { name: "Channels", exact: true });
                    assert.equal(
                        await directory
                            .locator("header")
                            .getByText("Public", { exact: true })
                            .count(),
                        0,
                    );
                    const more = directory.getByRole("button", {
                        name: "More channels",
                        exact: true,
                    });
                    await more.waitFor();
                    const [navBox, moreBox] = await Promise.all([
                        directory.getByRole("navigation").boundingBox(),
                        more.boundingBox(),
                    ]);
                    const leftInset = moreBox.x - navBox.x;
                    const rightInset = navBox.x + navBox.width - moreBox.x - moreBox.width;
                    assert.ok(
                        leftInset >= 0 && leftInset <= 21 && Math.abs(leftInset - rightInset) <= 1,
                        "Paging spans the directory with matching side insets",
                    );
                    assert.ok(
                        moreBox.height >= 44 && moreBox.height < 55,
                        "Paging is more compact but remains touch-friendly with enlarged text",
                    );
                    await browseChannel(page, "Public").click();
                    await waitRows(page, 20);
                    const trigger = rows(page).last().getByRole("button");
                    await trigger.click();
                    await evidence(page).waitFor();
                    assert.equal(
                        await page
                            .getByRole("dialog", { name: "Packet evidence", exact: true })
                            .isVisible(),
                        width < 1024,
                    );
                    assert.ok(
                        await page.locator(".channels-message-scroll").isVisible(),
                        "The conversation stays in layout behind evidence",
                    );
                    await noOverflow(page);
                    await page
                        .getByRole("button", { name: "Close packet evidence", exact: true })
                        .click();
                    await evidence(page).waitFor({ state: "hidden" });
                    assert.ok(await trigger.evaluate((node) => node === document.activeElement));
                    if (width < 768) {
                        const back = page.getByRole("button", {
                            name: "Back to channels",
                            exact: true,
                        });
                        assert.equal((await back.innerText()).trim(), "←");
                        await back.press("Enter");
                        assert.equal(new URL(page.url()).searchParams.has("channel"), false);
                        assert.ok(
                            await browseChannel(page, "Public").evaluate(
                                (node) => node === document.activeElement,
                            ),
                        );
                        assert.ok(
                            await page
                                .getByRole("navigation", { name: "Channel directory" })
                                .isVisible(),
                        );
                    }
                    await noOverflow(page);
                },
            );
        }
    }
});

test("SDK agent discovers and operates real channel browser controls", async () => {
    await withChannels(
        {},
        async (page) => {
            await browseChannel(page, "Public").waitFor();
            const snapshot = await page.evaluate(async () =>
                (await import("/tests/app-agent.mjs")).agent.snapshot(),
            );
            const controls = snapshot.filter(
                (entry) => !entry.offPage && entry.component !== "more",
            );
            console.log(
                JSON.stringify(
                    controls.map(({ component, label, actions }) => ({
                        component,
                        label,
                        actions,
                    })),
                ),
            );
            assert.ok(
                controls.every((entry) => entry.label),
                JSON.stringify(controls.filter((entry) => !entry.label)),
            );
            assert.ok(
                controls.some((entry) => entry.label === "Browse Public Arrived 10:48 UTC"),
                "The Public channel must be discoverable",
            );
            assert.ok(
                controls.some((entry) => entry.label === "More channels"),
                "Directory paging must be discoverable",
            );
            const act = (steps) =>
                page.evaluate(
                    async (steps) => (await import("/tests/app-agent.mjs")).agent.act({ steps }),
                    steps,
                );
            assert.equal((await act([{ ref: "Browse Public", action: "press" }])).ok, true);
            await waitRows(page, 20);
            const messages = await page.evaluate(async () =>
                (await import("/tests/app-agent.mjs")).agent.snapshot(),
            );
            const matched = messages.filter(
                (entry) =>
                    !entry.offPage &&
                    entry.label?.startsWith("Inspect message from Claimed sender ") &&
                    entry.label.endsWith(diagnosticMessage),
            );
            assert.equal(
                matched.length,
                1,
                "The diagnostic message must have one discoverable control",
            );
            assert.equal((await act([{ ref: matched[0].ref, action: "press" }])).ok, true);
            await evidence(page).getByText(diagnosticMessage, { exact: true }).waitFor();
            assert.equal(
                await page
                    .locator('[data-message-id="message-47"]')
                    .getByRole("button")
                    .getAttribute("aria-expanded"),
                "true",
            );
            await evidence(page)
                .getByRole("button", { name: "More receptions", exact: true })
                .waitFor();
            assert.equal((await act([{ ref: "More receptions", action: "press" }])).ok, true);
            await evidence(page).getByText("All receptions loaded", { exact: true }).waitFor();
            assert.equal((await act([{ ref: "Close packet evidence", action: "press" }])).ok, true);
            await evidence(page).waitFor({ state: "hidden" });
            assert.equal((await act([{ ref: "More channels", action: "press" }])).ok, true);
            await browseChannel(page, "#off-grid").waitFor();
            assert.equal((await act([{ ref: "Browse #off-grid", action: "press" }])).ok, true);
            await page.getByText("No messages in this channel", { exact: true }).waitFor();
        },
        "",
        { agent: true },
    );

    await withChannels(
        { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            await waitRows(page, 20);
            const opened = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const row = agent
                    .snapshot()
                    .find(
                        (entry) =>
                            !entry.offPage && entry.label?.includes("Packet text stays text:"),
                    );
                return row && agent.act({ steps: [{ ref: row.ref, action: "press" }] });
            });
            assert.ok(opened?.ok, opened?.error?.message);
            const drawer = page.getByRole("dialog", { name: "Packet evidence", exact: true });
            await drawer.waitFor();
            const closed = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const drawer = agent
                    .snapshot()
                    .find(
                        (entry) =>
                            !entry.offPage &&
                            entry.component === "drawer" &&
                            entry.label === "Packet evidence",
                    );
                return (
                    drawer &&
                    agent.act({
                        steps: [
                            { ref: drawer.ref, action: "press", args: ["Close packet evidence"] },
                        ],
                    })
                );
            });
            assert.ok(
                closed?.ok,
                closed?.error?.message ?? "Packet evidence drawer must be discoverable",
            );
            await drawer.waitFor({ state: "hidden" });
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                if (
                    !agent
                        .snapshot()
                        .some((entry) => !entry.offPage && entry.label === "Back to channels")
                ) {
                    throw new Error("The icon-only back button must be discoverable");
                }
                return agent.act({ steps: [{ ref: "Back to channels", action: "press" }] });
            });
            assert.equal(result.ok, true, result.error?.message);
            await browseChannel(page, "Public").waitFor();
        },
        "?channel=public",
        { agent: true },
    );
});

test("native touch scrolling loads one older page without moving focus", async () => {
    await withChannels(
        { viewport: { width: 390, height: 900 }, isMobile: true, hasTouch: true },
        async (page) => {
            await waitRows(page, 20);
            await timeline(page).evaluate((node) => {
                node.scrollTop = 160;
            });
            await page.waitForFunction(
                () => document.querySelector(".channels-message-scroll").scrollTop === 160,
            );
            const focused = await page.evaluate(() => document.activeElement?.id);
            const session = await page.context().newCDPSession(page);
            await session.send("Input.dispatchTouchEvent", {
                type: "touchStart",
                touchPoints: [{ x: 190, y: 230 }],
            });
            for (const y of [250, 275, 300, 330, 370, 410])
                await session.send("Input.dispatchTouchEvent", {
                    type: "touchMove",
                    touchPoints: [{ x: 190, y }],
                });
            await session.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
            await waitRows(page, 40);
            assert.equal(await page.evaluate(() => document.activeElement?.id), focused);
            await settled(page);
            assert.equal(await rows(page).count(), 40);
            await session.detach();
            await noOverflow(page);
        },
        "?channel=public",
        { delay: 80 },
    );
});

test("partial directory and reception errors preserve loaded evidence and retry explicitly", async () => {
    for (const kind of ["directory", "receptions"]) {
        const scenario = { fail: `${kind}-true` };
        await withChannels(
            {},
            async (page, calls) => {
                if (kind === "receptions") {
                    await waitRows(page, 20);
                    await rows(page).last().getByRole("button").click();
                    await evidence(page).getByRole("article").first().waitFor();
                }
                await page
                    .getByRole("button", {
                        name: kind === "directory" ? "More channels" : "More receptions",
                        exact: true,
                    })
                    .click();
                const retry = page.getByRole("button", {
                    name: kind === "directory" ? "Retry channels" : "Retry receptions",
                    exact: true,
                });
                await retry.waitFor();
                if (kind === "directory")
                    assert.ok(await browseChannel(page, "Public").isVisible());
                else assert.equal(await page.locator("[data-reception-id]").count(), 3);
                const failedCount = calls.length;
                await page.setViewportSize({ width: 1400, height: 920 });
                await settled(page);
                assert.equal(calls.length, failedCount);
                scenario.fail = null;
                await retry.press("Enter");
                if (kind === "directory") await browseChannel(page, "#off-grid").waitFor();
                else
                    await page.waitForFunction(
                        () => document.querySelectorAll("[data-reception-id]").length === 6,
                    );
                await noOverflow(page);
            },
            kind === "directory" ? "" : "?channel=public",
            scenario,
        );
    }
});

test("unknown channel kind stays distinct and final responsive evidence captures", async () => {
    await mkdir(new URL("../../../.tmp/channels-ui/", import.meta.url), { recursive: true });
    for (const [width, colorScheme] of [
        [1440, "light"],
        [390, "dark"],
    ]) {
        await withChannels(
            {
                viewport: { width, height: 900 },
                colorScheme,
                isMobile: width < 768,
                hasTouch: width < 768,
            },
            async (page) => {
                const fieldTest = browseChannel(page, "Field test");
                await fieldTest.waitFor();
                assert.equal(
                    await fieldTest.locator('[data-glyph="circle-question-mark"]').count(),
                    1,
                );
                await browseChannel(page, "Public").click();
                await waitRows(page, 20);
                await rows(page).last().getByRole("button").click();
                const panel = evidence(page);
                await panel.getByRole("article").first().waitFor();
                if (width < 1024) {
                    await page.waitForFunction(() => {
                        const drawer = document.getElementById("channel-message-evidence");
                        if (!drawer || drawer.hasAttribute("data-starting-style")) return false;
                        for (let element = drawer; element; element = element.parentElement) {
                            if (Number(getComputedStyle(element).opacity) < 1) return false;
                        }
                        return Math.abs(drawer.getBoundingClientRect().x) <= 1;
                    });
                    assert.ok(
                        await panel.evaluate((drawer) => {
                            const pixel = document.createElement("canvas").getContext("2d");
                            pixel.fillStyle = "transparent";
                            pixel.fillStyle = getComputedStyle(drawer).backgroundColor;
                            pixel.fillRect(0, 0, 1, 1);
                            return (
                                pixel.getImageData(0, 0, 1, 1).data[3] === 255 &&
                                drawer.contains(document.elementFromPoint(20, 20))
                            );
                        }),
                        "The open drawer is opaque and sits above the application header",
                    );
                }
                await noOverflow(page);
                if (width === 1440) {
                    assert.ok(
                        await page.getByRole("region", { name: "Public", exact: true }).isVisible(),
                    );
                    assert.ok(
                        await page
                            .getByRole("region", { name: "Packet evidence", exact: true })
                            .isVisible(),
                    );
                }
                await page.screenshot({
                    path: new URL(
                        `../../../.tmp/channels-ui/${width}-${colorScheme}.png`,
                        import.meta.url,
                    ).pathname,
                });
            },
        );
    }
});
