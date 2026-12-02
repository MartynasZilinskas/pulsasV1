import { expect, test, type Page } from "playwright/test";

test.beforeEach(async ({ context, baseURL }) => {
    await context.routeWebSocket("**/*", (socket) => {
        socket.close();
        throw new Error(`Unexpected Storybook WebSocket: ${socket.url()}`);
    });
    await context.route("**/*", async (route) => {
        const url = new URL(route.request().url());
        if (url.origin === baseURL && !/^\/(api|graphql)(\/|$)/.test(url.pathname))
            return route.continue();
        await route.abort();
        throw new Error(`Unexpected Storybook request: ${url.origin}${url.pathname}`);
    });
});

test.afterEach(async ({ page }) => {
    expect(await page.pageErrors()).toEqual([]);
});

test("public loading and empty examples have no fixture controls", async ({ page }) => {
    for (const [story, heading, progressLabel] of [
        ["ready", "Loading & failures"],
        ["immediate-loading", "Loading & failures", "Loading example summary"],
        ["delayed-loading", "Loading & failures", "Loading example summary"],
        ["first-load", "First load", "Loading example receptions"],
        ["empty-result", "Empty result"],
    ]) {
        await page.goto(`/iframe.html?id=shared-generic-states--${story}&viewMode=story`);
        await expect(page.getByRole("heading", { name: heading, level: 1 })).toBeVisible();
        await expect(page.getByRole("button")).toHaveCount(0);
        if (progressLabel)
            await expect(page.getByRole("progressbar", { name: progressLabel })).toBeVisible();
    }
});

test("Storybook sidebar shows named examples, not transition fixtures", async ({ page }) => {
    await page.goto("/?path=/story/shared-generic-states--ready");
    await expect(page.getByRole("link", { name: "Immediate Loading", exact: true })).toBeVisible();
    for (const story of ["retry-with-agent", "state-transitions", "first-load-recovery"]) {
        await expect(page.locator(`a[href*="/story/shared-generic-states--${story}"]`)).toHaveCount(
            0,
        );
    }
});

test("public failure examples preserve retry and keyboard focus recovery", async ({ page }) => {
    for (const [story, scope, group] of [
        ["section-failure", "section", "Loading example summary"],
        ["page-content-failure", "page", "Example page content"],
    ]) {
        await page.goto(`/iframe.html?id=shared-generic-states--${story}&viewMode=story`);
        const retry = page.getByRole("button", { name: `Retry example ${scope}` });
        await expect(page.getByRole("alert")).toBeVisible();
        await expect(page.getByRole("button")).toHaveCount(1);
        await page.keyboard.press("Tab");
        await expect(retry).toBeFocused();
        await expect(retry).toBeInViewport();
        await page.keyboard.press("Enter");
        await expect(page.getByRole("group", { name: group })).toBeFocused();
        await expect(page.getByRole("heading", { name: "Example reception" })).toBeVisible();
        await expect(page.getByRole("alert")).toHaveCount(0);
    }
});

async function openTransitions(page: Page, theme = "light") {
    await page.goto(
        `/iframe.html?id=shared-generic-states--state-transitions&viewMode=story&globals=theme:${theme}`,
    );
    await expect(page.getByRole("button", { name: "Refresh example summary" })).toBeVisible();
    await page.clock.install({ time: new Date("2026-11-21T11:59:00Z") });
    await page.clock.pauseAt(new Date("2026-11-21T12:00:00Z"));
}

function geometry(page: Page) {
    return page
        .locator(
            ".generic-state-workspace, .generic-state-page, .generic-state-section, [data-state-neighbour]",
        )
        .evaluateAll((nodes) =>
            nodes.map((node) => {
                const { x, y, width, height } = node.getBoundingClientRect();
                return { x, y: y + window.scrollY, width, height };
            }),
        );
}

// Synthetic fixture clicks avoid Playwright waiting for animation frames on a paused clock.
function press(page: Page, name: string) {
    return page
        .getByRole("button", { name, exact: true })
        .evaluate((node: HTMLButtonElement) => node.click());
}

test("loading and both error scopes keep content geometry, hide stale controls, and recover focus", async ({
    page,
}) => {
    await openTransitions(page);
    const before = await geometry(page);
    const refresh = page.getByRole("button", { name: "Refresh example summary" });
    const status = page.getByRole("status");
    const progress = page.getByRole("progressbar", { name: "Loading example summary" });
    const section = page.getByRole("group", { name: "Loading example summary" });
    const context = page.getByText("Adjacent context stays available during a section failure.");
    const retained = section.locator(".ui-state-content");

    await press(page, "Load · 300ms delay");
    await expect(retained).toHaveAttribute("aria-busy", "true");
    await expect(retained).toHaveAttribute("inert", "");
    await expect(retained).toHaveAttribute("aria-hidden", "true");
    await expect(progress).toHaveCount(0);
    await expect(refresh).toHaveCount(0);
    await expect(status).toHaveText("");
    expect(await geometry(page)).toEqual(before);
    await page.clock.runFor(299);
    await expect(progress).toHaveCount(0);
    await page.clock.runFor(1);
    await expect(progress).toBeVisible();
    await expect(status).toHaveText("Loading example summary");
    expect(await geometry(page)).toEqual(before);

    await press(page, "Show section error");
    await expect(page.getByRole("alert")).toHaveText(/Summary couldn’t load/);
    await expect(context).toBeVisible();
    expect(await geometry(page)).toEqual(before);
    await page.getByRole("button", { name: "Retry example section" }).press("Enter");
    await expect(section).toBeFocused();
    await expect(progress).toHaveCount(0);
    await page.clock.runFor(300);
    await expect(progress).toBeVisible();
    await page.clock.runFor(600);
    await expect(progress).toHaveCount(0);
    await expect(refresh).toBeVisible();
    expect(await geometry(page)).toEqual(before);

    await press(page, "Show page failure");
    await expect(page.getByRole("alert")).toHaveText(/Example page couldn’t load/);
    await expect(page.getByText("Example page header · stays in place")).toBeVisible();
    await expect(page.getByText("Example page footer · stays in place")).toBeVisible();
    await expect(context).toHaveCount(1);
    await expect(context).toBeHidden();
    expect(await geometry(page)).toEqual(before);
    await page.getByRole("button", { name: "Retry example page" }).press("Space");
    await expect(page.getByRole("group", { name: "Example page content" })).toBeFocused();
    await expect(refresh).toBeVisible();
    expect(await geometry(page)).toEqual(before);
});

test("quick completion cancels the delay, and fresh cycles and override changes reset it", async ({
    page,
}) => {
    await openTransitions(page);
    const before = await geometry(page);
    const progress = page.getByRole("progressbar", { name: "Loading example summary" });
    const status = page.getByRole("status");
    const section = page.locator(".generic-state-section");

    await press(page, "Quick load · 100ms");
    await expect(section).toHaveAttribute("data-state", "loading");
    await page.clock.runFor(99);
    await expect(progress).toHaveCount(0);
    await page.clock.runFor(1);
    await expect(status).toHaveCount(0);
    await page.clock.runFor(400);
    await expect(progress).toHaveCount(0);
    await press(page, "Load · 300ms delay");
    await expect(section).toHaveAttribute("data-state", "loading");
    await page.clock.runFor(300);
    await expect(progress).toBeVisible();
    await press(page, "Restore content");
    await expect(section).toHaveAttribute("data-state", "ready");
    await press(page, "Load · 300ms delay");
    await expect(section).toHaveAttribute("data-state", "loading");
    await page.clock.runFor(299);
    await expect(progress).toHaveCount(0);
    await press(page, "Load · 700ms delay");
    await page.clock.runFor(699);
    await expect(progress).toHaveCount(0);
    await page.clock.runFor(1);
    await expect(progress).toBeVisible();
    await press(page, "Load · 300ms delay");
    await expect(progress).toHaveCount(0);
    await press(page, "Load immediately");
    await expect(progress).toBeVisible();
    expect(await geometry(page)).toEqual(before);
    await press(page, "Restore content");
    await expect(section).toHaveAttribute("data-state", "ready");
    await page.clock.runFor(1000);
    await expect(status).toHaveCount(0);
});

for (const theme of ["light", "dark"]) {
    test(`320px at 200% text size preserves geometry, retry access, contrast, and reduced motion in ${theme}`, async ({
        page,
    }) => {
        await page.setViewportSize({ width: 320, height: 780 });
        await page.emulateMedia({ reducedMotion: "reduce" });
        await openTransitions(page, theme);
        await page.evaluate(() => {
            document.documentElement.style.fontSize = "200%";
        });
        const before = await geometry(page);
        const story = page.getByRole("main");
        const section = page.locator(".generic-state-section");
        const content = page.locator(".generic-state-page");
        for (const [name, sectionState, pageState] of [
            ["Load immediately", "loading", "ready"],
            ["Show section error", "error", "ready"],
            ["Show page failure", "ready", "error"],
            ["Restore content", "ready", "ready"],
        ]) {
            await press(page, name);
            await expect(section).toHaveAttribute("data-state", sectionState);
            await expect(content).toHaveAttribute("data-state", pageState);
            expect(await geometry(page)).toEqual(before);
            expect(
                await story.evaluate(
                    (node) =>
                        node.getBoundingClientRect().right <= innerWidth &&
                        node.scrollWidth <= node.clientWidth + 1,
                ),
            ).toBe(true);
            expect(
                await page
                    .locator(".ui-state")
                    .evaluateAll((nodes) =>
                        nodes.every((node) => node.scrollWidth <= node.clientWidth + 1),
                    ),
            ).toBe(true);
        }
        await press(page, "Load immediately");
        const indicator = page.locator(".ui-state-indicator");
        await expect(indicator).toBeVisible();
        expect(await indicator.evaluate((node) => node.getAnimations().length)).toBe(0);
        await page.emulateMedia({ reducedMotion: "no-preference" });
        expect(await indicator.evaluate((node) => node.getAnimations().length)).toBe(1);

        await press(page, "Show page failure");
        const retry = page.getByRole("button", { name: "Retry example page" });
        const contrast = await retry.evaluate((node) => {
            const luminance = (color: string) => {
                const channels = color
                    .match(/[\d.]+/g)
                    ?.slice(0, 3)
                    .map((value) => {
                        const channel = Number(value) / 255;
                        return channel <= 0.04045
                            ? channel / 12.92
                            : ((channel + 0.055) / 1.055) ** 2.4;
                    });
                if (!channels || channels.length !== 3)
                    throw new Error(`Expected a computed RGB color, got ${color}`);
                return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722;
            };
            const style = getComputedStyle(node);
            const background = luminance(style.backgroundColor);
            const ratio = (color: string) => {
                const other = luminance(color);
                return (Math.max(background, other) + 0.05) / (Math.min(background, other) + 0.05);
            };
            return {
                text: ratio(style.color),
                border: ratio(style.borderTopColor),
                scheme: style.colorScheme,
            };
        });
        expect(contrast.scheme).toBe(theme);
        expect(contrast.text).toBeGreaterThanOrEqual(4.5);
        expect(contrast.border).toBeGreaterThanOrEqual(3);
        await retry.focus();
        await expect(retry).toBeFocused();
        await expect(retry).toHaveCSS("outline-style", "solid");
        await page.keyboard.press("Enter");
        await expect(content).toBeFocused();
        expect(await geometry(page)).toEqual(before);
    });
}
