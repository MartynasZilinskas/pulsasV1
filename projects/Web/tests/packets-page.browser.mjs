import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
let browser;
before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
        ignoreDefaultArgs: ["--hide-scrollbars"],
        args: ["--disable-features=OverlayScrollbar"],
    });
});
after(async () => {
    await browser?.close();
});

async function withPackets(options, verify, agent = false) {
    const page = await browser.newPage({
        viewport: { width: 1440, height: 900 },
        reducedMotion: "reduce",
        ...options,
    });
    const errors = [];
    const blocked = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.routeWebSocket("**/*", (socket) => socket.close());
    await page.route("**/*", async (route) => {
        const request = route.request();
        const target = new URL(request.url());
        if (target.origin === origin && target.pathname === "/src/routes/packets/page.tsx") {
            return route.fulfill({
                contentType: "text/javascript",
                body: 'export { PacketTrafficDemoWorkspace as default } from "/stories/packets/packet-traffic-demo-workspace.tsx";',
            });
        }
        if (
            target.origin !== origin ||
            /^\/(api|graphql)(\/|$)/.test(target.pathname) ||
            (["fetch", "xhr"].includes(request.resourceType()) &&
                !target.pathname.startsWith("/src/"))
        ) {
            blocked.push(target.href);
            return route.abort();
        }
        if (agent && request.isNavigationRequest()) {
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
        assert.equal((await page.goto(`${origin}/packets`)).status(), 200);
        await page.getByRole("heading", { name: "Packets", level: 1 }).waitFor();
        await page.locator("[data-reception-id]").first().waitFor();
        await verify(page);
        assert.deepEqual(errors, []);
        assert.deepEqual(blocked, []);
    } finally {
        await page.close();
    }
}

const rows = (page) => page.locator("[data-reception-id]");
const filterRail = (page) => page.getByRole("region", { name: "Packet filters", exact: true });
const filterDrawer = (page) => page.getByRole("dialog", { name: "Packet filters", exact: true });
const filters = (page) => filterRail(page).or(filterDrawer(page));
const openFilterSection = async (container, name) => {
    const heading = container.getByRole("button", { name, exact: true });
    if ((await heading.getAttribute("aria-expanded")) === "false") await heading.press("Enter");
};
const showFilters = (page) => page.getByRole("button", { name: "Show filters", exact: true });
const hideFilters = (page) => page.getByRole("button", { name: "Hide filters", exact: true });
const closeFilters = (page) =>
    page.getByRole("button", { name: "Close filters", exact: true }).or(hideFilters(page));
const inspector = (page) => page.getByRole("region", { name: "Reception details", exact: true });
const serverArrival = (details) => details.locator('dt:text-is("Server arrival") + dd time');
const resizeFilters = (page) =>
    page.getByRole("separator", { name: "Resize packet filters", exact: true });
const resizeDetails = (page) =>
    page.getByRole("separator", { name: "Resize reception details", exact: true });
const detailDrawer = (page) => page.getByRole("dialog", { name: "Reception details", exact: true });
const showDetails = (page) => page.getByRole("button", { name: "Show details", exact: true });
const hideDetails = (container) =>
    container.getByRole("button", { name: "Hide details", exact: true });
const resetFilters = (page) => page.getByRole("button", { name: "Clear filters", exact: true });
const scroller = (page) => page.getByRole("region", { name: "Reception list scroll area" });
const histogram = (page) => page.getByRole("figure", { name: /^All sample receptions over time/ });
const textFitsOnOneLine = (locator) =>
    locator.evaluate((node) => {
        const text = document.createRange();
        text.selectNodeContents(node);
        const [rect, extra] = [...text.getClientRects()];
        const box = node.getBoundingClientRect();
        return rect && !extra && rect.left >= box.left && rect.right <= box.right;
    });
async function verifyDrawerEdge(drawer, side, viewport) {
    await drawer.waitFor();
    await drawer.evaluate((node) =>
        Promise.allSettled(node.getAnimations().map((animation) => animation.finished)),
    );
    assert.equal(await drawer.getAttribute("data-side"), side);
    assert.equal(await drawer.getAttribute("aria-modal"), "true");
    const box = await drawer.boundingBox();
    assert.ok(
        Math.abs(box.y) <= 1 && Math.abs(box.height - viewport.height) <= 1,
        "Drawer fills the viewport vertically",
    );
    assert.ok(
        side === "left" ? Math.abs(box.x) <= 1 : Math.abs(box.x + box.width - viewport.width) <= 1,
        `Drawer anchors to the ${side} edge`,
    );
    assert.ok(
        Math.abs(box.width - viewport.width) <= 1,
        "Mobile drawers fill the viewport horizontally",
    );
}
async function verifyFilterControls(page) {
    const search = page.getByRole("searchbox", { name: "Search by packet code", exact: true });
    const toggle = showFilters(page).or(hideFilters(page));
    const chartToggle = page.getByRole("button", { name: "Hide histogram", exact: true });
    assert.equal(await search.getAttribute("placeholder"), "Search packet by code…");
    assert.equal(await toggle.count(), 1);
    for (const control of [search, toggle, chartToggle]) {
        assert.ok(await control.isVisible());
        await control.scrollIntoViewIfNeeded();
        assert.ok(
            await control.evaluate((node) => {
                const box = node.getBoundingClientRect();
                return node.contains(
                    document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2),
                );
            }),
            "Search and paired filter controls must be reachable within their scroll region",
        );
    }
    assert.ok(await histogram(page).isVisible());
    assert.equal(
        await page.locator(".ks-traffic-hash-control .ks-traffic-filter-toggle").count(),
        0,
    );
    return { search };
}
async function noDocumentOverflow(page) {
    assert.ok(
        await page.evaluate(
            () =>
                document.documentElement.scrollWidth <= innerWidth &&
                document.documentElement.scrollHeight <= innerHeight,
        ),
        "Only workspace regions should scroll",
    );
    const table = await scroller(page).boundingBox();
    const nav = page.getByRole("navigation", { name: "Main navigation" });
    const fixed = await nav.evaluate((node) => getComputedStyle(node).position === "fixed");
    const footer = page.getByRole("contentinfo");
    const edge = fixed ? await nav.boundingBox() : await footer.boundingBox();
    assert.equal(await footer.isVisible(), !fixed, "The credit bar is desktop-only");
    assert.ok(
        table.height > 40 && Math.abs(table.y + table.height - edge.y) <= 1,
        "Receptions extend to the navigation or desktop credit bar",
    );
    assert.ok(
        Math.abs(edge.y + edge.height - page.viewportSize().height) <= 1,
        "The bottom bar is flush with the viewport",
    );
}

test("the desktop credit bar stays compact and disappears at the bottom navigation breakpoint", async () => {
    for (const width of [1440, 1024, 1023, 390, 320]) {
        for (const fontSize of [16, 20]) {
            await withPackets(
                {
                    viewport: { width, height: 900 },
                    isMobile: width < 1024,
                    hasTouch: width < 1024,
                },
                async (page) => {
                    await page.evaluate((size) => {
                        document.documentElement.style.fontSize = `${size}px`;
                    }, fontSize);
                    await noDocumentOverflow(page);
                    if (width < 1024) return;
                    const footer = page.getByRole("contentinfo");
                    assert.match(await footer.innerText(), /Pulsas\s*·\s*Atviras Tinklas/);
                    const bounds = await footer.boundingBox();
                    const scale = fontSize / 16;
                    assert.ok(
                        Math.abs(bounds.height - 30 * scale) < 1,
                        `Credit footer must be 30px at standard text size and scale with text; at ${width}px / ${fontSize}px text got ${bounds.height}px`,
                    );
                    assert.ok(
                        await footer.evaluate((node, size) => {
                            const style = getComputedStyle(node);
                            const box = node.getBoundingClientRect();
                            const range = document.createRange();
                            range.selectNodeContents(node);
                            return (
                                parseFloat(style.fontSize) === size * 0.6875 &&
                                [...range.getClientRects()].every(
                                    (rect) =>
                                        rect.x >= box.x &&
                                        rect.right <= box.right &&
                                        rect.y >= box.y &&
                                        rect.bottom <= box.bottom,
                                )
                            );
                        }, fontSize),
                        "Footer typography must remain readable and fully contained",
                    );
                },
            );
        }
    }
});

test("desktop packets fills the viewport and toggles its in-flow filter rail", async () => {
    await withPackets({}, async (page) => {
        await noDocumentOverflow(page);
        assert.ok(await page.getByRole("table", { name: "Packet receptions" }).isVisible());
        assert.ok(await histogram(page).isVisible());
        assert.match(
            await page.getByRole("contentinfo").innerText(),
            /Pulsas\s*·\s*Atviras Tinklas/,
        );
        assert.equal(await page.locator(".packets-page > header").count(), 0);
        assert.doesNotMatch(
            await page.getByRole("main").innerText(),
            /Fixture data.*No live connection/,
        );
        assert.ok(await page.getByText("Sample receptions", { exact: true }).isVisible());
        const list = await scroller(page).boundingBox();
        assert.equal(await hideFilters(page).getAttribute("aria-expanded"), "true");
        for (const label of ["Packet type", "Scope", "Observer", "Region"]) {
            assert.equal(
                await filterRail(page)
                    .getByRole("button", { name: label, exact: true })
                    .getAttribute("aria-expanded"),
                "false",
            );
        }
        await hideFilters(page).press("Enter");
        await filters(page).waitFor({ state: "hidden" });
        assert.ok(await showFilters(page).evaluate((node) => node === document.activeElement));
        assert.ok((await scroller(page).boundingBox()).width > list.width);
        await showFilters(page).press("Enter");
        await filterRail(page).waitFor();
        assert.deepEqual(await scroller(page).boundingBox(), list);
        const loaded = page.locator(".packets-results-count");
        assert.equal(await loaded.innerText(), "32 receptions loaded");
        await scroller(page).evaluate((node) => {
            node.scrollTop = node.scrollHeight;
        });
        await loaded.filter({ hasText: /^64 receptions loaded$/ }).waitFor();
        await noDocumentOverflow(page);
    });
});

test("the compact overview keeps accessible names and uses a neutral histogram toggle", async () => {
    for (const colorScheme of ["light", "dark"]) {
        await withPackets({ colorScheme }, async (page) => {
            await verifyFilterControls(page);
            const visibleSearchLabel = page
                .locator("label")
                .filter({ hasText: /^Search by packet code$/ });
            const visibleChartCaption = histogram(page).locator("figcaption");
            const visibleListHeading = page.getByRole("heading", {
                name: "Packet receptions",
                exact: true,
            });
            for (const label of [visibleSearchLabel, visibleChartCaption, visibleListHeading]) {
                const box = await label.boundingBox();
                assert.ok(
                    !box || box.height <= 1,
                    "Removing visible labels must reclaim their layout space",
                );
            }
            const color = (locator) => locator.evaluate((node) => getComputedStyle(node).color);
            const neutral = await color(hideFilters(page));
            const hide = page.getByRole("button", { name: "Hide histogram", exact: true });
            assert.equal(await color(hide), neutral);
            await hide.press("Enter");
            const show = page.getByRole("button", { name: "Show histogram", exact: true });
            assert.equal(await color(show), neutral);
            assert.ok(
                await show.evaluate((node) => node.matches(":focus-visible")),
                "Keyboard focus is retained when hiding the histogram",
            );
        });
    }
});

test("histogram hover does not expand or obscure the overview at a short desktop viewport", async () => {
    await withPackets(
        { viewport: { width: 1536, height: 420 }, colorScheme: "dark" },
        async (page) => {
            const overview = page.locator(".ks-traffic-overview");
            const bounds = () =>
                overview.evaluate((node) => ({
                    width: node.clientWidth,
                    height: node.clientHeight,
                    scrollWidth: node.scrollWidth,
                    scrollHeight: node.scrollHeight,
                    scrollTop: node.scrollTop,
                }));
            const bins = overview.locator("[data-histogram-bucket]");
            const tooltip = page.locator(".time-histogram-inspect");
            const count = await bins.count();
            await bins.nth(Math.floor(count / 2)).scrollIntoViewIfNeeded();
            const before = await bounds();
            const historyBefore = await scroller(page).boundingBox();
            for (const index of [Math.floor(count / 2), 0, count - 1]) {
                await bins.nth(index).hover();
                await tooltip.waitFor({ timeout: 4000 });
                assert.deepEqual(
                    await bounds(),
                    before,
                    "Hover must not change overview scroll geometry",
                );
                assert.deepEqual(
                    await scroller(page).boundingBox(),
                    historyBefore,
                    "Hover must not move the results",
                );
                const popup = await tooltip.boundingBox();
                assert.ok(
                    popup.y >= 0 && popup.y + popup.height <= historyBefore.y,
                    "The readout must stay above the results",
                );
                assert.ok(
                    popup.x >= 0 && popup.x + popup.width <= 1536,
                    "The readout must stay inside the viewport horizontally",
                );
            }
            await page.mouse.move(0, 0);
            await tooltip.waitFor({ state: "hidden" });
        },
    );
});

test("packet code search, filters and reset compose without losing search or filter state", async () => {
    await withPackets({}, async (page) => {
        const search = page.getByRole("searchbox", { name: "Search by packet code", exact: true });
        const reset = resetFilters(page);
        assert.equal(await reset.count(), 0);
        await search.fill("a41000");
        assert.equal(await reset.count(), 0);
        await page.waitForFunction(
            () => document.querySelectorAll("[data-reception-id]").length === 2,
        );
        assert.ok(
            (await rows(page).locator(".packet-reception-code").allTextContents()).every(
                (code) => code === "A41000",
            ),
        );
        assert.equal(
            await rows(page).first().locator(".packet-reception-code").innerText(),
            "A41000",
        );
        await page.getByRole("button", { name: "Clear packet code search", exact: true }).click();
        assert.equal(await search.inputValue(), "");
        assert.ok(await search.evaluate((node) => node === document.activeElement));
        assert.equal(await reset.count(), 0);
        await openFilterSection(filters(page), "Packet type");
        const type = filters(page).getByRole("checkbox", { name: "Text", exact: true });
        await type.focus();
        await page.keyboard.press("Space");
        assert.equal(await type.getAttribute("aria-checked"), "true");
        await closeFilters(page).click();
        await filters(page).waitFor({ state: "hidden" });
        assert.ok(
            (
                await rows(page)
                    .locator("[data-packet-type]")
                    .evaluateAll((nodes) => nodes.map((node) => node.dataset.packetType))
            ).every((value) => value === "0x02"),
        );
        assert.ok(await reset.isVisible(), "A filter alone makes Clear filters available");
        assert.equal(await showFilters(page).locator(".packets-filter-count").innerText(), "1");
        await search.fill("not-a-code");
        assert.ok(
            await page
                .getByText("No receptions match the current filters.", { exact: true })
                .isVisible(),
        );
        await reset.press("Enter");
        assert.equal(await reset.count(), 0);
        assert.equal(await search.inputValue(), "not-a-code");
        assert.ok(await showFilters(page).evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Enter");
        await openFilterSection(filters(page), "Packet type");
        assert.equal(await type.getAttribute("aria-checked"), "false");
        await noDocumentOverflow(page);
    });
});

test("histogram can be hidden and restored without clearing the arrival range or search", async () => {
    for (const width of [1440, 390]) {
        await withPackets(
            { viewport: { width, height: 900 }, isMobile: width < 768, hasTouch: width < 768 },
            async (page) => {
                const { search } = await verifyFilterControls(page);
                await search.fill("a41000");
                if (width < 768) await showFilters(page).press("Enter");
                await filters(page).getByRole("button", { name: "Edit arrival time" }).click();
                const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
                await editor.getByLabel("From", { exact: true }).fill("2026-11-19 16:00");
                await editor.getByLabel("To", { exact: true }).fill("2026-11-19 16:15");
                await editor.getByRole("button", { name: "Apply range" }).click();
                await editor.waitFor({ state: "hidden" });
                await closeFilters(page).click();
                await filters(page).waitFor({ state: "hidden" });
                const applied = page.locator(".time-histogram-brush[data-applied]");
                assert.ok(await applied.isVisible());
                const before = await scroller(page).boundingBox();
                const matches = await rows(page).evaluateAll((nodes) =>
                    nodes.map((node) => node.dataset.receptionId),
                );
                assert.ok(matches.length > 0);
                await page.getByRole("button", { name: "Hide histogram", exact: true }).click();
                await histogram(page).waitFor({ state: "hidden" });
                const show = page.getByRole("button", { name: "Show histogram", exact: true });
                assert.ok(await show.evaluate((node) => node === document.activeElement));
                assert.ok((await scroller(page).boundingBox()).height > before.height);
                assert.equal(await search.inputValue(), "a41000");
                assert.deepEqual(
                    await rows(page).evaluateAll((nodes) =>
                        nodes.map((node) => node.dataset.receptionId),
                    ),
                    matches,
                );
                await show.press("Space");
                await histogram(page).waitFor();
                assert.ok(await applied.isVisible());
            },
        );
    }
});

test("arrival editor validates and applies a range; histogram zoom shares the filter", async () => {
    await withPackets({}, async (page) => {
        await page.getByRole("button", { name: "Edit arrival time" }).click();
        const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
        await editor.getByRole("button", { name: "Apply range", exact: true }).click();
        assert.equal(
            await editor.getByLabel("From", { exact: true }).getAttribute("aria-invalid"),
            "true",
        );
        assert.ok(
            await editor
                .getByLabel("From", { exact: true })
                .evaluate((node) => node === document.activeElement),
        );
        await editor.getByLabel("From", { exact: true }).fill("2026-11-19 16:14:43");
        await editor.getByLabel("To", { exact: true }).fill("2026-11-19 16:15");
        await editor.getByRole("button", { name: "Apply range", exact: true }).click();
        assert.equal(await rows(page).count(), 1);
        assert.equal(
            await rows(page).first().locator("time").getAttribute("datetime"),
            "2026-11-19T14:14:43.928Z",
        );
        const search = page.getByRole("searchbox", { name: "Search by packet code" });
        await openFilterSection(filters(page), "Packet type");
        await openFilterSection(filters(page), "Region");
        const types = filters(page).getByRole("group", { name: "Packet type options" });
        const regions = filters(page).getByRole("group", { name: "Region options" });
        const advert = types.getByRole("checkbox", { name: "Advert", exact: true });
        await search.fill("a41000");
        await regions.getByRole("checkbox", { name: "KUN", exact: true }).click();
        await types.getByRole("button", { name: "Only Text", exact: true }).click();
        assert.equal(await rows(page).count(), 0);
        await types.getByRole("button", { name: "Only Advert", exact: true }).click();
        assert.equal(
            await regions
                .getByRole("checkbox", { name: "KUN", exact: true })
                .getAttribute("aria-checked"),
            "true",
        );
        await page.getByRole("button", { name: "Edit arrival time" }).click();
        await editor.getByLabel("From", { exact: true }).fill("2026-11-19 16:00:10");
        await editor.getByRole("button", { name: "Apply range", exact: true }).click();
        assert.deepEqual(
            await rows(page).evaluateAll((nodes) => nodes.map((node) => node.dataset.receptionId)),
            ["reception-0-1"],
        );
        await regions.getByRole("button", { name: "Only VNO", exact: true }).click();
        assert.equal(
            await rows(page).count(),
            0,
            "The otherwise matching VNO reception precedes the lower arrival bound",
        );
        await regions.getByRole("checkbox", { name: "VNO", exact: true }).click();
        assert.equal(await rows(page).count(), 1);
        await page.getByRole("button", { name: "Clear arrival time" }).click();
        assert.equal(await search.inputValue(), "a41000");
        assert.equal(await advert.getAttribute("aria-checked"), "true");
        assert.equal(
            await rows(page).count(),
            2,
            "Clearing arrival time restores matches without resetting other filters",
        );
        assert.equal(await page.locator(".time-histogram-brush[data-applied]").count(), 0);
        assert.equal(await editor.isVisible(), false);
        await resetFilters(page).click();
        await page.getByRole("button", { name: "Clear packet code search" }).click();
        await closeFilters(page).click();
        await page.locator("[data-histogram-bucket]").nth(1).click();
        await page.getByRole("button", { name: "Zoom", exact: true }).click();
        assert.ok(await page.locator(".time-histogram-brush[data-applied]").isVisible());
        await resetFilters(page).click();
        assert.equal(await page.locator(".time-histogram-brush[data-applied]").count(), 0);
        assert.equal(await resetFilters(page).count(), 0);
        const bins = page.locator("[data-histogram-bucket]");
        const start = await bins.nth(1).boundingBox();
        const end = await bins.nth(4).boundingBox();
        await page.mouse.move(start.x + start.width / 2, start.y + start.height / 2);
        await page.mouse.down();
        await page.mouse.move(end.x + end.width / 2, end.y + end.height / 2, { steps: 4 });
        await page.mouse.up();
        await page.getByRole("button", { name: "Zoom", exact: true }).click();
        assert.ok(await page.locator(".time-histogram-brush[data-applied]").isVisible());
        const range = page.getByRole("status", { name: "Active time range" }).locator("time");
        assert.deepEqual(await range.evaluateAll((nodes) => nodes.map((node) => node.dateTime)), [
            "2026-11-19T14:15:00.000Z",
            "2026-11-19T15:15:00.000Z",
        ]);
    });
});

test("arrival field uses compact endpoint rows and reserves a separate clear slot", async () => {
    for (const [width, fontSize] of [
        [1440, 16],
        [1024, 16],
        [390, 16],
        [320, 24],
        [1440, 24],
    ]) {
        await withPackets(
            { viewport: { width, height: 900 }, isMobile: width < 1024, hasTouch: width < 1024 },
            async (page) => {
                await page.evaluate((size) => {
                    document.documentElement.style.fontSize = `${size}px`;
                }, fontSize);
                if (width < 1024) await showFilters(page).click();
                if (width === 1024) await resizeFilters(page).press("Home");
                const field = filters(page).locator(".ks-arrival-field");
                const edit = field.getByRole("button", { name: /^Edit arrival time · Vilnius/i });
                const clear = field.getByRole("button", {
                    name: "Clear arrival time",
                    exact: true,
                });
                const calendarIcon = edit.locator('svg[aria-hidden="true"]');
                const next = filters(page).getByRole("button", {
                    name: "Packet type",
                    exact: true,
                });
                await field.scrollIntoViewIfNeeded();
                const geometry = async () => {
                    const fieldBox = await field.boundingBox();
                    return {
                        field: { width: fieldBox.width, height: fieldBox.height },
                        trigger: await edit.evaluate((node) => ({
                            width: node.getBoundingClientRect().width,
                            height: node.getBoundingClientRect().height,
                        })),
                        nextOffset: (await next.boundingBox()).y - fieldBox.y,
                    };
                };
                assert.equal(await clear.isVisible(), false);
                assert.ok(
                    await calendarIcon.isVisible(),
                    "The edit action has a visible calendar instead of a dropdown arrow",
                );
                const empty = await geometry();
                await field.getByText("All times", { exact: true }).click();
                const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
                await editor.getByLabel("From", { exact: true }).fill("2026-11-19 16:14:43");
                await editor.getByLabel("To", { exact: true }).fill("2026-11-20 18:15:59");
                await editor.getByRole("button", { name: "Apply range", exact: true }).click();
                await editor.waitFor({ state: "hidden" });
                await page.mouse.move(0, 0);
                assert.ok(
                    await clear.isVisible(),
                    "An applied range exposes the clear button without hover",
                );
                const editIconBox = await calendarIcon.boundingBox();
                const clearBox = await clear.boundingBox();
                const clearIconBox = await clear.locator("svg").boundingBox();
                assert.ok(
                    editIconBox.x + editIconBox.width <= clearBox.x,
                    "The calendar and clear actions must not overlap",
                );
                assert.ok(
                    Math.abs(
                        editIconBox.y +
                            editIconBox.height / 2 -
                            clearIconBox.y -
                            clearIconBox.height / 2,
                    ) <= 1,
                    "The clear and calendar icons line up vertically",
                );
                assert.ok(
                    await clear.evaluate((button) =>
                        [button, ...button.querySelectorAll("span")].every((node) => {
                            const style = getComputedStyle(node);
                            return (
                                style.backgroundColor === "rgba(0, 0, 0, 0)" &&
                                style.borderTopWidth === "0px" &&
                                style.boxShadow === "none"
                            );
                        }),
                    ),
                    "The clear icon has no button chrome at rest",
                );
                if (width < 1024)
                    assert.ok(
                        clearBox.width >= 44 && clearBox.height >= 44,
                        "The clear button has a full touch target",
                    );
                const applied = await geometry();
                if (width >= 1024) {
                    assert.equal(applied.field.width, empty.field.width);
                    assert.ok(
                        applied.field.height > empty.field.height,
                        "The desktop field expands only when a range is applied",
                    );
                } else {
                    assert.deepEqual(
                        applied,
                        empty,
                        `Selection must preserve mobile geometry at ${width}px / ${fontSize}px text`,
                    );
                }
                assert.ok(await edit.evaluate((node) => node === document.activeElement));
                assert.deepEqual(
                    await field
                        .locator("time")
                        .evaluateAll((nodes) => nodes.map((node) => node.getAttribute("datetime"))),
                    ["2026-11-19T14:14:43.000Z", "2026-11-20T16:15:59.000Z"],
                );
                assert.match(await edit.innerText(), /16:14:43/);
                assert.match(await edit.innerText(), /18:15:59/);
                assert.match(await edit.innerText(), /Vilnius/);
                for (const label of ["From", "To"]) {
                    assert.ok(
                        await textFitsOnOneLine(field.getByText(label, { exact: true })),
                        `${label} stays on one line`,
                    );
                }
                const endpointLayout = await field.locator("time").evaluateAll((nodes) =>
                    nodes.map((node) => {
                        const [date, time] = [...node.children].map((child) =>
                            child.getBoundingClientRect(),
                        );
                        const gap = parseFloat(getComputedStyle(node).columnGap);
                        return {
                            fits: date.width + gap + time.width <= node.clientWidth,
                            inline: Math.abs(date.y - time.y) < 1,
                        };
                    }),
                );
                for (const endpoint of endpointLayout)
                    assert.equal(
                        endpoint.inline,
                        endpoint.fits,
                        "Date and time should share a row whenever they fit",
                    );
                if (fontSize === 16 && width !== 1024)
                    assert.ok(
                        endpointLayout.every((endpoint) => endpoint.inline),
                        "Standard sidebar and mobile must show one row per endpoint",
                    );
                assert.equal(
                    await field.locator("button button, button a, button input").count(),
                    0,
                );
                assert.ok(
                    await field.evaluate((node) => node.scrollWidth <= node.clientWidth),
                    "The range must fit the field",
                );
                assert.ok(
                    await field.locator("time > span").evaluateAll((nodes) =>
                        nodes.every((node) => {
                            const range = document.createRange();
                            range.selectNodeContents(node);
                            const boxes = [...range.getClientRects()];
                            const field = node.closest(".ks-arrival-field").getBoundingClientRect();
                            return (
                                boxes.length === 1 &&
                                boxes[0].left >= field.left &&
                                boxes[0].right <= field.right
                            );
                        }),
                    ),
                    "Date and time tokens must remain whole and visible",
                );
                await page.keyboard.press("Tab");
                assert.ok(await clear.evaluate((node) => node === document.activeElement));
                await page.keyboard.press("Space");
                assert.deepEqual(
                    await geometry(),
                    empty,
                    `Clearing must preserve geometry at ${width}px / ${fontSize}px text`,
                );
                assert.ok(await edit.evaluate((node) => node === document.activeElement));
                assert.equal(await clear.isVisible(), false);
                assert.match(await edit.innerText(), /All times/);
                await edit.press("Enter");
                await editor.getByLabel("From", { exact: true }).fill("2026-11-03 00:00");
                await editor.getByLabel("To", { exact: true }).fill("2026-11-29 23:59:59");
                await editor.getByRole("button", { name: "Apply range", exact: true }).click();
                await editor.waitFor({ state: "hidden" });
                assert.deepEqual(
                    await geometry(),
                    applied,
                    "Mixed minute/second precision must not change the applied field height",
                );
                await field.getByText("23:59:59", { exact: true }).click();
                await editor.waitFor();
                await page.keyboard.press("Escape");
                await editor.waitFor({ state: "hidden" });
                if (width < 1024) await clear.tap();
                else await clear.click();
                assert.deepEqual(await geometry(), empty);
                await edit.press("Space");
                await editor.waitFor();
                await page.keyboard.press("Escape");
                await editor.waitFor({ state: "hidden" });
                assert.ok(await edit.evaluate((node) => node === document.activeElement));
                await closeFilters(page).click();
                await noDocumentOverflow(page);
            },
        );
    }
});

test("desktop reception details opens an inline inspector, browses, and restores focus to its opener", async () => {
    await withPackets({}, async (page) => {
        const first = rows(page).first();
        await first.locator("td").first().click();
        const details = inspector(page);
        await details.waitFor();
        const timestamp = serverArrival(details);
        const initial = await timestamp.getAttribute("datetime");
        await page.keyboard.press("ArrowDown");
        assert.notEqual(await timestamp.getAttribute("datetime"), initial);
        await details.getByRole("button", { name: "Previous", exact: true }).click();
        assert.equal(await timestamp.getAttribute("datetime"), initial);
        const code = details.locator(".packet-identity-line code");
        await code.dblclick();
        assert.equal(
            await page.evaluate(() => window.getSelection().toString()),
            await code.innerText(),
            "The details overview text is selectable",
        );
        await details.getByRole("button", { name: "Close reception details" }).click();
        await details.waitFor({ state: "hidden" });
        assert.ok(await first.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Space");
        await details.waitFor();
        assert.ok(await first.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Space");
        await details.waitFor({ state: "hidden" });
        assert.equal(await first.getAttribute("aria-current"), "true");
        assert.ok(await first.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Space");
        await details.waitFor();
        const second = rows(page).nth(1);
        await second.press("Space");
        assert.equal(await second.getAttribute("aria-current"), "true");
        await page.keyboard.press("Escape");
        await details.waitFor({ state: "hidden" });
    });
});

test("desktop packet row opens details from any cell, including text and badges", async () => {
    await withPackets({}, async (page) => {
        const row = rows(page).first();
        const details = inspector(page);
        const cells = row.getByRole("cell");
        assert.equal(await cells.count(), 6);
        for (const cell of await cells.all()) {
            await cell.locator(":scope > *").first().click({ timeout: 4000 });
            await details.waitFor({ timeout: 4000 });
            await details.getByRole("button", { name: "Close reception details" }).click();
            await details.waitFor({ state: "hidden" });
        }
    });
});

test("mobile light/dark and enlarged text keep search, filters, details and navigation usable", async () => {
    for (const width of [320, 390])
        for (const fontSize of [16, 24])
            for (const theme of ["light", "dark"]) {
                await withPackets(
                    {
                        viewport: { width, height: 900 },
                        isMobile: true,
                        hasTouch: true,
                        colorScheme: theme,
                    },
                    async (page) => {
                        await page.evaluate((size) => {
                            document.documentElement.style.fontSize = `${size}px`;
                        }, fontSize);
                        await noDocumentOverflow(page);
                        assert.equal(
                            await page.getByRole("table", { name: "Packet receptions" }).count(),
                            0,
                        );
                        assert.ok(
                            await scroller(page).evaluate(
                                (node) => node.scrollWidth <= node.clientWidth,
                            ),
                            "Mobile reception cards must not scroll sideways",
                        );
                        await verifyFilterControls(page);
                        assert.equal(await page.locator("html").getAttribute("data-theme"), theme);
                        await showFilters(page).tap();
                        await verifyDrawerEdge(filterDrawer(page), "left", page.viewportSize());
                        const region = filterDrawer(page);
                        const edit = region.getByRole("button", { name: "Edit arrival time" });
                        await edit.tap();
                        const editor = page.getByRole("dialog", {
                            name: "Arrival time",
                            exact: true,
                        });
                        await editor.waitFor();
                        await editor.getByRole("button", { name: "Cancel", exact: true }).tap();
                        await editor.waitFor({ state: "hidden" });
                        assert.ok(await edit.evaluate((node) => node === document.activeElement));
                        await closeFilters(page).tap();
                        await region.waitFor({ state: "hidden" });
                        const opener = rows(page).first();
                        await opener.scrollIntoViewIfNeeded();
                        await opener.press("Enter");
                        const drawer = detailDrawer(page);
                        await verifyDrawerEdge(drawer, "right", page.viewportSize());
                        const previous = await serverArrival(drawer).getAttribute("datetime");
                        await drawer.getByRole("button", { name: "Next", exact: true }).tap();
                        assert.notEqual(
                            await serverArrival(drawer).getAttribute("datetime"),
                            previous,
                        );
                        await drawer.getByRole("button", { name: "Previous", exact: true }).tap();
                        assert.equal(
                            await serverArrival(drawer).getAttribute("datetime"),
                            previous,
                        );
                        await drawer
                            .getByRole("button", { name: "Close reception details", exact: true })
                            .tap();
                        await drawer.waitFor({ state: "hidden" });
                        assert.ok(
                            await opener.evaluate((node) => node === document.activeElement),
                            `Drawer restores its opener at ${width}px / ${fontSize}px / ${theme}`,
                        );
                        assert.ok(
                            await page
                                .getByRole("navigation", { name: "Main navigation" })
                                .isVisible(),
                        );
                        await noDocumentOverflow(page);
                    },
                );
            }
});

test("desktop side panels coexist and reserve space to either side of the table", async () => {
    for (const width of [1024, 1440]) {
        await withPackets({ viewport: { width, height: 820 } }, async (page) => {
            await filterRail(page).waitFor();
            const listWithRail = await scroller(page).boundingBox();
            await rows(page).first().press("Enter");
            await inspector(page).waitFor();
            const [left, center, right] = await Promise.all(
                [filterRail(page), scroller(page), inspector(page)].map((region) =>
                    region.boundingBox(),
                ),
            );
            assert.ok(left.x + left.width <= center.x + 1);
            assert.ok(center.x + center.width <= right.x + 1);
            assert.ok(center.width < listWithRail.width, "Opening details must narrow the list");
            assert.equal(await page.getByRole("dialog").count(), 0);
            await noDocumentOverflow(page);
            await hideFilters(page).click();
            assert.ok((await scroller(page).boundingBox()).width > center.width);
            assert.ok(await inspector(page).isVisible());
            await showFilters(page).click();
            assert.deepEqual(await scroller(page).boundingBox(), center);
            const minimize = hideDetails(inspector(page));
            assert.equal(await minimize.textContent(), "");
            assert.equal(await minimize.locator('svg[aria-hidden="true"]').count(), 1);
            assert.ok(
                await minimize.evaluate((button) => {
                    const style = getComputedStyle(button);
                    return (
                        style.backgroundColor === "rgba(0, 0, 0, 0)" &&
                        style.borderTopWidth === "0px"
                    );
                }),
            );
            await minimize.press("Enter");
            assert.deepEqual(await scroller(page).boundingBox(), listWithRail);
            assert.equal(await showDetails(page).getAttribute("aria-expanded"), "false");
            await showDetails(page).click();
            await inspector(page).waitFor();
            assert.deepEqual(await scroller(page).boundingBox(), center);
            await detailClose(inspector(page)).click();
            assert.equal(await showDetails(page).count(), 0);
            assert.equal(await rows(page).and(page.locator('[aria-current="true"]')).count(), 0);
            await noDocumentOverflow(page);
        });
    }
});

test("desktop splitter hover, focus, and drag start keep workspace geometry stable", async () => {
    await withPackets(
        { viewport: { width: 1200, height: 780 }, colorScheme: "dark" },
        async (page) => {
            await rows(page).first().press("Enter");
            const left = resizeFilters(page);
            const right = resizeDetails(page);
            const bounds = () =>
                Promise.all(
                    [left, right, filterRail(page), scroller(page), inspector(page)].map((item) =>
                        item.boundingBox(),
                    ),
                );
            await right.waitFor();
            await page.mouse.move(0, 0);
            const idle = await bounds();
            for (const handle of [left, right]) {
                await handle.hover();
                assert.notEqual(await handle.getAttribute("data-hovering"), null);
                assert.deepEqual(await bounds(), idle, "Hover must not shift the divider or panes");
                await page.mouse.down();
                assert.notEqual(await handle.getAttribute("data-dragging"), null);
                assert.deepEqual(
                    await bounds(),
                    idle,
                    "Starting to drag must not shift anything before the pointer moves",
                );
                await page.mouse.up();
                await page.mouse.move(0, 0);
                await handle.focus();
                await page.keyboard.press("Tab");
                await page.keyboard.press("Shift+Tab");
                assert.ok(await handle.evaluate((node) => node.matches(":focus-visible")));
                assert.deepEqual(
                    await bounds(),
                    idle,
                    "Focusing the divider must not shift the layout",
                );
            }
        },
    );
});

test("desktop sidebar headers align at default and minimum widths", async () => {
    await withPackets({ viewport: { width: 1440, height: 720 } }, async (page) => {
        const rail = filterRail(page);
        await rows(page).first().press("Enter");
        const filterTitle = rail.getByRole("heading", { name: "Packet filters", exact: true });
        const detailTitle = inspector(page).getByRole("heading", {
            name: "Reception details",
            exact: true,
        });
        const assertAligned = async () => {
            const frame = (title) =>
                title.evaluate((node) => {
                    const { x, y, width, height } = (
                        node.closest("header") ?? node
                    ).getBoundingClientRect();
                    return { x, y, width, height };
                });
            const [filterHeader, detailHeader] = await Promise.all([
                frame(filterTitle),
                frame(detailTitle),
            ]);
            assert.ok(
                Math.abs(filterHeader.y - detailHeader.y) <= 1,
                "The headers start at the same vertical position",
            );
            assert.ok(
                Math.abs(filterHeader.height - detailHeader.height) <= 1,
                `Filter header (${filterHeader.height}px) matches the header with Close (${detailHeader.height}px)`,
            );
            return filterHeader;
        };
        await assertAligned();
        await resizeFilters(page).press("Home");
        await resizeDetails(page).press("End");
        const header = await assertAligned();
        for (const name of ["Packet type", "Scope", "Observer"])
            await openFilterSection(rail, name);
        await rail.getByRole("group", { name: "Filter options" }).evaluate((node) => {
            node.scrollTop = 0;
        });
        const region = rail.getByRole("button", { name: "Region", exact: true });
        const before = await region.boundingBox();
        await region.scrollIntoViewIfNeeded();
        assert.ok((await region.boundingBox()).y < before.y, "The filter body actually scrolled");
        assert.deepEqual(
            await assertAligned(),
            header,
            "Scrolling the filters leaves their header in place",
        );
        await noDocumentOverflow(page);
    });
});

test("desktop splitters resize the two side panels independently and remember their widths when reopened", async () => {
    await withPackets({}, async (page) => {
        const rail = filterRail(page);
        const details = inspector(page);
        const left = resizeFilters(page);
        const right = resizeDetails(page);
        const width = async (locator) => (await locator.boundingBox()).width;
        const drag = async (handle, delta) => {
            const { x, y, width, height } = await handle.boundingBox();
            const startX = x + width / 2;
            const startY = y + height / 2;
            await page.mouse.move(startX, startY);
            await page.mouse.down();
            await page.mouse.move(startX + delta, startY, { steps: 6 });
            await page.mouse.up();
        };

        await left.waitFor();
        assert.equal(await right.count(), 0);
        const row = rows(page).first();
        await row.press("Enter");
        await right.waitFor();
        const initialRail = await width(rail);
        const initialDetails = await width(details);
        const initialCenter = await width(scroller(page));
        const originalList = await scroller(page).elementHandle();

        await drag(left, 60);
        const resizedRail = await width(rail);
        assert.ok(resizedRail > initialRail + 20, "Dragging right widens the filters");
        assert.ok(
            Math.abs((await width(details)) - initialDetails) <= 1,
            "Dragging filters leaves details in place",
        );

        await drag(right, -45);
        const draggedDetails = await width(details);
        assert.ok(draggedDetails > initialDetails + 20, "Dragging left widens details");
        await right.press("ArrowRight");
        const resizedDetails = await width(details);
        assert.ok(
            resizedDetails < draggedDetails,
            "Moving the details separator right narrows details",
        );
        assert.ok(
            Math.abs((await width(rail)) - resizedRail) <= 1,
            "Resizing details leaves filters in place",
        );
        assert.ok((await width(scroller(page))) < initialCenter);

        await hideFilters(page).click();
        await left.waitFor({ state: "hidden" });
        await showFilters(page).click();
        await left.waitFor();
        assert.ok(Math.abs((await width(rail)) - resizedRail) <= 1);

        await details.getByRole("button", { name: "Close reception details" }).click();
        await right.waitFor({ state: "hidden" });
        await row.press("Enter");
        await right.waitFor();
        assert.ok(Math.abs((await width(details)) - resizedDetails) <= 1);
        assert.ok(Math.abs((await width(rail)) - resizedRail) <= 1);
        assert.ok(
            await originalList.evaluate((node) => node.isConnected),
            "Toggling panels must not remount the reception list",
        );
        await noDocumentOverflow(page);
    });
});

test("desktop splitter limits leave space for the reception table at the desktop breakpoint", async () => {
    await withPackets({ viewport: { width: 1920, height: 900 } }, async (page) => {
        await rows(page).first().press("Enter");
        const left = resizeFilters(page);
        const right = resizeDetails(page);
        const widths = () =>
            Promise.all(
                [filterRail(page), scroller(page), inspector(page)].map(
                    async (panel) => (await panel.boundingBox()).width,
                ),
            );
        const defaults = await widths();
        await left.press("End");
        await right.press("Home");
        const expanded = await widths();
        assert.ok(
            expanded[0] > defaults[0] && expanded[2] > defaults[2],
            "Both panels can grow to their limits",
        );
        await left.press("Shift+ArrowRight");
        await right.press("Shift+ArrowLeft");
        assert.deepEqual(
            await widths(),
            expanded,
            "Each separator stops at its maximum side-panel width",
        );

        await page.setViewportSize({ width: 1024, height: 820 });
        await page.waitForFunction(
            ({ rail, max }) => rail.getBoundingClientRect().width < max,
            { rail: await filterRail(page).elementHandle(), max: expanded[0] },
            { timeout: 4000 },
        );
        const [filtersWidth, tableWidth, detailsWidth] = await widths();
        assert.ok(
            filtersWidth < expanded[0] && detailsWidth < expanded[2],
            "Both panels fit at the smaller desktop width",
        );
        assert.ok(
            tableWidth >= 34 * 16 - 1,
            `The table keeps useful space even at the limits (got ${tableWidth}px)`,
        );
        await noDocumentOverflow(page);

        await page.setViewportSize({ width: 1920, height: 900 });
        await page.waitForFunction(
            ({ rail, max }) => Math.abs(rail.getBoundingClientRect().width - max) <= 1,
            { rail: await filterRail(page).elementHandle(), max: expanded[0] },
            { timeout: 4000 },
        );
        assert.deepEqual(
            await widths(),
            expanded,
            "The smaller viewport does not replace the chosen widths",
        );

        await inspector(page).getByRole("button", { name: "Close reception details" }).click();
        await left.focus();
        await page.setViewportSize({ width: 390, height: 844 });
        await showFilters(page).and(page.locator(":focus")).waitFor({ timeout: 4000 });
        assert.equal(await left.count(), 0);
        assert.equal(await right.count(), 0);
    });
});

test("medium desktop keeps packet type labels and the table readable with classic scrollbars", async () => {
    await withPackets(
        { viewport: { width: 1200, height: 780 }, colorScheme: "dark" },
        async (page) => {
            const rail = filterRail(page);
            await openFilterSection(rail, "Packet type");
            const types = rail.getByRole("group", { name: "Packet type options" });
            const typeList = types.locator(".ks-searchable-multi-select-scroll");
            assert.ok(
                await typeList.evaluate(
                    (node) =>
                        node.scrollHeight > node.clientHeight &&
                        node.scrollWidth === node.clientWidth,
                ),
                "The packet type list scrolls vertically without clipping horizontally",
            );
            for (const [type, label] of [
                ["0x05", "Text"],
                ["unavailable", "Unavailable"],
            ]) {
                const badge = types.locator(`[data-packet-type="${type}"]`);
                assert.ok(
                    await textFitsOnOneLine(badge.getByText(label, { exact: true })),
                    `${label} fits without breaking`,
                );
            }
            const arrival = await rail
                .getByRole("button", { name: "Edit arrival time" })
                .boundingBox();
            assert.ok(
                arrival.height <= 72,
                `All times should not reserve a large empty area (got ${arrival.height}px)`,
            );

            await rows(page).first().press("Enter");
            await inspector(page).waitFor();
            const summary = await page.getByRole("columnheader", { name: "Summary" }).boundingBox();
            assert.ok(
                summary.width >= 220,
                `Summary should retain useful space with both panels open (got ${summary.width}px)`,
            );
            assert.ok(
                await scroller(page).evaluate((node) => node.scrollWidth <= node.clientWidth + 1),
            );
            for (const fontSize of ["16px", "24px"]) {
                await page.evaluate((size) => {
                    document.documentElement.style.fontSize = size;
                }, fontSize);
                for (const header of await page.getByRole("columnheader").all()) {
                    assert.ok(
                        await textFitsOnOneLine(header),
                        `${await header.innerText()} fits at ${fontSize} text`,
                    );
                }
            }
            await noDocumentOverflow(page);
        },
    );
});

test("drawers fill the viewport just below the desktop breakpoint", async () => {
    await withPackets(
        { viewport: { width: 1023, height: 820 }, reducedMotion: "no-preference" },
        async (page) => {
            await showFilters(page).click();
            await verifyDrawerEdge(filterDrawer(page), "left", page.viewportSize());
            await closeFilters(page).click();
            await filterDrawer(page).waitFor({ state: "hidden" });
            await rows(page).first().press("Enter");
            const drawer = detailDrawer(page);
            await verifyDrawerEdge(drawer, "right", page.viewportSize());
            await drawer.getByRole("button", { name: "Close reception details" }).click();
            await drawer.waitFor({ state: "hidden" });
            await noDocumentOverflow(page);
        },
    );
});

test("mobile cards show packet search matches and can browse older receptions", async () => {
    await withPackets(
        { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            const search = page.getByRole("searchbox", { name: "Search by packet code" });
            await search.fill("41000");
            assert.ok(await scroller(page).getByRole("list").isVisible());
            assert.equal(await rows(page).count(), 2);
            for (const card of await rows(page).all())
                assert.match(await card.innerText(), /A41000/);
            await rows(page).first().tap();
            const drawer = detailDrawer(page);
            await drawer.waitFor();
            await drawer.getByRole("button", { name: "Close reception details" }).tap();
            await drawer.waitFor({ state: "hidden", timeout: 4000 });
            await search.tap();
            await search.fill("not-a-code");
            const empty = page.getByText("No receptions match the current filters.", {
                exact: true,
            });
            await empty.waitFor();
            await page.getByRole("button", { name: "Clear packet code search" }).tap();
            await empty.waitFor({ state: "hidden", timeout: 4000 });
            assert.equal(await search.inputValue(), "");
            assert.equal(await resetFilters(page).count(), 0);
            const older = page.getByRole("button", { name: "Load older receptions" });
            await older.focus();
            await older.press("Enter");
            await page
                .locator(".packets-results-count")
                .filter({ hasText: /64 receptions loaded/ })
                .waitFor();
            await scroller(page).focus();
            await scroller(page).evaluate((node) => {
                node.scrollTop = node.scrollHeight;
            });
            await page
                .locator(".packets-results-count")
                .filter({ hasText: /96 receptions loaded/ })
                .waitFor();
        },
    );
});

test("mobile reception cards describe the same summary and transport and show the same region as the desktop table", async () => {
    await withPackets({}, async (page) => {
        const scoped = rows(page)
            .filter({ has: page.getByText("#baltics", { exact: true }) })
            .first();
        const id = await scoped.getAttribute("data-reception-id");
        const cells = scoped.getByRole("cell");
        const transport = await cells.nth(2).innerText();
        const summary = await cells.nth(3).innerText();
        const region = await cells.nth(4).innerText();
        await page.setViewportSize({ width: 390, height: 844 });
        const card = page
            .getByRole("button", { name: /^View reception details for / })
            .and(page.locator(`[data-reception-id="${id}"]`));
        await card.waitFor({ timeout: 4000 });
        assert.ok(summary);
        assert.equal(await card.locator(".packet-reception-card-summary").innerText(), summary);
        const summaryId = await card.locator(".packet-reception-card-summary").getAttribute("id");
        assert.ok((await card.getAttribute("aria-describedby")).split(" ").includes(summaryId));
        assert.ok(
            (await card.innerText())
                .replace(/\s+/g, " ")
                .includes(transport.trim().replace(/\s+/g, " ")),
        );
        assert.ok(await card.getByText(region, { exact: true }).isVisible());
        assert.ok(await card.getByText("T·Direct", { exact: true }).isVisible());
        assert.ok(await card.getByText("#baltics", { exact: true }).isVisible());
        assert.equal(
            await card.locator('button, a, input, [tabindex="0"]').count(),
            0,
            "The card is one action",
        );
        const advert = page
            .getByRole("button", { name: /^View reception details for / })
            .filter({
                has: page.getByText("Hilltop", { exact: true }),
            })
            .first();
        assert.equal(await advert.locator(".ks-role-badge").textContent(), "Repeater");
        await advert.press("Enter");
        await detailDrawer(page).getByText("Hilltop", { exact: true }).waitFor();
    });
});

test("resizing between desktop panels and mobile drawers preserves filters, search, range, and selection", async () => {
    await withPackets({}, async (page) => {
        const table = page.getByRole("table", { name: "Packet receptions" });
        const search = page.getByRole("searchbox", { name: "Search by packet code" });
        await openFilterSection(filterRail(page), "Packet type");
        await filterRail(page).getByRole("checkbox", { name: "Advert", exact: true }).click();
        await filterRail(page).getByRole("button", { name: "Edit arrival time" }).click();
        const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
        await editor.getByLabel("From", { exact: true }).fill("2026-11-19 16:00");
        await editor.getByLabel("To", { exact: true }).fill("2026-11-19 16:15");
        await editor.getByRole("button", { name: "Apply range" }).click();
        await editor.waitFor({ state: "hidden" });
        await search.fill("a41000");
        assert.equal(await rows(page).count(), 2);
        await rows(page).first().press("Enter");
        const selected = await serverArrival(inspector(page)).getAttribute("datetime");
        const rails = [filterRail(page), inspector(page)];
        const widths = () =>
            Promise.all(rails.map(async (panel) => (await panel.boundingBox()).width));
        const defaults = await widths();
        await resizeFilters(page).press("ArrowRight");
        await resizeDetails(page).press("ArrowLeft");
        const custom = await widths();
        assert.ok(custom.every((width, index) => width > defaults[index]));
        await inspector(page).getByRole("button", { name: "Close reception details" }).focus();
        await page.setViewportSize({ width: 390, height: 844 });
        await table.waitFor({ state: "hidden" });
        const drawer = detailDrawer(page);
        await verifyDrawerEdge(drawer, "right", page.viewportSize());
        assert.equal(await resizeFilters(page).count(), 0);
        assert.equal(await resizeDetails(page).count(), 0);
        assert.equal(await serverArrival(drawer).getAttribute("datetime"), selected);
        assert.ok(await drawer.evaluate((node) => node.contains(document.activeElement)));
        await drawer.getByRole("button", { name: "Close reception details" }).focus();
        await page.setViewportSize({ width: 1440, height: 900 });
        await table.waitFor();
        await resizeDetails(page).waitFor();
        assert.ok(
            (await widths()).every((width, index) => Math.abs(width - custom[index]) <= 1),
            "Desktop widths survive the mobile layout",
        );
        assert.equal(await drawer.count(), 0);
        assert.equal(await serverArrival(inspector(page)).getAttribute("datetime"), selected);
        assert.ok(await inspector(page).evaluate((node) => node.contains(document.activeElement)));
        assert.equal(await search.inputValue(), "a41000");
        assert.equal(await rows(page).count(), 2);
        await openFilterSection(filterRail(page), "Packet type");
        assert.equal(
            await filterRail(page)
                .getByRole("checkbox", { name: "Advert", exact: true })
                .getAttribute("aria-checked"),
            "true",
        );
        assert.ok(await page.locator(".time-histogram-brush[data-applied]").isVisible());
    });
});

test("resizing an open filters drawer returns focus to the desktop filter rail without opening a mobile modal on resize back", async () => {
    await withPackets({ viewport: { width: 390, height: 844 } }, async (page) => {
        await showFilters(page).press("Enter");
        const drawer = filterDrawer(page);
        await openFilterSection(drawer, "Packet type");
        const advert = drawer.getByRole("checkbox", { name: "Advert", exact: true });
        await advert.press("Space");
        assert.equal(await advert.getAttribute("aria-checked"), "true");
        await page.setViewportSize({ width: 1440, height: 900 });
        const rail = filterRail(page);
        await rail.waitFor();
        assert.equal(await drawer.count(), 0);
        assert.ok(await rail.evaluate((node) => node.contains(document.activeElement)));
        await openFilterSection(rail, "Packet type");
        assert.equal(
            await rail
                .getByRole("checkbox", { name: "Advert", exact: true })
                .getAttribute("aria-checked"),
            "true",
        );
        await page.setViewportSize({ width: 390, height: 844 });
        await showFilters(page).waitFor();
        assert.equal(await drawer.count(), 0);
        await showFilters(page).and(page.locator(":focus")).waitFor({ timeout: 4000 });
    });
});

test("SDK agents can search, open and reopen a reception on mobile", async () => {
    await withPackets(
        { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            const reopen = showDetails(page);
            assert.equal(await reopen.count(), 0);
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                const search = await agent.act({
                    steps: [{ ref: "Search by packet code", action: "setValue", args: ["a41000"] }],
                });
                if (!search.ok) return search;
                const card = agent
                    .snapshot()
                    .find(
                        (entry) =>
                            !entry.offPage &&
                            entry.component === "button" &&
                            entry.label?.includes("A41000"),
                    );
                if (!card) throw new Error("No matching reception card in SDK snapshot");
                return agent.act({ steps: [{ ref: card.ref, action: "press" }] });
            });
            assert.equal(result.ok, true, result.error?.message);
            const drawer = detailDrawer(page);
            await drawer.waitFor();
            assert.ok(await drawer.getByText("A41000", { exact: true }).isVisible());
            const close = drawer.getByRole("button", { name: "Close reception details" });
            const minimize = hideDetails(drawer);
            const target = await minimize.boundingBox();
            assert.ok(target.width >= 44 && target.height >= 44);
            assert.equal(await minimize.locator('svg[aria-hidden="true"]').count(), 1);
            await minimize.click();
            await drawer.waitFor({ state: "hidden" });
            await reopen.waitFor();
            assert.equal(await reopen.textContent(), "Show details");
            assert.equal(await reopen.getAttribute("aria-haspopup"), "dialog");
            assert.equal(await reopen.locator('svg[aria-hidden="true"]').count(), 1);
            for (const width of [390, 320]) {
                await page.setViewportSize({ width, height: 844 });
                const search = await page
                    .getByRole("searchbox", { name: "Search by packet code" })
                    .boundingBox();
                const action = await reopen.boundingBox();
                assert.ok(action.x >= search.x);
                assert.ok(
                    Math.abs(action.x + action.width - search.x - search.width) <= 2,
                    `Show details aligns to the right at ${width}px`,
                );
            }
            const reopened = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({ steps: [{ ref: "Show details", action: "press" }] });
            });
            assert.equal(reopened.ok, true, reopened.error?.message);
            await drawer.waitFor();
            assert.ok(await drawer.getByText("A41000", { exact: true }).isVisible());
            await close.click();
            await drawer.waitFor({ state: "hidden" });
            assert.equal(await reopen.count(), 0);
            await rows(page).first().and(page.locator(":focus")).waitFor({ timeout: 4000 });
        },
        true,
    );
});

test("SDK agent discovers named packets controls and changes search, filters and arrival time", async () => {
    await withPackets(
        {},
        async (page) => {
            const snapshot = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent
                    .snapshot()
                    .filter((entry) => !entry.offPage && entry.component !== "more");
            });
            for (const entry of snapshot)
                assert.ok(entry.label, `${entry.component} ${entry.ref} has no name`);
            for (const label of ["Search by packet code", "Hide filters", "Hide histogram"]) {
                assert.ok(
                    snapshot.some((entry) => entry.label === label),
                    `${label} missing from SDK snapshot`,
                );
            }
            assert.ok(!snapshot.some((entry) => entry.label === "Clear filters"));
            const act = async (steps) => {
                const result = await page.evaluate(async (steps) => {
                    const { agent } = await import("/tests/app-agent.mjs");
                    return agent.act({ steps });
                }, steps);
                assert.equal(result.ok, true, result.error?.message);
            };
            await act([{ ref: "Search by packet code", action: "setValue", args: ["a41000"] }]);
            assert.equal(await rows(page).count(), 2);
            assert.ok(
                (await rows(page).locator(".packet-reception-code").allTextContents()).every(
                    (code) => code === "A41000",
                ),
            );
            await act([
                { ref: "Search by packet code", action: "clear" },
                { ref: "Hide histogram", action: "press" },
            ]);
            await histogram(page).waitFor({ state: "hidden" });
            await act([{ ref: "Show histogram", action: "press" }]);
            await filterRail(page).waitFor();
            await act([
                { ref: "Edit arrival time", action: "press" },
                { ref: "From", action: "setValue", args: ["2026-11-19 16:14:43"] },
                { ref: "To", action: "setValue", args: ["2026-11-19 16:15"] },
                { ref: "Apply range", action: "press" },
            ]);
            assert.equal(await rows(page).count(), 1);
            await act([{ ref: "Clear arrival time", action: "press" }]);
            assert.equal(
                await page.getByRole("button", { name: "Clear arrival time", exact: true }).count(),
                0,
            );
            assert.match(
                await page.getByRole("button", { name: "Edit arrival time" }).innerText(),
                /All times/,
            );
            assert.ok((await rows(page).count()) > 1);
            const choices = [
                ["Packet type", "Text"],
                ["Scope", "No scope"],
                ["Observer", "Kaunas 1"],
                ["Region", "KUN"],
            ];
            for (const [section, label] of choices) {
                assert.ok(snapshot.some((entry) => entry.label === section));
                assert.ok(!snapshot.some((entry) => entry.label === label));
                await act([{ ref: section, action: "setOpen", args: [true] }]);
                const option = await page.evaluate(async (label) => {
                    const { agent } = await import("/tests/app-agent.mjs");
                    return agent
                        .snapshot()
                        .find(
                            (entry) =>
                                !entry.offPage &&
                                entry.component === "checkbox" &&
                                entry.label === label,
                        );
                }, label);
                assert.ok(option, `${label} option must be discoverable`);
                await act([{ ref: option.ref, action: "setChecked", args: [true] }]);
                assert.equal(
                    await filters(page)
                        .getByRole("checkbox", { name: label, exact: true })
                        .getAttribute("aria-checked"),
                    "true",
                );
            }
            await closeFilters(page).click();
            await filters(page).waitFor({ state: "hidden" });
            await act([
                { ref: "Clear filters", action: "press" },
                { ref: "Show filters", action: "press" },
            ]);
            for (const [section, label] of choices) {
                await act([{ ref: section, action: "setOpen", args: [true] }]);
                assert.equal(
                    await filters(page)
                        .getByRole("checkbox", { name: label, exact: true })
                        .getAttribute("aria-checked"),
                    "false",
                );
            }
        },
        true,
    );
});

const reception = (page, id) => rows(page).and(page.locator(`[data-reception-id="${id}"]`));
const packetTable = (page) =>
    scroller(page).getByRole("table", { name: "Packet receptions", exact: true });
const historyCount = (page, count) =>
    page
        .locator(".packets-results-count")
        .filter({ hasText: new RegExp(`^${count} receptions loaded$`) });
const detailClose = (details) =>
    details.getByRole("button", { name: "Close reception details", exact: true });
const arrivalEdit = (page) =>
    filters(page).getByRole("button", { name: /^Edit arrival time · Vilnius/i });
const arrivalEditor = (page) => page.getByRole("dialog", { name: "Arrival time", exact: true });
const arrivalApply = (editor) => editor.getByRole("button", { name: "Apply range", exact: true });
const activeRange = (page) =>
    page.getByRole("status", { name: "Active time range", includeHidden: true });
const dateTimes = (locator) =>
    locator.locator("time").evaluateAll((nodes) => nodes.map((node) => node.dateTime));
const dayFormat = new Intl.DateTimeFormat("lt-LT", { dateStyle: "full", timeZone: "UTC" });
const arrivalDay = (editor, date) =>
    editor.getByRole("gridcell", { name: dayFormat.format(Date.parse(date)), exact: true });

async function fillArrival(editor, from, to) {
    await editor.getByLabel("From", { exact: true }).fill(from);
    await editor.getByLabel("To", { exact: true }).fill(to);
}

test("the compact toolbar fits arrival filter and reception actions without orphaning Show details", async () => {
    await withPackets(
        { viewport: { width: 512, height: 844 }, isMobile: true, hasTouch: true },
        async (page) => {
            const filter = showFilters(page);
            await filter.tap();
            await arrivalEdit(page).click();
            const editor = arrivalEditor(page);
            await fillArrival(editor, "2026-11-19 16:14:43", "2026-11-19 16:15");
            await arrivalApply(editor).click();
            await editor.waitFor({ state: "hidden" });
            await closeFilters(page).tap();
            await filterDrawer(page).waitFor({ state: "hidden" });

            const chart = page.getByRole("button", { name: "Hide histogram", exact: true });
            const reset = resetFilters(page);
            const reopen = showDetails(page);
            assert.equal(await rows(page).count(), 1);
            const row = rows(page).first();
            const arrival = await row.locator("time").getAttribute("datetime");
            const drawer = detailDrawer(page);
            await row.tap();
            await hideDetails(drawer).tap();
            await row.and(page.locator(":focus")).waitFor();
            assert.equal(await filter.locator(".packets-filter-count").innerText(), "1");
            const cdp = await page.context().newCDPSession(page);
            const { nodes } = await cdp.send("Accessibility.getFullAXTree");
            await cdp.detach();
            const description = (name) =>
                nodes.find((node) => !node.ignored && node.name?.value === name)?.description
                    ?.value;
            assert.equal(
                description("Show filters"),
                "1 active filter 2026-11-19 16:14:43 – 16:15",
            );

            const controls = [filter, reset, chart, reopen];
            for (const [width, fontSize] of [
                [512, 16],
                [390, 16],
                [320, 16],
                [320, 20],
            ]) {
                await page.setViewportSize({ width, height: 844 });
                await page.evaluate((size) => {
                    document.documentElement.style.fontSize = `${size}px`;
                }, fontSize);
                const search = await page
                    .getByRole("searchbox", { name: "Search by packet code" })
                    .boundingBox();
                const boxes = await Promise.all(controls.map((control) => control.boundingBox()));
                assert.ok(search.height >= 44, "The search retains its touch target");
                for (const box of boxes) {
                    assert.ok(
                        box &&
                            box.width >= 44 &&
                            box.height >= 44 &&
                            box.x >= search.x - 1 &&
                            box.x + box.width <= search.x + search.width + 1,
                        `Toolbar actions fit within the overview with full touch targets at ${width}px / ${fontSize}px text`,
                    );
                }
                const [filterBox, , chartBox, reopenBox] = boxes;
                assert.ok(
                    Math.abs(chartBox.y - reopenBox.y) <= 1,
                    `Show details shares a row with Hide histogram at ${width}px / ${fontSize}px text`,
                );
                if (width === 512)
                    assert.ok(
                        Math.abs(filterBox.y - reopenBox.y) <= 1,
                        "All actions fit their first row at 512px",
                    );
                assert.ok(
                    await page
                        .locator(".ks-traffic-overview")
                        .evaluate((node) => node.scrollWidth <= node.clientWidth),
                );
                await noDocumentOverflow(page);
            }

            await filter.focus();
            for (const control of controls.slice(1)) {
                await page.keyboard.press("Tab");
                assert.ok(
                    await control.evaluate(
                        (node) => node === document.activeElement && node.matches(":focus-visible"),
                    ),
                );
            }
            await page.keyboard.press("Enter");
            assert.equal(await serverArrival(drawer).getAttribute("datetime"), arrival);
            await hideDetails(drawer).press("Enter");
            await reopen.and(page.locator(":focus")).waitFor();
            assert.equal(await rows(page).count(), 1);
            await reset.press("Enter");
            assert.equal(await reset.count(), 0);
            assert.ok(await filter.evaluate((node) => node === document.activeElement));
            assert.ok((await rows(page).count()) > 1);
        },
    );
});

test("disabled reception arrows lose pointer affordances without losing keyboard focus", async () => {
    for (const media of [
        { colorScheme: "light" },
        { colorScheme: "dark" },
        { forcedColors: "active" },
    ]) {
        await withPackets(media, async (page) => {
            await page.getByRole("searchbox", { name: "Search by packet code" }).fill("a41000");
            await reception(page, "reception-0-1").press("Enter");
            const details = inspector(page);
            const previous = details.getByRole("button", { name: "Previous", exact: true });
            const next = details.getByRole("button", { name: "Next", exact: true });
            const appearance = (control) =>
                control.evaluate((button) => {
                    const { backgroundColor, cursor } = getComputedStyle(button);
                    const color = getComputedStyle(button.querySelector("svg")).color;
                    const canvas = document.createElement("canvas").getContext("2d");
                    canvas.fillStyle = color;
                    canvas.fillRect(0, 0, 1, 1);
                    const alpha = canvas.getImageData(0, 0, 1, 1).data[3];
                    return { color, alpha, backgroundColor, cursor };
                });
            assert.ok(await previous.isDisabled());
            const disabled = await appearance(previous);
            const enabled = await appearance(next);
            if (media.forcedColors) assert.notEqual(disabled.color, enabled.color);
            else
                assert.ok(
                    disabled.alpha < enabled.alpha * 0.75,
                    `${media.colorScheme}: disabled arrow is visibly faded`,
                );
            assert.equal(disabled.cursor, "default");
            assert.equal(enabled.cursor, "pointer");
            await next.hover();
            if (!media.forcedColors)
                assert.notEqual((await appearance(next)).backgroundColor, enabled.backgroundColor);
            await previous.hover();
            assert.deepEqual(await appearance(previous), disabled);
            await page.mouse.down();
            try {
                assert.deepEqual(await appearance(previous), disabled);
            } finally {
                await page.mouse.up();
            }
            await previous.press("Tab");
            await next.and(page.locator(":focus")).waitFor();
            await page.keyboard.press("Shift+Tab");
            await previous.and(page.locator(":focus-visible")).waitFor();
            assert.equal(
                await previous.evaluate((button) => getComputedStyle(button).outlineStyle),
                "solid",
            );
            await page.keyboard.press("Enter");
            await page.keyboard.press("Space");
            assert.equal(
                await serverArrival(details).getAttribute("datetime"),
                "2026-11-19T14:00:16.071Z",
            );
            await next.press("Enter");
            assert.ok((await previous.isEnabled()) && (await next.isDisabled()));
            assert.equal((await appearance(previous)).color, enabled.color);
            assert.equal((await appearance(next)).color, disabled.color);
        });
    }
});

test("the inspector opens full details directly and follows an excluded same-code hearing by identity", async () => {
    await withPackets({ viewport: { width: 1024, height: 844 } }, async (page) => {
        const search = page.getByRole("searchbox", { name: "Search by packet code" });
        await search.fill("a41000");
        const opener = reception(page, "reception-0-1");
        await opener.press("Enter");
        const summary = inspector(page);
        const previous = summary.getByRole("button", { name: "Previous", exact: true });
        const next = summary.getByRole("button", { name: "Next", exact: true });
        const overview = summary.getByRole("region", { name: "Packet overview", exact: true });
        assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-1");
        assert.equal(await summary.getByRole("button", { name: "Show full details" }).count(), 0);
        assert.ok(await previous.isDisabled());
        await next.press("Enter");
        assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-0");
        assert.ok(await next.isDisabled());
        await next.press("ArrowUp");
        assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-1");
        await resizeDetails(page).press("End");
        const copy = summary.getByRole("button", { name: "Copy link", exact: true });
        const [upBox, downBox, copyBox, frame] = await Promise.all(
            [previous, next, copy, summary].map((node) => node.boundingBox()),
        );
        const center = (box) => box.y + box.height / 2;
        assert.ok(
            [upBox, downBox].every((box) => Math.abs(center(box) - center(copyBox)) <= 1),
            JSON.stringify({ upBox, downBox, copyBox, frame }),
        );
        assert.ok(
            upBox.width <= 44 &&
                downBox.width <= 44 &&
                downBox.x + downBox.width <= copyBox.x &&
                frame.x + frame.width - copyBox.x - copyBox.width <= 13,
        );
        const restingFill = await copy.evaluate((node) => getComputedStyle(node).backgroundColor);
        await copy.hover();
        assert.notEqual(
            await copy.evaluate((node) => getComputedStyle(node).backgroundColor),
            restingFill,
        );

        const edit = arrivalEdit(page);
        await edit.press("Enter");
        const editor = arrivalEditor(page);
        await fillArrival(editor, "2026-11-19 16:00:10", "2026-11-19 16:01");
        await arrivalApply(editor).press("Enter");
        await editor.waitFor({ state: "hidden" });
        assert.equal(await rows(page).count(), 1);
        const listScroll = () => scroller(page).evaluate((node) => node.scrollTop);
        const before = await listScroll();
        const heading = summary.getByRole("heading", { name: "Reception details", exact: true });
        assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-1");
        assert.match(
            await overview.getByRole("region", { name: "Observer", exact: true }).innerText(),
            /Kaunas 1/,
        );
        assert.match(
            await overview.getByRole("region", { name: "Summary", exact: true }).innerText(),
            /Hilltop/,
        );
        const path = overview.getByRole("region", { name: "Path", exact: true });
        assert.ok(await path.getByText("Remaining route").isVisible());
        await overview.getByRole("button", { name: /^Browse \d+ hearings$/ }).press("Enter");
        const duplicate = overview.getByRole("button", {
            name: "Open hearing at Vilnius 1: A41000, 2026-11-19T14:00:00.000Z",
            exact: true,
        });
        await duplicate.press("Enter");
        await heading.and(page.locator(":focus")).waitFor();
        assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-0");
        assert.equal(await listScroll(), before);
        assert.equal(await opener.getAttribute("aria-current"), null);
        assert.equal(
            await serverArrival(summary).getAttribute("datetime"),
            "2026-11-19T14:00:00.000Z",
        );
        assert.ok(
            await summary.getByText("Outside the current filter", { exact: true }).isVisible(),
        );
        assert.ok((await previous.isDisabled()) && (await next.isDisabled()));
        assert.equal(await listScroll(), before);
        await detailClose(summary).press("Enter");
        await summary.waitFor({ state: "hidden" });
        await opener.and(page.locator(":focus")).waitFor();
        assert.equal(await search.inputValue(), "a41000");
        assert.equal(await rows(page).count(), 1);
        await opener.press("Enter");
        assert.equal(
            await serverArrival(summary).getAttribute("datetime"),
            "2026-11-19T14:00:16.071Z",
        );
        await noDocumentOverflow(page);
    });
});

test("touch opens full details and browses in the same drawer, restoring focus on hide and close", async () => {
    await withPackets(
        { viewport: { width: 320, height: 700 }, isMobile: true, hasTouch: true },
        async (page) => {
            await page.getByRole("searchbox", { name: "Search by packet code" }).fill("a41001");
            const opener = reception(page, "reception-0-3");
            await opener.tap();
            const summary = detailDrawer(page);
            const previous = summary.getByRole("button", { name: "Previous", exact: true });
            const next = summary.getByRole("button", { name: "Next", exact: true });
            const copy = summary.getByRole("button", { name: "Copy link", exact: true });
            const sameDrawer = await summary.elementHandle();
            const overview = summary.getByRole("region", { name: "Packet overview", exact: true });
            assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-3");
            for (const control of [previous, next, copy]) {
                const box = await control.boundingBox();
                const nextBox = await next.boundingBox();
                assert.ok(box.width >= 44 && box.height >= 44 && Math.abs(box.y - nextBox.y) <= 1);
            }
            assert.ok(await previous.isDisabled());
            const disabledTarget = await previous.boundingBox();
            await page.touchscreen.tap(
                disabledTarget.x + disabledTarget.width / 2,
                disabledTarget.y + disabledTarget.height / 2,
            );
            assert.equal(await opener.getAttribute("aria-current"), "true");
            await next.tap();
            assert.ok(await summary.evaluate((node, original) => node === original, sameDrawer));
            assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-2");
            const prefix = overview.getByRole("button", { name: /^Inspect prefix 1:/ });
            await prefix.press("ArrowDown");
            assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-2");
            await prefix.tap();
            assert.ok(await overview.getByText("Assessment pick", { exact: true }).isVisible());
            await hideDetails(summary).tap();
            await opener.and(page.locator(":focus")).waitFor();
            await showDetails(page).tap();
            assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-2");
            assert.equal(
                await serverArrival(summary).getAttribute("datetime"),
                "2026-11-19T14:00:32.142Z",
            );
            await detailClose(summary).tap();
            await opener.and(page.locator(":focus")).waitFor();
            assert.equal(await showDetails(page).count(), 0);
            await noDocumentOverflow(page);
        },
    );
});

test("packet overview keeps the exact hearing while crossing the inspector and drawer breakpoint", async () => {
    await withPackets({ viewport: { width: 1440, height: 844 } }, async (page) => {
        await page.getByRole("searchbox", { name: "Search by packet code" }).fill("a41000");
        await reception(page, "reception-0-0").press("Enter");
        const panel = inspector(page);
        await panel.getByRole("button", { name: "Copy link" }).focus();
        for (const width of [390, 1440]) {
            await page.setViewportSize({ width, height: 844 });
            const surface = width < 1024 ? detailDrawer(page) : panel;
            const overview = surface.getByRole("region", { name: "Packet overview", exact: true });
            await overview.waitFor();
            assert.equal(await overview.getAttribute("data-overview-reception"), "reception-0-0");
            await surface.and(page.locator(":focus-within")).waitFor();
            assert.ok(await overview.evaluate((node) => node.clientWidth === node.scrollWidth));
        }
        assert.equal(
            await serverArrival(panel).getAttribute("datetime"),
            "2026-11-19T14:00:00.000Z",
        );
    });
});

test("full reception facts and title bar fit through enlarged text", async () => {
    for (const [width, fontSize] of [
        [390, 16],
        [1440, 16],
        [320, 32],
    ]) {
        const touch = width < 1024;
        await withPackets(
            { viewport: { width, height: 844 }, isMobile: touch, hasTouch: touch },
            async (page) => {
                await page.evaluate((size) => {
                    document.documentElement.style.fontSize = `${size}px`;
                }, fontSize);
                await page.getByRole("searchbox", { name: "Search by packet code" }).fill("a41001");
                await reception(page, "reception-0-3").press("Enter");
                const summary = touch ? detailDrawer(page) : inspector(page);
                const facts = summary.locator(".packet-inspection-facts dl");
                assert.ok((await facts.count()) >= 2);
                const sections = summary.locator(".packet-inspection-facts section[aria-label]");
                assert.deepEqual(
                    await sections.evaluateAll((elements) => elements.map((el) => el.ariaLabel)),
                    ["Exact packet", "Summary", "Observer"],
                );
                assert.doesNotMatch(await summary.innerText(), /Broker|Technical details/);
                assert.ok(
                    await facts.evaluateAll((lists) =>
                        lists.every((node) => node.scrollWidth <= node.clientWidth),
                    ),
                );
                if (fontSize === 16) {
                    const first = await summary.locator(".packet-identity-line").boundingBox();
                    const end = await sections.last().boundingBox();
                    const transport = await summary
                        .locator('dt:text-is("Transport")')
                        .boundingBox();
                    const scope = await summary.locator('dt:text-is("Scope")').boundingBox();
                    const arrival = await summary
                        .getByText("Server arrival", { exact: true })
                        .boundingBox();
                    const panel = await summary.boundingBox();
                    assert.ok(
                        first.y < transport.y && transport.y < arrival.y && arrival.y < end.y,
                        "Packet identity, routing and timing precede observer details",
                    );
                    assert.ok(
                        end.y + end.height <= panel.y + panel.height,
                        "The observer card remains visible in the initial reading area",
                    );
                    assert.ok(
                        Math.abs(transport.x - arrival.x) <= 1,
                        "Routing and arrival labels align",
                    );
                    assert.ok(transport.x < scope.x && Math.abs(transport.y - scope.y) <= 1);
                }

                const overview = page.getByRole("region", { name: "Packet overview", exact: true });
                const heading = page.getByRole("heading", {
                    name: "Reception details",
                    exact: true,
                });
                const [titleBox, hideBox, closeBox] = await Promise.all(
                    [heading, hideDetails(summary), detailClose(summary)].map((node) =>
                        node.boundingBox(),
                    ),
                );
                assert.ok(
                    titleBox.x + titleBox.width <= hideBox.x + 1 &&
                        hideBox.x + hideBox.width <= closeBox.x + 1,
                );
                if (touch)
                    assert.ok(
                        [hideBox, closeBox].every((box) => box.width >= 44 && box.height >= 44),
                    );
                assert.ok(await overview.evaluate((node) => node.scrollWidth <= node.clientWidth));
            },
        );
    }
});

test("virtualized packet history scrolls below sticky headings and reloads from the first page after an arrival filter", async () => {
    await withPackets({ viewport: { width: 1440, height: 720 } }, async (page) => {
        const list = scroller(page);
        const table = packetTable(page);
        const heading = table.getByRole("columnheader", { name: "Code", exact: true });
        const pageScroll = await page.evaluate(() => scrollY);
        assert.deepEqual(await table.getByRole("columnheader").allTextContents(), [
            "Code",
            "Type",
            "Transport",
            "Summary",
            "Region",
            "Age",
        ]);
        assert.equal(
            await rows(page).first().locator("time").getAttribute("datetime"),
            "2026-11-20T13:59:49.285Z",
        );
        assert.ok(
            await list.evaluate(
                (node) =>
                    getComputedStyle(node).overflowY === "auto" &&
                    node.scrollHeight > node.clientHeight,
            ),
        );

        const scrollToOlder = async () => {
            await historyCount(page, 32).waitFor();
            assert.equal(await table.getAttribute("aria-rowcount"), "36");
            await list.evaluate((node) => {
                node.scrollTop = node.scrollHeight;
            });
            await historyCount(page, 64).waitFor();
            assert.equal(await table.getAttribute("aria-rowcount"), "68");
            assert.ok(
                (await rows(page).count()) < 32,
                "Older pages must not keep all receptions mounted",
            );
            assert.equal(await page.evaluate(() => scrollY), pageScroll);
            const [head, frame] = await Promise.all([heading.boundingBox(), list.boundingBox()]);
            assert.ok(
                head && frame && Math.abs(head.y - frame.y) <= 2,
                "The column header remains at the top of the scroller",
            );
        };
        await scrollToOlder();
        await arrivalEdit(page).press("Enter");
        const editor = arrivalEditor(page);
        await fillArrival(editor, "2026-11-19 16:00", "2026-11-19 16:15");
        await arrivalApply(editor).press("Enter");
        assert.equal(await list.evaluate((node) => node.scrollTop), 0);
        assert.equal(await table.locator("[data-feed-status]").count(), 0);
        await list.evaluate((node) => {
            node.scrollTop = node.scrollHeight;
        });
        await list.getByText("End of available history.", { exact: true }).waitFor();
        assert.equal(await table.getAttribute("aria-rowcount"), "57");
        await filters(page)
            .getByRole("button", { name: "Clear arrival time", exact: true })
            .press("Enter");
        assert.equal(await list.evaluate((node) => node.scrollTop), 0);
        await scrollToOlder();
        await noDocumentOverflow(page);
    });
});

test("fixture feed markers span the table in timeline order and both Tab and arrows skip them", async () => {
    await withPackets({}, async (page) => {
        const table = packetTable(page);
        const markers = table.locator("tr[data-feed-status]");
        assert.deepEqual(
            await markers.evaluateAll((nodes) =>
                nodes.map((node) => {
                    const accent = getComputedStyle(node.cells[0], "::before");
                    return {
                        status: node.dataset.feedStatus,
                        text: node.querySelector("strong").textContent,
                        spans: Array.from(node.cells, (cell) => cell.colSpan),
                        height: node.getBoundingClientRect().height,
                        leftAccent:
                            accent.insetInlineStart === "0px" &&
                            accent.borderInlineStartWidth === "3px",
                        accentMatchesStatus:
                            accent.borderInlineStartColor ===
                            getComputedStyle(node.querySelector("strong")).color,
                    };
                }),
            ),
            [
                {
                    status: "live",
                    text: "Sample receptions",
                    spans: [6],
                    height: 40,
                    leftAccent: true,
                    accentMatchesStatus: true,
                },
                {
                    status: "resumed",
                    text: "Fixture resumed",
                    spans: [6],
                    height: 40,
                    leftAccent: true,
                    accentMatchesStatus: true,
                },
                {
                    status: "lost-connection",
                    text: "Fixture connection gap",
                    spans: [6],
                    height: 40,
                    leftAccent: true,
                    accentMatchesStatus: true,
                },
            ],
        );
        assert.equal(await markers.getByRole("button").count(), 0);
        await historyCount(page, 32).waitFor();
        await markers.nth(1).getByText("Fixture resumed", { exact: true }).click();
        assert.equal(await inspector(page).count(), 0);

        const before = reception(page, "reception-95-79");
        const after = reception(page, "reception-95-78");
        assert.equal(
            await before.evaluate((node) => node.nextElementSibling.dataset.feedStatus),
            "resumed",
        );
        await before.press("ArrowDown");
        assert.ok(await after.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("ArrowUp");
        assert.ok(await before.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Tab");
        assert.ok(await after.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Shift+Tab");
        assert.ok(await before.evaluate((node) => node === document.activeElement));
    });
});

test("keyboard activates exact duplicate-code receptions and continues through virtualized history after closing", async () => {
    await withPackets({ viewport: { width: 1440, height: 720 } }, async (page) => {
        const table = packetTable(page);
        const duplicateRows = table
            .getByRole("row")
            .filter({ has: page.getByRole("cell", { name: "A46F29", exact: true }) });
        const details = inspector(page);
        const selected = table.locator("tr[data-selected]");
        await scroller(page).focus();
        await page.keyboard.press("Tab");
        assert.ok(await duplicateRows.first().evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Enter");
        await details.waitFor();
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-83");
        assert.ok(
            await selected
                .locator("td")
                .evaluateAll((cells) =>
                    cells.every(
                        (cell) => getComputedStyle(cell).backgroundColor !== "rgba(0, 0, 0, 0)",
                    ),
                ),
        );
        assert.equal(
            await serverArrival(details).getAttribute("datetime"),
            "2026-11-20T13:59:49.285Z",
        );
        await page.keyboard.press("Escape");
        await details.waitFor({ state: "hidden" });
        assert.equal(
            await selected.getAttribute("data-reception-id"),
            "reception-95-83",
            "Hiding the inspector retains the selection",
        );
        assert.ok(await duplicateRows.first().evaluate((node) => node === document.activeElement));

        await page.keyboard.press("ArrowDown");
        assert.ok(await duplicateRows.nth(1).evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Space");
        await details.waitFor();
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-82");
        assert.equal(
            await serverArrival(details).getAttribute("datetime"),
            "2026-11-20T13:59:38.571Z",
        );
        await page.keyboard.press("Escape");
        await details.waitFor({ state: "hidden" });
        assert.ok(await duplicateRows.nth(1).evaluate((node) => node === document.activeElement));
        for (let index = 1; index < 24; index += 1) await page.keyboard.press("ArrowDown");
        assert.equal(await table.locator("tr:focus").getAttribute("aria-rowindex"), "29");
        assert.ok((await rows(page).count()) < 32);
    });
});

test("the inline packet inspector updates in place and retains an excluded exact selection until the filter clears", async () => {
    await withPackets({}, async (page) => {
        const list = scroller(page);
        const table = packetTable(page);
        const first = reception(page, "reception-95-83");
        const second = reception(page, "reception-95-82");
        const selected = table.locator("tr[data-selected]");
        const details = inspector(page);
        const code = first.getByRole("cell", { name: "A46F29", exact: true }).locator("code");
        assert.equal(await code.textContent(), "A46F29");
        assert.ok(
            await code.evaluate((node) => {
                const { color, textDecorationLine } = getComputedStyle(node);
                const sample = document.createElement("span");
                sample.style.color = "var(--ks-accent)";
                node.after(sample);
                const accentColor = getComputedStyle(sample).color;
                sample.remove();
                return (
                    !node.closest('a, button, [role="link"], [role="button"]') &&
                    !node.hasAttribute("tabindex") &&
                    textDecorationLine === "none" &&
                    color === accentColor
                );
            }),
            "The code is static text, not an interactive control",
        );
        const summary = first.getByText("Tag 4294967295", { exact: true });
        const text = await summary.evaluate((node) => {
            const range = document.createRange();
            range.selectNodeContents(node);
            const box = range.getBoundingClientRect();
            return { start: box.left + 2, end: box.left + 80, y: box.top + box.height / 2 };
        });
        await page.mouse.move(text.start, text.y);
        await page.mouse.down();
        await page.mouse.move(text.end, text.y, { steps: 6 });
        await page.mouse.up();
        assert.ok(
            await page.evaluate(() => getSelection()?.toString()),
            "Dragging across the summary selects text, not the row",
        );
        assert.equal(await details.count(), 0);
        await first
            .getByRole("cell", { name: "KUN", exact: true })
            .click({ modifiers: ["Control"] });
        assert.equal(await details.count(), 0);
        await code.click();
        await details.waitFor();
        assert.ok(await first.evaluate((node) => node === document.activeElement));
        assert.equal(
            await details.locator('dt:text-is("Trace tag") + dd').innerText(),
            "4294967295",
        );
        await serverArrival(details).hover();
        await page
            .getByRole("tooltip")
            .filter({ hasText: /15:59:49/ })
            .waitFor();
        const trace = details.getByRole("region", { name: "Path", exact: true });
        assert.match(await trace.innerText(), /SNR samples, not a node path/);
        assert.equal(await trace.getByText("View on map").count(), 0);
        const original = await details.elementHandle();

        const region = second.getByRole("cell", { name: "VNO", exact: true });
        await region.click();
        assert.ok(await details.evaluate((node, initial) => node === initial, original));
        assert.ok(await second.evaluate((node) => node === document.activeElement));
        assert.equal(await second.getAttribute("aria-current"), "true");
        assert.equal(await second.getAttribute("aria-haspopup"), null);
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-82");
        assert.equal(
            await serverArrival(details).getAttribute("datetime"),
            "2026-11-20T13:59:38.571Z",
        );
        await list.getByRole("columnheader", { name: "Code", exact: true }).click();
        assert.ok(await details.isVisible(), "A column header click leaves details open");
        await region.click();

        const hasUniformBorder = (row, width) => {
            const cells = Array.from(row.cells, (cell) => getComputedStyle(cell, "::before"));
            const color = cells[0].borderBlockStartColor;
            const edge = (style, side) =>
                style[`border${side}Width`] === width &&
                style[`border${side}Style`] === "solid" &&
                style[`border${side}Color`] === color;
            return (
                cells.every((cell) => edge(cell, "BlockStart") && edge(cell, "BlockEnd")) &&
                edge(cells[0], "InlineStart") &&
                edge(cells.at(-1), "InlineEnd")
            );
        };
        assert.ok(
            await second.evaluate(hasUniformBorder, "1px"),
            "Pointer selection has an even border across all cells",
        );
        await page.keyboard.press("ArrowDown");
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-81");
        assert.ok(
            await selected.evaluate(
                (node) => node === document.activeElement && node.matches(":focus-visible"),
            ),
        );
        assert.ok(
            await selected.evaluate(hasUniformBorder, "2px"),
            "Keyboard focus has a continuous, thicker border",
        );
        assert.equal(
            await serverArrival(details).getAttribute("datetime"),
            "2026-11-20T13:59:27.857Z",
        );

        const edit = arrivalEdit(page);
        await edit.click();
        const editor = arrivalEditor(page);
        await fillArrival(editor, "2026-11-19 16:00", "2026-11-19 16:15");
        await arrivalApply(editor).click();
        assert.ok(await details.evaluate((node, initial) => node === initial, original));
        assert.ok(
            await details.getByText("Outside the current filter", { exact: true }).isVisible(),
        );
        assert.equal(
            await serverArrival(details).getAttribute("datetime"),
            "2026-11-20T13:59:27.857Z",
        );
        assert.equal(await selected.count(), 0);
        for (const name of ["Previous", "Next"])
            assert.ok(await details.getByRole("button", { name, exact: true }).isDisabled());
        await edit.press("Escape");
        assert.ok(
            await details.isVisible(),
            "Escape on a filter control does not close the inspector",
        );

        await hideFilters(page).press("Enter");
        assert.equal(await showFilters(page).locator(".packets-filter-count").innerText(), "1");
        assert.ok(await details.isVisible());
        assert.equal(
            await rows(page).first().locator("time").getAttribute("datetime"),
            "2026-11-19T14:14:43.928Z",
        );
        await showFilters(page).press("Enter");
        await filters(page)
            .getByRole("button", { name: "Clear arrival time", exact: true })
            .click();
        assert.equal(
            await details.getByText("Outside the current filter", { exact: true }).count(),
            0,
        );
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-81");
        await detailClose(details).click();
        await details.waitFor({ state: "hidden" });
        assert.ok(
            await second.evaluate((node) => node === document.activeElement),
            "Closing restores the original opener, not the browsed reception",
        );
    });
});

test("closing an inspector with an offscreen virtual opener focuses the list without resetting its scroll", async () => {
    await withPackets({ viewport: { width: 1440, height: 720 } }, async (page) => {
        const opener = reception(page, "reception-95-83");
        const list = scroller(page);
        const details = inspector(page);
        await opener.getByRole("cell", { name: "A46F29", exact: true }).click();
        await detailClose(details).focus();
        await list.evaluate((node) => {
            node.scrollTop = node.scrollHeight;
        });
        await opener.waitFor({ state: "detached" });
        await historyCount(page, 64).waitFor();
        const top = await list.evaluate((node) => node.scrollTop);
        await page.keyboard.press("Escape");
        await details.waitFor({ state: "hidden" });
        assert.ok(await list.evaluate((node) => node === document.activeElement));
        assert.ok(top > 0);
        assert.equal(await list.evaluate((node) => node.scrollTop), top);
    });
});

test("inspector navigation prefetches before loaded history ends and scrolls only when a selection leaves view", async () => {
    await withPackets({ viewport: { width: 1440, height: 800 } }, async (page) => {
        const list = scroller(page);
        const table = packetTable(page);
        const opener = reception(page, "reception-95-83");
        const details = inspector(page);
        const selected = table.locator("tr[data-selected]");
        const position = () =>
            list.evaluate((node) => ({
                top: node.scrollTop,
                left: node.scrollLeft,
                pageTop: scrollY,
            }));
        const selectedIsVisible = () =>
            selected.evaluate((row) => {
                const frame = row.closest("[data-packet-table-scroll]");
                const bounds = row.getBoundingClientRect();
                return (
                    bounds.top >= row.closest("table").tHead.getBoundingClientRect().bottom - 1 &&
                    bounds.bottom <= frame.getBoundingClientRect().top + frame.clientHeight + 1
                );
            });
        assert.equal(await reception(page, "reception-95-52").count(), 0);
        await opener.press("Enter");
        const close = detailClose(details);
        await close.focus();
        const start = await position();
        assert.equal(await table.getAttribute("aria-rowcount"), "36");
        await page.keyboard.press("ArrowDown");
        assert.deepEqual(
            await position(),
            start,
            "An already visible selection must not scroll the table",
        );

        for (let index = 0; index < 17; index += 1) await page.keyboard.press("ArrowDown");
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-65");
        assert.ok(
            await details.getByRole("button", { name: "Next", exact: true }).isEnabled(),
            "Navigation has not reached the tail",
        );
        await historyCount(page, 64).waitFor();
        assert.equal(
            await selected.getAttribute("data-reception-id"),
            "reception-95-65",
            "Prefetch keeps the exact selection",
        );

        for (let index = 0; index < 14; index += 1) await page.keyboard.press("ArrowDown");
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-51");
        assert.equal(
            await serverArrival(details).getAttribute("datetime"),
            "2026-11-20T13:54:06.428Z",
        );
        assert.ok(await close.evaluate((node) => node === document.activeElement));
        const end = await position();
        assert.ok(end.top > start.top && end.left === start.left && end.pageTop === start.pageTop);
        assert.ok(await selectedIsVisible());
        for (let index = 0; index < 32; index += 1) await page.keyboard.press("ArrowUp");
        assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-83");
        assert.ok((await position()).top < end.top);
        assert.ok(await selectedIsVisible());
        const hint = details.getByText("Close and clear selection", { exact: true });
        await hint.waitFor();
        await page.keyboard.press("Escape");
        await hint.waitFor({ state: "hidden" });
        assert.ok(await close.evaluate((node) => node === document.activeElement));
        await page.keyboard.press("Escape");
        await details.waitFor({ state: "hidden" });
        assert.ok(await opener.evaluate((node) => node === document.activeElement));
    });
});

test("the mobile details drawer keeps focus while keyboard navigation skips feed markers and returns to the original card", async () => {
    await withPackets(
        { viewport: { width: 320, height: 700 }, isMobile: true, hasTouch: true },
        async (page) => {
            const opener = reception(page, "reception-95-83");
            const details = detailDrawer(page);
            const selected = scroller(page).locator('[aria-current="true"]');
            const previous = details.getByRole("button", { name: "Previous", exact: true });
            const list = scroller(page).getByRole("list");
            const marker = list.locator('[data-feed-status="live"]');
            await marker.tap();
            assert.equal(await details.count(), 0);
            assert.equal(await marker.getByRole("button").count(), 0);
            await opener.press("Space");
            await details.waitFor();
            await page.keyboard.press("Space");
            await details.waitFor({ state: "hidden" });
            await opener.and(page.locator(":focus")).waitFor();
            assert.equal(await opener.getAttribute("aria-current"), "true");
            await opener.press("Space");
            await details.waitFor();
            assert.match(await details.ariaSnapshot(), /Up and Down arrow keys/);
            assert.ok(await previous.isDisabled());
            const drawer = await details.elementHandle();
            const focus = await page.evaluateHandle(() => document.activeElement);
            const status = details
                .getByRole("status")
                .filter({ hasText: /^Reception \d+ of \d+:/ });
            const close = detailClose(details);
            const closeBounds = await close.boundingBox();
            assert.ok(closeBounds.width >= 44 && closeBounds.height >= 44);
            await page.keyboard.press("ArrowUp");
            assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-83");
            await page.keyboard.press("ArrowDown");
            assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-82");
            assert.equal(
                await serverArrival(details).getAttribute("datetime"),
                "2026-11-20T13:59:38.571Z",
            );
            assert.match(await status.innerText(), /A46F29.*VNO/);
            assert.ok(await details.evaluate((node, original) => node === original, drawer));
            assert.ok(await focus.evaluate((node) => node === document.activeElement));
            await page.keyboard.press("Control+ArrowDown");
            assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-82");
            for (let index = 0; index < 4; index += 1) await page.keyboard.press("ArrowDown");
            assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-78");
            await close.focus();
            await page.keyboard.press("ArrowUp");
            assert.equal(await selected.getAttribute("data-reception-id"), "reception-95-79");
            assert.ok(await close.evaluate((node) => node === document.activeElement));
            const hint = details.getByText("Close and clear selection", { exact: true });
            await hint.waitFor();
            await page.keyboard.press("Escape");
            await hint.waitFor({ state: "hidden" });
            assert.ok(await details.isVisible());
            await page.keyboard.press("Escape");
            await details.waitFor({ state: "hidden" });
            await opener.and(page.locator(":focus")).waitFor();
            await showDetails(page).tap();
            assert.equal(
                await serverArrival(details).getAttribute("datetime"),
                "2026-11-20T13:59:06.428Z",
            );
            await close.press("Enter");
            await details.waitFor({ state: "hidden" });
            await opener.and(page.locator(":focus")).waitFor();
            assert.equal(await showDetails(page).count(), 0);
        },
    );
});

test("reception details separate Transport and Scope in the desktop inspector and on a phone", async () => {
    for (const width of [1440, 320]) {
        const touch = width === 320;
        await withPackets(
            { viewport: { width, height: 800 }, isMobile: touch, hasTouch: touch },
            async (page) => {
                const row = reception(page, "reception-95-79");
                const badgeScope = row.getByText("#baltics", { exact: true });
                assert.ok(await badgeScope.isVisible());
                const scopeColor = await badgeScope.evaluate(
                    (node) => getComputedStyle(node).color,
                );
                if (touch) await row.tap();
                else
                    await row.getByRole("cell", { name: "T·Direct #baltics", exact: true }).click();
                const details = touch ? detailDrawer(page) : inspector(page);
                await details.waitFor();
                const fact = (name) => details.locator(`dt:text-is("${name}") + dd`);
                const transport = fact("Transport");
                const scope = fact("Scope");
                const arrival = fact("Server arrival");
                assert.match(await transport.innerText(), /^(Transport Direct|T-Direct)$/);
                const scopeValue = scope.locator("code");
                assert.equal(await scopeValue.innerText(), "#baltics");
                assert.equal(
                    await scopeValue.evaluate((node) => getComputedStyle(node).color),
                    scopeColor,
                );
                assert.equal(
                    await scopeValue.evaluate((node) => getComputedStyle(node).fontWeight),
                    "700",
                );
                if (touch)
                    await details.getByRole("button", { name: "Previous", exact: true }).tap();
                else await page.keyboard.press("ArrowUp");
                const noScope = details.getByText("No scope", { exact: true });
                assert.ok(await noScope.isVisible());
                assert.notEqual(
                    await noScope.evaluate((node) => getComputedStyle(node).color),
                    scopeColor,
                );
                assert.deepEqual(await dateTimes(arrival), ["2026-11-20T13:59:17.142Z"]);
            },
        );
    }
});

test("arrival validation distinguishes reversed bounds and both Vilnius DST transitions outside the browser time zone", async () => {
    await withPackets(
        { viewport: { width: 320, height: 700 }, timezoneId: "America/New_York" },
        async (page) => {
            const newest = () => rows(page).first().locator("time").getAttribute("datetime");
            const initial = await newest();
            await showFilters(page).press("Enter");
            await arrivalEdit(page).press("Enter");
            const editor = arrivalEditor(page);
            const from = editor.getByLabel("From", { exact: true });
            const to = editor.getByLabel("To", { exact: true });
            await from.and(page.locator(":focus")).waitFor();
            assert.ok(await editor.getByText(/Europe\/Vilnius/).isVisible());
            for (const [start, end, invalid, error] of [
                ["2026-11-19 16:15", "2026-11-19 16:00", to, /To must be later than From/],
                ["2026-03-29 03:30", "2026-03-29 04:30", from, /This time is skipped/],
                ["2026-10-25 03:30", "2026-10-25 04:30", from, /This time occurs twice/],
            ]) {
                await fillArrival(editor, start, end);
                await arrivalApply(editor).press("Enter");
                assert.ok(await editor.getByText(error).isVisible());
                assert.equal(await invalid.getAttribute("aria-invalid"), "true");
                assert.ok(await invalid.evaluate((node) => node === document.activeElement));
                assert.equal(await newest(), initial);
            }
            await fillArrival(editor, "2026-11-19 16:00", "2026-11-19 16:15");
            await to.press("Enter");
            await editor.waitFor({ state: "hidden" });
            assert.equal(await newest(), "2026-11-19T14:14:43.928Z");
            assert.deepEqual(await dateTimes(activeRange(page)), [
                "2026-11-19T14:00:00.000Z",
                "2026-11-19T14:15:00.000Z",
            ]);
        },
    );
});

test("the arrival calendar fills same-day defaults and preserves exact times when editing or canceling a draft", async () => {
    await withPackets({ timezoneId: "America/New_York" }, async (page) => {
        const initial = await rows(page).first().locator("time").getAttribute("datetime");
        const edit = arrivalEdit(page);
        const editor = arrivalEditor(page);
        const from = editor.getByLabel("From", { exact: true });
        const to = editor.getByLabel("To", { exact: true });
        const nov19 = arrivalDay(editor, "2026-11-19");
        const nov20 = arrivalDay(editor, "2026-11-20");
        const active = activeRange(page);
        await edit.press("Enter");
        assert.equal(await editor.getByRole("grid").count(), 1);
        await editor.getByRole("button", { name: "Next month", exact: true }).click();
        assert.ok(await arrivalDay(editor, "2026-12-19").isVisible());
        await editor.getByRole("button", { name: "Previous month", exact: true }).click();
        assert.equal(await from.inputValue(), "");
        assert.equal(await to.inputValue(), "");
        await nov19.press("Enter");
        await nov19.press("Enter");
        assert.equal(await from.inputValue(), "2026-11-19 00:00");
        assert.equal(await to.inputValue(), "2026-11-19 23:59:59");
        assert.equal(await active.textContent(), "All times");
        assert.equal(await rows(page).first().locator("time").getAttribute("datetime"), initial);
        await arrivalApply(editor).press("Enter");
        await editor.waitFor({ state: "hidden" });
        assert.deepEqual(await dateTimes(active), [
            "2026-11-18T22:00:00.000Z",
            "2026-11-19T21:59:59.000Z",
        ]);
        assert.equal(
            (await active.textContent()).match(/2026-11-19/g).length,
            1,
            "The same-day summary prints the date once",
        );
        const dayTimes = await dateTimes(rows(page));
        assert.ok(
            dayTimes.length &&
                dayTimes.every(
                    (time) =>
                        time >= "2026-11-18T22:00:00.000Z" && time < "2026-11-19T21:59:59.000Z",
                ),
        );

        await edit.click();
        await fillArrival(editor, "2026-11-19 16:14:43", "2026-11-20 16:15");
        assert.equal(
            await nov20.getAttribute("aria-selected"),
            "true",
            "Manual dates are reflected in the calendar",
        );
        await nov19.press("Enter");
        await nov19.press("Enter");
        assert.equal(await from.inputValue(), "2026-11-19 16:14:43");
        assert.equal(await to.inputValue(), "2026-11-19 16:15");
        assert.deepEqual(
            await dateTimes(rows(page)),
            dayTimes,
            "Calendar edits must remain drafts until Apply",
        );
        const brush = histogram(page).locator(".time-histogram-brush:not([data-applied])");
        const widthPercent = parseFloat(await brush.evaluate((node) => node.style.width));
        assert.ok(
            Math.abs(widthPercent - (17 / 86400) * 100) < 0.001,
            "The histogram previews typed seconds without snapping to a bucket",
        );
        await arrivalApply(editor).click();
        await editor.waitFor({ state: "hidden" });
        assert.deepEqual(await dateTimes(active), [
            "2026-11-19T14:14:43.000Z",
            "2026-11-19T14:15:00.000Z",
        ]);
        assert.deepEqual(await dateTimes(rows(page)), ["2026-11-19T14:14:43.928Z"]);

        await edit.click();
        await nov20.click();
        await nov20.click();
        await editor.getByRole("button", { name: "Cancel", exact: true }).click();
        await editor.waitFor({ state: "hidden" });
        assert.deepEqual(await dateTimes(rows(page)), ["2026-11-19T14:14:43.928Z"]);
        await edit.click();
        assert.equal(await nov19.getAttribute("aria-selected"), "true");
        assert.notEqual(await nov20.getAttribute("aria-selected"), "true");
        assert.equal(await from.inputValue(), "2026-11-19 16:14:43");
        assert.equal(await to.inputValue(), "2026-11-19 16:15");
    });
});

test("a touch calendar applies valid defaults and adjusts an overnight range without clipping its controls", async () => {
    await withPackets(
        { viewport: { width: 320, height: 700 }, isMobile: true, hasTouch: true },
        async (page) => {
            await showFilters(page).tap();
            const edit = arrivalEdit(page);
            await edit.tap();
            const editor = arrivalEditor(page);
            const apply = arrivalApply(editor);
            const active = activeRange(page);
            const start = arrivalDay(editor, "2026-11-19");
            const end = arrivalDay(editor, "2026-11-20");
            await page.waitForFunction(
                (node) => {
                    const panel = node.getBoundingClientRect();
                    return [
                        '[data-value="2026-11-19"]',
                        '[data-value="2026-11-20"]',
                        'button[type="submit"]',
                    ].every((selector) => {
                        const box = node.querySelector(selector)?.getBoundingClientRect();
                        return (
                            box?.height > 0 &&
                            box.top >= Math.max(0, panel.top) &&
                            box.bottom <= Math.min(innerHeight, panel.bottom) + 1
                        );
                    });
                },
                await editor.elementHandle(),
                { timeout: 4000 },
            );
            await start.tap();
            await end.tap();
            assert.equal(await start.getAttribute("aria-selected"), "true");
            assert.equal(await end.getAttribute("aria-selected"), "true");
            assert.equal(
                await editor.getByLabel("From", { exact: true }).inputValue(),
                "2026-11-19 00:00",
            );
            assert.equal(
                await editor.getByLabel("To", { exact: true }).inputValue(),
                "2026-11-20 23:59:59",
            );
            assert.equal(await active.textContent(), "All times");
            await apply.tap();
            await editor.waitFor({ state: "hidden" });
            assert.deepEqual(await dateTimes(active), [
                "2026-11-18T22:00:00.000Z",
                "2026-11-20T21:59:59.000Z",
            ]);

            await edit.tap();
            await fillArrival(editor, "2026-11-19 23:45", "2026-11-20 00:15");
            await apply.tap();
            await editor.waitFor({ state: "hidden" });
            await closeFilters(page).tap();
            assert.match(await active.textContent(), /2026-11-19.*23:45.*2026-11-20.*00:15/s);
            const times = await dateTimes(rows(page));
            assert.ok(
                times.length &&
                    times.every(
                        (time) =>
                            time >= "2026-11-19T21:45:00.000Z" && time < "2026-11-19T22:15:00.000Z",
                    ),
            );
            await noDocumentOverflow(page);
            await showFilters(page).tap();
            assert.match(await edit.innerText(), /23:45.*00:15/s);
        },
    );
});

test("packet filters scroll independently of the reception list in desktop and touch layouts", async () => {
    for (const width of [1440, 320]) {
        const touch = width === 320;
        await withPackets(
            { viewport: { width, height: 700 }, isMobile: touch, hasTouch: touch },
            async (page) => {
                if (touch) await showFilters(page).tap();
                const rail = touch
                    ? filterDrawer(page).locator(".packets-drawer-scroll")
                    : filterRail(page).getByRole("group", { name: "Filter options" });
                const list = scroller(page);
                const before = await list.evaluate((node) => node.scrollTop);
                const section = (name) => rail.getByRole("button", { name, exact: true });
                for (const name of ["Packet type", "Scope", "Observer", "Region"]) {
                    assert.equal(await section(name).getAttribute("aria-expanded"), "false");
                    if (touch) await section(name).tap();
                    else await section(name).press("Enter");
                }
                assert.ok(
                    await rail.evaluate(
                        (node) =>
                            node.scrollHeight > node.clientHeight &&
                            /^(auto|scroll)$/.test(getComputedStyle(node).overflowY),
                    ),
                );
                if (!touch) {
                    await rail.press("End");
                    await page.waitForFunction(
                        (node) => node.scrollTop === node.scrollHeight - node.clientHeight,
                        await rail.elementHandle(),
                        { timeout: 3000 },
                    );
                }
                const vno = rail.getByRole("checkbox", { name: "VNO", exact: true });
                if (touch) await vno.tap();
                else await vno.press("Space");
                assert.equal(await vno.getAttribute("aria-checked"), "true");
                assert.ok(await rail.evaluate((node) => node.scrollTop > 0));
                assert.equal(await list.evaluate((node) => node.scrollTop), before);
                if (touch) await closeFilters(page).tap();
                await noDocumentOverflow(page);
            },
        );
    }
});

test("SDK agents can set calendar dates, expand a filter and explicitly load the next reception page", async () => {
    await withPackets(
        { viewport: { width: 1440, height: 720 } },
        async (page) => {
            const act = async (steps) => {
                const result = await page.evaluate(async (steps) => {
                    const { agent } = await import("/tests/app-agent.mjs");
                    return agent.act({ steps });
                }, steps);
                assert.equal(result.ok, true, result.error?.message);
            };
            await act([
                { ref: "Edit arrival time", action: "press" },
                { ref: "Arrival dates", action: "setValue", args: [["2026-11-19", "2026-11-19"]] },
            ]);
            const editor = arrivalEditor(page);
            assert.equal(
                await editor.getByLabel("From", { exact: true }).inputValue(),
                "2026-11-19 00:00",
            );
            assert.equal(
                await editor.getByLabel("To", { exact: true }).inputValue(),
                "2026-11-19 23:59:59",
            );
            await act([
                { ref: "From", action: "setValue", args: ["2026-11-19 16:14:43"] },
                { ref: "To", action: "setValue", args: ["2026-11-19 16:15"] },
            ]);
            assert.equal(
                await rows(page).first().locator("time").getAttribute("datetime"),
                "2026-11-20T13:59:49.285Z",
            );
            await act([
                { ref: "Apply range", action: "press" },
                { ref: "Hide filters", action: "press" },
            ]);
            assert.equal(await arrivalEdit(page).isVisible(), false);
            assert.deepEqual(await dateTimes(rows(page)), ["2026-11-19T14:14:43.928Z"]);
            await act([
                { ref: "Show filters", action: "press" },
                { ref: "Clear arrival time", action: "press" },
            ]);
            assert.equal(
                await rows(page).first().locator("time").getAttribute("datetime"),
                "2026-11-20T13:59:49.285Z",
            );
            await act([
                { ref: "Region", action: "setOpen", args: [false] },
                { ref: "Region", action: "setOpen", args: [true] },
                { ref: "KUN", action: "setChecked", args: [true] },
            ]);
            const regions = await rows(page).locator("td:nth-child(5)").allTextContents();
            assert.ok(regions.length > 0);
            assert.deepEqual([...new Set(regions)], ["KUN"]);
            await historyCount(page, 32).waitFor();
            await act([{ ref: "Load older receptions", action: "press" }]);
            await historyCount(page, 64).waitFor();
            assert.equal(await packetTable(page).getAttribute("aria-rowcount"), "65");
        },
        true,
    );
});

test("histogram confirmation previews a reverse brush, restores focus, and cancels without losing the applied range", async () => {
    await withPackets({ timezoneId: "America/New_York" }, async (page) => {
        const chart = histogram(page);
        const bins = chart.locator("[data-histogram-bucket]");
        const bucketStarts = () =>
            bins.evaluateAll((nodes) => nodes.map((node) => node.dataset.histogramBucket));
        const domain = await bucketStarts();
        const confirmation = page.getByRole("dialog", { name: "Selected time range", exact: true });
        const active = activeRange(page);
        const newest = () => rows(page).first().locator("time").getAttribute("datetime");
        const initial = await newest();
        const brush = chart.locator(".time-histogram-brush");
        assert.equal(domain.length, 96);
        assert.equal(domain[0], "2026-11-19T14:00:00.000Z");
        assert.ok(await chart.getByText(/Nov 19.*16:00/).isVisible());
        assert.ok(await chart.getByText(/Nov 20.*16:00/).isVisible());
        await bins.nth(1).hover();
        const readout = chart.locator(".time-histogram-inspect");
        await readout.waitFor();
        assert.match(await readout.innerText(), /112 receptions/i);

        await rows(page).first().press("Enter");
        await hideFilters(page).press("Enter");
        const show = showFilters(page);
        assert.ok(await show.evaluate((node) => node === document.activeElement));
        const reverseDrag = async (cancel) => {
            const [earlier, later] = await Promise.all([
                bins.nth(1).boundingBox(),
                bins.nth(2).boundingBox(),
            ]);
            await page.mouse.move(later.x + later.width / 2, later.y + later.height / 2);
            await page.mouse.down();
            await page.mouse.move(earlier.x + earlier.width / 2, earlier.y + earlier.height / 2, {
                steps: 4,
            });
            if (cancel) await page.keyboard.press("Escape");
            await page.mouse.up();
        };
        await reverseDrag(false);
        await confirmation.waitFor();
        assert.match(await confirmation.innerText(), /2026-11-19.*16:15.*16:45/s);
        assert.equal(await confirmation.getByRole("combobox").count(), 0);
        assert.equal(await newest(), initial, "A draft must not filter the list");
        assert.equal(await active.textContent(), "All times");
        assert.ok(await brush.isVisible());
        await confirmation.getByRole("button", { name: "Zoom", exact: true }).click();
        await confirmation.waitFor({ state: "hidden" });
        const zoomedNewest = "2026-11-19T14:44:47.142Z";
        assert.equal(await newest(), zoomedNewest);
        const applied = await active.textContent();
        assert.match(applied, /2026-11-19.*16:15.*16:45/s);
        assert.ok(await inspector(page).isVisible());
        assert.ok(await show.evaluate((node) => node === document.activeElement));

        for (const dismiss of ["Escape", "Cancel"]) {
            await bins.nth(3).click();
            await confirmation.waitFor();
            assert.equal(
                await active.textContent(),
                applied,
                "A new chart selection preserves the applied range",
            );
            assert.equal(await newest(), zoomedNewest);
            if (dismiss === "Escape") await page.keyboard.press("Escape");
            else await confirmation.getByRole("button", { name: dismiss, exact: true }).click();
            await confirmation.waitFor({ state: "hidden" });
            assert.equal(await newest(), zoomedNewest);
        }
        await reverseDrag(true);
        assert.equal(
            await confirmation.isVisible(),
            false,
            "Canceling an in-progress brush must not open confirmation",
        );
        assert.equal(await newest(), zoomedNewest);

        await show.press("Enter");
        const edit = arrivalEdit(page);
        const editor = arrivalEditor(page);
        const to = editor.getByLabel("To", { exact: true });
        await edit.click();
        assert.equal(
            await editor.getByLabel("From", { exact: true }).inputValue(),
            "2026-11-19 16:15",
        );
        assert.equal(await to.inputValue(), "2026-11-19 16:45");
        await to.fill("2026-11-19 16:40");
        await page.keyboard.press("Escape");
        await editor.waitFor({ state: "hidden" });
        assert.ok(await edit.evaluate((node) => node === document.activeElement));
        await edit.click();
        assert.equal(await to.inputValue(), "2026-11-19 16:45");
        await page.keyboard.press("Escape");
        await editor.waitFor({ state: "hidden" });

        await bins.nth(3).click();
        await confirmation.getByRole("button", { name: "Zoom", exact: true }).click();
        assert.ok(
            await packetTable(page)
                .getByText("No receptions match the current filters.", { exact: true })
                .isVisible(),
        );
        assert.deepEqual(await bucketStarts(), domain);
        await filters(page)
            .getByRole("button", { name: "Clear arrival time", exact: true })
            .click();
        assert.equal(await newest(), initial);
        assert.equal(await packetTable(page).locator("[data-feed-status]").count(), 3);
        assert.equal(await brush.count(), 0);
        await edit.click();
        assert.equal(await editor.getByLabel("From", { exact: true }).inputValue(), "");
        assert.equal(await to.inputValue(), "");
    });
});

test("scope, observer, region and type compose across hidden filters without changing the histogram domain", async () => {
    await withPackets({}, async (page) => {
        const table = packetTable(page);
        const filter = filters(page);
        const bins = histogram(page).locator("[data-histogram-bucket]");
        const bucketStarts = () =>
            bins.evaluateAll((nodes) => nodes.map((node) => node.dataset.histogramBucket));
        const domain = await bucketStarts();
        const search = filter.getByLabel("Search packet type", { exact: true });
        const section = (name) => filter.getByRole("button", { name, exact: true });
        const choice = (name) => filter.getByRole("checkbox", { name, exact: true });
        const only = (name) => filter.getByRole("button", { name: `Only ${name}`, exact: true });
        const types = () =>
            rows(page)
                .locator("[data-packet-type]")
                .evaluateAll((nodes) =>
                    [...new Set(nodes.map((node) => node.dataset.packetType))].sort(),
                );
        const newest = () => rows(page).first().getAttribute("data-reception-id");
        await rows(page).first().press("Enter");
        const details = inspector(page);
        const selectedTime = await dateTimes(details);

        const initial = await newest();
        await openFilterSection(filter, "Packet type");
        await search.fill("advert");
        assert.ok(
            await filter
                .getByRole("group", { name: "Packet type options" })
                .locator('[data-packet-type="0x04"]')
                .isVisible(),
        );
        assert.equal(await choice("Text").isVisible(), false);
        assert.equal(
            await newest(),
            initial,
            "Searching filter choices does not filter receptions",
        );
        await only("Advert").press("Enter");
        assert.deepEqual(await types(), ["0x04"]);
        await search.fill("");
        await choice("Text").press("Space");
        assert.deepEqual(await types(), ["0x02", "0x04"]);
        await section("Packet type").press("Enter");
        assert.equal(await choice("Advert").isVisible(), false);
        assert.deepEqual(await types(), ["0x02", "0x04"]);

        for (const name of ["Scope", "Observer", "Region"]) await openFilterSection(filter, name);
        await choice("#baltics").click();
        await choice("Kaunas 1").click();
        assert.equal(await newest(), "reception-94-114");
        await choice("VNO").click();
        await choice("KUN").click();
        assert.equal(await newest(), "reception-94-114");
        await only("VNO").press("Enter");
        assert.ok(
            await table
                .getByText("No receptions match the current filters.", { exact: true })
                .isVisible(),
        );
        assert.ok(
            await details.getByText("Outside the current filter", { exact: true }).isVisible(),
        );
        assert.deepEqual(await dateTimes(details), selectedTime);
        await only("KUN").press("Enter");
        assert.equal(await newest(), "reception-94-114");

        await hideFilters(page).press("Enter");
        assert.equal(await showFilters(page).locator(".packets-filter-count").innerText(), "4");
        assert.equal(await newest(), "reception-94-114");
        assert.deepEqual(await bucketStarts(), domain);
        await bins.nth(4).click();
        await page
            .getByRole("dialog", { name: "Selected time range", exact: true })
            .getByRole("button", { name: "Zoom", exact: true })
            .click();
        assert.equal(await showFilters(page).locator(".packets-filter-count").innerText(), "5");
        assert.deepEqual(
            await rows(page).evaluateAll((nodes) => nodes.map((node) => node.dataset.receptionId)),
            ["reception-4-54", "reception-4-30", "reception-4-6"],
        );
        assert.deepEqual(await bucketStarts(), domain);
        await showFilters(page).press("Enter");
        assert.match(await section("Region").innerText(), /1 selected/);
        await openFilterSection(filter, "Region");
        assert.equal(await choice("KUN").getAttribute("aria-checked"), "true");
        await filter.getByRole("button", { name: "Clear arrival time", exact: true }).click();
        assert.equal(await newest(), "reception-94-114");
    });
});

test("touch packet code search trims and matches partial input across history without moving or filtering the histogram", async () => {
    await withPackets(
        { viewport: { width: 320, height: 700 }, isMobile: true, hasTouch: true },
        async (page) => {
            const search = page.getByRole("searchbox", {
                name: "Search by packet code",
                exact: true,
            });
            const chart = histogram(page);
            const plot = chart.locator("[data-histogram-plot]");
            const starts = () =>
                chart
                    .locator("[data-histogram-bucket]")
                    .evaluateAll((nodes) => nodes.map((node) => node.dataset.histogramBucket));
            const fullDomain = await starts();
            const [inputBox, plotBox] = await Promise.all([
                search.boundingBox(),
                plot.boundingBox(),
            ]);
            assert.ok(inputBox.y + inputBox.height <= plotBox.y);
            assert.ok(
                Math.abs(inputBox.x - plotBox.x) <= 1 &&
                    Math.abs(inputBox.width - plotBox.width) <= 1,
            );
            assert.equal(await rows(page).getByText("A41000", { exact: true }).count(), 0);
            const codes = () => rows(page).locator("code.packet-reception-code").allTextContents();
            await search.fill(" a41000 ");
            assert.deepEqual(await codes(), ["A41000", "A41000"]);
            await search.fill("41000");
            assert.deepEqual(await codes(), ["A41000", "A41000"]);
            await showFilters(page).tap();
            await filterDrawer(page).getByRole("button", { name: "Region", exact: true }).tap();
            await filterDrawer(page)
                .getByRole("group", { name: "Region options" })
                .getByRole("checkbox", { name: "KUN", exact: true })
                .tap();
            await closeFilters(page).tap();
            assert.equal(await search.inputValue(), "41000");
            assert.deepEqual(
                await rows(page).evaluateAll((nodes) =>
                    nodes.map((node) => node.dataset.receptionId),
                ),
                ["reception-0-1"],
            );
            assert.ok(await rows(page).first().getByText("KUN", { exact: true }).isVisible());
            await search.fill("no-such-code");
            assert.ok(
                await scroller(page)
                    .getByText("No receptions match the current filters.", { exact: true })
                    .isVisible(),
            );
            await search.fill("");
            const matches = await rows(page).count();
            assert.ok(matches > 1);
            assert.equal(await rows(page).getByText("KUN", { exact: true }).count(), matches);
            assert.deepEqual(await starts(), fullDomain);
            await noDocumentOverflow(page);
        },
    );
});

test("the arrival editor closes before the inline inspector at the desktop breakpoint", async () => {
    await withPackets({ viewport: { width: 1024, height: 800 } }, async (page) => {
        const details = inspector(page);
        const editor = arrivalEditor(page);
        const edit = arrivalEdit(page);
        assert.equal(await editor.isVisible(), false);
        await rows(page).first().getByRole("cell").first().click();
        assert.equal(await showDetails(page).count(), 0);
        const title = details.getByRole("heading", { name: "Reception details", exact: true });
        const filterTitle = filterRail(page).getByRole("heading", {
            name: "Packet filters",
            exact: true,
        });
        const [filterBar, detailsBar] = await Promise.all([
            filterTitle.boundingBox(),
            title.boundingBox(),
        ]);
        assert.ok(
            Math.abs(filterBar.y - detailsBar.y) <= 12,
            "The persistent side panels begin at aligned workspace headers",
        );
        const close = detailClose(details);
        assert.ok(
            await close.evaluate((node) => {
                const style = getComputedStyle(node);
                return (
                    style.backgroundColor === "rgba(0, 0, 0, 0)" && style.borderTopWidth === "0px"
                );
            }),
            "The inspector close is a ghost action at rest",
        );
        await edit.click();
        assert.ok(await editor.getByLabel("From", { exact: true }).isVisible());
        const [trigger, list, panel] = await Promise.all([
            edit.boundingBox(),
            scroller(page).boundingBox(),
            details.boundingBox(),
        ]);
        assert.ok(trigger.y + trigger.height < list.y && list.x + list.width <= panel.x + 1);
        await page.keyboard.press("Escape");
        await editor.waitFor({ state: "hidden" });
        assert.ok(await details.isVisible(), "Escape dismisses the editor, not the inspector");
        await noDocumentOverflow(page);
    });
});
