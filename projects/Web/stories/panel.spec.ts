import { expect, test, type Locator, type Page } from "playwright/test";

test.beforeEach(async ({ context, baseURL }) => {
    await context.route("**/*", (route) =>
        new URL(route.request().url()).origin === baseURL ? route.continue() : route.abort(),
    );
});

async function openStory(page: Page, story: string) {
    await page.goto(`/iframe.html?id=shared-panel--${story}&viewMode=story`);
}

async function frame(locator: Locator) {
    const bounds = await locator.boundingBox();
    expect(bounds).not.toBeNull();
    return bounds!;
}

test("desktop sidebar headers align while both dividers resize the adjacent panes", async ({
    page,
}) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    await openStory(page, "desktop-sidebars");
    const collections = page.getByRole("region", { name: "Collections" });
    const notes = page.getByRole("region", { name: "Field notes" });
    const left = page.getByRole("separator", { name: "Resize collections" });
    const right = page.getByRole("separator", { name: "Resize field notes" });
    const leftHeader = collections.locator("header");
    const rightHeader = notes.locator("header");
    const assertAlignment = async () => {
        const [a, b] = await Promise.all([frame(leftHeader), frame(rightHeader)]);
        expect(a.y).toBeCloseTo(b.y);
        expect(a.y + a.height).toBeCloseTo(b.y + b.height);
    };
    await expect(left).toBeVisible();
    await expect(right).toBeVisible();
    await assertAlignment();
    const leftBefore = await frame(collections);
    await left.press("Home");
    await expect.poll(async () => (await frame(collections)).width).toBeLessThan(leftBefore.width);
    await expect(left).toBeFocused();
    const rightBefore = await frame(notes);
    const grip = await frame(right);
    await page.mouse.move(grip.x + grip.width / 2, grip.y + grip.height / 2);
    await page.mouse.down();
    expect(await frame(notes)).toEqual(rightBefore);
    await page.mouse.move(grip.x + grip.width / 2 - 44, grip.y + grip.height / 2, { steps: 5 });
    await page.mouse.up();
    await expect.poll(async () => (await frame(notes)).width).toBeGreaterThan(rightBefore.width);
    await right.press("End");
    await expect.poll(async () => (await frame(notes)).width).toBeLessThan(rightBefore.width);
    await assertAlignment();
});

test("desktop actions remain in place while only the notes body scrolls", async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 640 });
    await openStory(page, "desktop-sidebars");
    const notes = page.getByRole("region", { name: "Field notes" });
    const list = notes.getByRole("group", { name: "Note list" });
    const heading = notes.getByRole("heading", { name: "Field notes" });
    const reverseOrder = notes.getByRole("button", { name: "Reverse order" });
    const locations = notes.getByRole("button", { name: "Show note locations" });
    const first = list.getByRole("listitem").first();
    const baseline = await Promise.all([frame(notes), frame(heading), frame(reverseOrder)]);
    const initialRow = await frame(first);
    await list.press("End");
    await expect.poll(() => list.evaluate((node) => node.scrollTop)).toBeGreaterThan(0);
    expect((await frame(first)).y).toBeLessThan(initialRow.y);
    expect(await Promise.all([frame(notes), frame(heading), frame(reverseOrder)])).toEqual(
        baseline,
    );
    expect(await page.evaluate(() => scrollY)).toBe(0);
    await reverseOrder.press("Enter");
    await expect(first).toContainText("Last light under the alders");
    await expect(notes.getByRole("status")).toHaveText("Oldest first");
    await locations.press("Space");
    await expect(locations).toHaveAttribute("aria-pressed", "false");
    await expect(first).not.toContainText("Alder bend");
});

test("desktop and floating examples remain usable on a narrow canvas", async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 680 });
    await openStory(page, "desktop-sidebars");
    await expect(page.getByRole("heading", { name: "Field notes" })).toBeVisible();
    await expect(page.getByRole("separator")).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(320);

    await openStory(page, "floating-panel");
    const highlight = page.getByRole("button", { name: "Highlight trail" });
    await expect(highlight).toBeInViewport({ ratio: 1 });
    await expect(highlight).toHaveAttribute("aria-pressed", "true");
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(320);
});

for (const hasTouch of [false, true]) {
    test.describe(`packet identity on ${hasTouch ? "touch" : "desktop"}`, () => {
        test.use({ hasTouch, viewport: { width: hasTouch ? 320 : 960, height: 800 } });

        test("opening KLP only moves Summary by the two signal rows", async ({ page }) => {
            await page.goto(
                "/iframe.html?id=shared-inspectors-reception-details--complete&viewMode=story",
            );
            await page.getByRole("button", { name: "View packet group" }).click();
            const group = page.getByRole("region", { name: "Packet group overview" });
            const klp = group.getByRole("button", { name: /Open first reception in KLP/ });
            await expect(klp).toBeVisible();
            await page.evaluate(() => document.fonts.ready.then(() => true));
            const sharedRows = async (panel: Locator) => {
                const times = panel.locator(".group-arrivals time");
                const arrivals = await times.evaluateAll((elements) =>
                    elements.map((time) => {
                        const { right, top } = time.getBoundingClientRect();
                        return { right, top };
                    }),
                );
                expect(arrivals).toHaveLength(2);
                const badge = await frame(panel.getByRole("button", { name: "Node advert" }));
                const route = await frame(panel.getByRole("button", { name: "Flood" }));
                if (hasTouch) {
                    expect(badge.height).toBeGreaterThanOrEqual(44);
                    expect(route.height).toBeGreaterThanOrEqual(44);
                }
                return {
                    code: await frame(panel.locator(".packet-reception-code")),
                    badge,
                    route,
                    transport: await frame(panel.getByText("Transport", { exact: true })),
                    scope: await frame(panel.getByText("Lithuania", { exact: true })),
                    arrivals,
                };
            };
            const before = await sharedRows(group);
            const summary = (panel: Locator) =>
                frame(panel.getByRole("link", { name: /Market square/ }));
            const card = await summary(group);
            await klp.click();
            const reception = page.getByRole("region", { name: "Reception details" });
            await expect(reception.getByText("A41001")).toBeVisible();
            expect(await sharedRows(reception)).toEqual(before);
            const rssi = await frame(reception.getByText("RSSI"));
            const snr = await frame(reception.getByText("SNR"));
            expect(await summary(reception)).toEqual({ ...card, y: card.y + 2 * (snr.y - rssi.y) });
        });
    });
}

test.describe("narrow inspector header", () => {
    test.use({ viewport: { width: 320, height: 680 }, hasTouch: true, isMobile: true });

    test("a nested node keeps its full heading name and actions on one line", async ({ page }) => {
        await page.goto(
            "/iframe.html?id=shared-inspectors-reception-details--complete&viewMode=story",
        );
        const hop = page.getByRole("button", { name: /^Inspect hop 1\b/ });
        await hop.tap();
        await page.getByRole("button", { name: "Open Node overview for North relay" }).tap();

        const node = page.getByRole("region", { name: "Node overview" });
        const header = node.locator("header");
        const title = header.getByRole("heading", { name: "Node overview" });
        await expect(title).toHaveCSS("text-overflow", "ellipsis");
        await expect(title).toHaveCSS("white-space", "nowrap");
        await expect(title).toHaveCSS("overflow", "hidden");
        const bounds = await frame(title);
        const back = header.getByRole("button", { name: "Back to reception" });
        const details = header.getByRole("link", { name: "Full details" });
        for (const action of [
            back,
            details,
            header.getByRole("button", { name: "Copy link" }),
            header.getByRole("button", { name: "Hide" }),
            header.getByRole("button", { name: "Close node overview" }),
        ]) {
            await expect(action).toBeInViewport({ ratio: 1 });
            const box = await frame(action);
            expect(box.height).toBeGreaterThanOrEqual(44);
            expect(box.y + box.height / 2).toBeCloseTo(bounds.y + bounds.height / 2, 0);
        }
        expect(bounds.x + bounds.width).toBeLessThanOrEqual((await frame(details)).x);
        await back.tap();
        await expect(hop).toBeFocused();
    });
});

test.describe("mobile drawer", () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test("starts fullscreen and keeps only its body scrolling; Close and Escape restore the opener", async ({
        page,
    }) => {
        await openStory(page, "mobile-drawer");
        const drawer = page.getByRole("dialog", { name: "Saved notes" });
        const close = drawer.getByRole("button", { name: "Close", exact: true });
        const list = drawer.getByRole("group", { name: "Saved note list" });
        const trigger = page.getByRole("button", { name: "Open saved notes" });
        await expect(drawer).toHaveAttribute("aria-modal", "true");
        await expect(page.locator("main")).toHaveAttribute("inert", "");
        await expect.poll(() => frame(drawer)).toEqual({ x: 0, y: 0, ...page.viewportSize() });
        const chrome = await frame(close);
        await list.press("End");
        await expect.poll(() => list.evaluate((node) => node.scrollTop)).toBeGreaterThan(0);
        expect(await frame(close)).toEqual(chrome);
        expect(await page.evaluate(() => scrollY)).toBe(0);
        await close.tap();
        await expect(drawer).toHaveCount(0);
        await expect(trigger).toBeFocused();
        await trigger.press("Enter");
        await expect(drawer).toBeFocused();
        await page.keyboard.press("Tab");
        await expect(close).toBeFocused();
        await page.keyboard.press("Tab");
        await expect(list).toBeFocused();
        await page.keyboard.press("Tab");
        await expect(close).toBeFocused();
        await page.keyboard.press("Escape");
        await expect(drawer).toHaveCount(0);
        await expect(trigger).toBeFocused();
    });
});
