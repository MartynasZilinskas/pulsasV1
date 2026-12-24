import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";
import { mapReceptions, mapReceptionResponse } from "./map-receptions.mjs";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
let browser;

before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
        args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"],
    });
});
after(async () => {
    await browser?.close();
});

async function withIncomingPackets(width, touch, verify) {
    const context = await browser.newContext({
        viewport: { width, height: 900 },
        isMobile: touch,
        hasTouch: touch,
        reducedMotion: "reduce",
        serviceWorkers: "block",
    });
    const errors = [];
    const blocked = [];
    await context.routeWebSocket("**/*", (socket) => socket.close());
    await context.route("**/*", (route) => {
        const target = new URL(route.request().url());
        if (target.origin === "https://tiles.openfreemap.org") return route.abort();
        if (target.origin === origin && target.pathname === "/geography/areas.geojson")
            return route.fulfill({ status: 404 });
        if (target.origin === origin && target.pathname === "/graphql") {
            const { operationName, variables } = route.request().postDataJSON();
            if (operationName === "PacketHistory")
                return route.fulfill({
                    json: { data: mapReceptionResponse(operationName, variables) },
                });
            if (operationName === "InitialMapCenter")
                return route.fulfill({ json: { data: { initialMapCenter: null } } });
            if (operationName === "NodeRegistry")
                return route.fulfill({
                    json: {
                        data: {
                            meshNodes: {
                                edges: [],
                                pageInfo: { hasNextPage: false, endCursor: null },
                            },
                        },
                    },
                });
        }
        if (target.origin !== origin || /^\/(api|graphql)(\/|$)/.test(target.pathname)) {
            blocked.push(target.href);
            return route.abort();
        }
        return route.continue();
    });
    try {
        const page = await context.newPage();
        page.setDefaultTimeout(6000);
        page.on("pageerror", (error) => errors.push(error.message));
        assert.equal((await page.goto(`${origin}/map?packetMode=receptions`)).status(), 200);
        const table = page
            .getByRole("region", { name: "Reception list scroll area", exact: true })
            .getByRole("table", { name: "Packet receptions", exact: true });
        await table.locator("[data-reception-id]").first().waitFor();
        await verify(page, table);
        assert.deepEqual(errors, []);
        assert.deepEqual(blocked, []);
    } finally {
        await context.close();
    }
}

const packetOverview = (page) => page.getByRole("region", { name: "Packet overview", exact: true });
const transportBadge = { name: "T·Direct", exact: true };
const assertTransportExplanation = async (tooltip) => {
    await tooltip.waitFor();
    assert.match(await tooltip.innerText(), /Transport direct.*Follows a supplied path/is);
    assert.doesNotMatch(await tooltip.innerText(), /Scope:/i);
    assert.doesNotMatch(await tooltip.innerText(), /with transport codes/i);
    assert.ok(
        await tooltip.evaluate((node) => node.scrollWidth <= node.clientWidth + 1),
        "Tooltip text wraps in the box",
    );
};

test("Map table transport and type badges remain separate from reception activation and explain real transport without inventing scope", async () => {
    await withIncomingPackets(1440, false, async (page, table) => {
        const row = table
            .getByRole("row")
            .filter({ has: page.getByRole("button", transportBadge) })
            .first();
        const transport = row.getByRole("button", transportBadge);
        const type = row.getByRole("button", { name: "Text", exact: true });
        const tooltip = page.getByRole("tooltip");
        const label = transport.getByText("T·Direct", { exact: true });
        assert.ok(
            await label.evaluate((node) => node.scrollWidth <= node.clientWidth + 1),
            "The transport label fits in the badge",
        );
        const surface = (node) => {
            const { backgroundColor, borderTopColor, borderTopWidth } = getComputedStyle(node);
            return {
                backgroundColor,
                visibleBorder:
                    parseFloat(borderTopWidth) > 0 && borderTopColor !== "rgba(0, 0, 0, 0)",
            };
        };
        assert.deepEqual(await transport.evaluate(surface), await type.evaluate(surface));
        assert.deepEqual(await transport.evaluate(surface), {
            backgroundColor: "rgba(0, 0, 0, 0)",
            visibleBorder: false,
        });
        await transport.hover();
        await assertTransportExplanation(tooltip);
        assert.equal(await packetOverview(page).count(), 0);
        await page.keyboard.press("Escape");
        await tooltip.waitFor({ state: "hidden" });

        await page.mouse.move(0, 0);
        await type.focus();
        await page.keyboard.press("Tab");
        assert.ok(await transport.evaluate((node) => node === document.activeElement));
        await assertTransportExplanation(tooltip);
        assert.equal(await packetOverview(page).count(), 0);
        await page.keyboard.press("Escape");
        await tooltip.waitFor({ state: "hidden" });
        await page.keyboard.press("Shift+Tab");
        assert.ok(await type.evaluate((node) => node === document.activeElement));
        await tooltip.filter({ hasText: "TXT_MSG" }).waitFor();
        assert.equal(await type.getAttribute("aria-describedby"), await tooltip.getAttribute("id"));
        assert.notEqual(
            await transport.getAttribute("aria-describedby"),
            await tooltip.getAttribute("id"),
        );
        await page.keyboard.press("Shift+Tab");
        assert.ok(await row.evaluate((node) => node === document.activeElement));

        const newest = table.locator(`[data-reception-id="${mapReceptions[1].id}"]`);
        await newest.getByText("Tag 1", { exact: true }).dblclick();
        assert.ok(
            await page.evaluate(() => getSelection()?.toString()),
            "The interactive table keeps summary text selectable",
        );
        assert.equal(await packetOverview(page).count(), 0);
    });
});

test("Map table touch tooltips stay inside the viewport and do not open reception details", async () => {
    for (const width of [1024, 320]) {
        await withIncomingPackets(width, true, async (page, table) => {
            const compact = width === 320;
            const row = table.locator(`[data-reception-id="${mapReceptions[0].id}"]`);
            const type = row.getByRole("button", { name: "Text", exact: true });
            const summary = row.getByText("Source aa · Destination bb", { exact: true });
            assert.equal(await summary.getAttribute("title"), "Source aa · Destination bb");
            const tooltip = page.getByRole("tooltip");
            const checkBounds = async () => {
                const bounds = await tooltip.boundingBox();
                assert.ok(bounds && bounds.x >= 0 && bounds.x + bounds.width <= width);
                assert.ok(
                    await tooltip.evaluate((node) => node.scrollWidth <= node.clientWidth + 1),
                );
                assert.equal(await packetOverview(page).count(), 0);
                assert.equal(await page.getByRole("dialog", { name: /reception/i }).count(), 0);
            };
            if (compact) {
                assert.deepEqual(await table.getByRole("columnheader").allTextContents(), [
                    "Age",
                    "Type",
                    "Summary",
                ]);
            } else {
                const list = page.getByRole("region", {
                    name: "Reception list scroll area",
                    exact: true,
                });
                await page.evaluate(() => {
                    document.documentElement.style.fontSize = "32px";
                });
                assert.ok(
                    await list.evaluate((node) => {
                        node.scrollLeft = node.scrollWidth;
                        return node.scrollLeft > 0 && node.scrollWidth > node.clientWidth;
                    }),
                    "The full Map table is horizontally scrolled with enlarged text",
                );
                await row.getByRole("button", transportBadge).tap();
                await assertTransportExplanation(tooltip);
                await checkBounds();
                await page.keyboard.press("Escape");
                await tooltip.waitFor({ state: "hidden" });
            }
            await type.tap();
            await tooltip.filter({ hasText: "TXT_MSG" }).waitFor();
            await checkBounds();
            await type.tap();
            await tooltip.waitFor({ state: "hidden" });
        });
    }
});
