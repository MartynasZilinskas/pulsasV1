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
