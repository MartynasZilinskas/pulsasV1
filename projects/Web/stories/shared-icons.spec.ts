import { expect, test } from "playwright/test";

function storyUrl(story: string, theme = "light") {
    return `/iframe.html?id=shared-icons-and-live-status--${story}&viewMode=story&globals=theme:${theme}`;
}

test("Storybook Controls pause and resume the live badge without a canvas toggle", async ({
    page,
}) => {
    await page.goto(
        "/?path=/story/shared-icons-and-live-status--updating-status&addonPanel=addon-controls",
    );
    const canvas = page.frameLocator("#storybook-preview-iframe");
    const badges = canvas.locator(".ks-live-status-badge");
    await expect(badges).toHaveCount(4);
    await expect(canvas.getByRole("button")).toHaveCount(0);
    await expect(
        page.locator('a[href*="/story/shared-icons-and-live-status--status-interaction"]'),
    ).toHaveCount(0);
    await expect(
        page.locator('a[href*="/story/shared-icons-and-live-status--pause-updates-with-agent"]'),
    ).toHaveCount(0);
    await page.getByRole("tab", { name: /^Controls/ }).click();
    const pause = page
        .getByRole("tabpanel", { name: /^Controls/ })
        .getByRole("switch", { name: "paused" });
    await pause.press("Space");
    await expect(canvas.locator(".ks-live-status-badge[data-paused]")).toHaveCount(4);
    await pause.press("Space");
    await expect(canvas.locator(".ks-live-status-badge[data-paused]")).toHaveCount(0);
});

const specimens = [
    { id: "channel-kinds", heading: "Channel kind icons", surfaces: 8, captureHeight: 470 },
    { id: "mesh-mark", heading: "Mesh icon", surfaces: 2, captureHeight: 330 },
    { id: "fixed-status", heading: "Live status badge", surfaces: 2, captureHeight: 185 },
] as const;

for (const { id, heading, surfaces, captureHeight } of specimens) {
    for (const theme of ["light", "dark"]) {
        test(`${heading} artwork on ${theme}`, async ({ page }) => {
            await page.setViewportSize({ width: 960, height: captureHeight });
            await page.goto(storyUrl(id, theme));
            await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
            await expect(page.getByRole("heading", { name: heading, level: 1 })).toBeVisible();
            await expect(page.getByRole("figure")).toHaveCount(surfaces);
            if (id === "fixed-status")
                await expect(page.getByRole("timer", { name: "for 12 minutes" })).toHaveCount(2);
            await expect(page).toHaveScreenshot(`shared-icons-${id}-${theme}.png`, {
                fullPage: true,
            });
        });
    }
}

for (const hasTouch of [false, true]) {
    test.describe(`${hasTouch ? "touch" : "fine pointer"} shared artwork at 320px`, () => {
        test.use({ viewport: { width: 320, height: 844 }, isMobile: hasTouch, hasTouch });

        test("explicit light and dark samples retain their colors when outer appearance changes", async ({
            page,
        }) => {
            for (const { id, heading, surfaces } of specimens) {
                await page.goto(storyUrl(id));
                await expect(page.getByRole("heading", { name: heading, level: 1 })).toBeVisible();
                const root = page.locator("html");
                const figures = page.getByRole("figure");
                await expect(root).toHaveCSS("color-scheme", "light");
                await expect(figures).toHaveCount(surfaces);

                const sampleColors = () =>
                    figures.evaluateAll((nodes) =>
                        nodes.map((node) => {
                            const style = getComputedStyle(node);
                            return {
                                theme: style.colorScheme,
                                background: style.backgroundColor,
                                artwork: [...node.querySelectorAll("[data-tone], svg")].map(
                                    (part) => {
                                        const ink = getComputedStyle(part);
                                        return {
                                            color: ink.color,
                                            background: ink.backgroundColor,
                                            stroke: ink.stroke,
                                        };
                                    },
                                ),
                            };
                        }),
                    );
                const fitsViewport = () =>
                    figures.evaluateAll(
                        (nodes) =>
                            nodes.every((node) => {
                                const { left, right } = node.getBoundingClientRect();
                                return (
                                    left >= 0 &&
                                    right <= innerWidth &&
                                    node.scrollWidth <= node.clientWidth + 1
                                );
                            }) &&
                            document.documentElement.scrollWidth <=
                                document.documentElement.clientWidth,
                    );

                const before = await sampleColors();
                expect(before.map(({ theme }) => theme)).toEqual(
                    Array.from({ length: surfaces / 2 }, () => ["light", "dark"]).flat(),
                );
                expect(before[0].background).not.toBe(before[1].background);
                expect(before[0].artwork).not.toEqual(before[1].artwork);
                expect(await fitsViewport()).toBe(true);

                const outerLight = await root.evaluate(
                    (node) => getComputedStyle(node).backgroundColor,
                );
                await root.evaluate((node) => {
                    node.dataset.theme = "dark";
                });
                await expect(root).toHaveCSS("color-scheme", "dark");
                await expect(root).not.toHaveCSS("background-color", outerLight);
                expect(await sampleColors()).toEqual(before);
                expect(await fitsViewport()).toBe(true);
            }
        });
    });
}

test("stale time uses the largest whole unit and remains frozen until updates resume", async ({
    page,
}) => {
    const start = new Date("2026-11-21T12:00:00Z");
    await page.clock.install({ time: new Date(start.getTime() - 60_000) });
    await page.clock.pauseAt(start);
    await page.goto(storyUrl("status-interaction"));
    await expect(page.getByText("Live", { exact: true })).toHaveCount(2);
    await expect(page.getByRole("figure").first()).toMatchAriaSnapshot("- text: Stale");
    let elapsed = 0;
    for (const [seconds, label, name] of [
        [0, "0s", "for 0 seconds"],
        [1, "1s", "for 1 second"],
        [59, "59s", "for 59 seconds"],
        [60, "1m", "for 1 minute"],
        [119, "1m", "for 1 minute"],
        [3599, "59m", "for 59 minutes"],
        [3600, "1h", "for 1 hour"],
        [86399, "23h", "for 23 hours"],
        [86400, "1d", "for 1 day"],
        [172800, "2d", "for 2 days"],
    ] as const) {
        if (seconds > elapsed) await page.clock.fastForward((seconds - elapsed) * 1000);
        elapsed = seconds;
        const timers = page.getByRole("timer", { name });
        await expect(timers).toHaveText([label, label]);
        for (const timer of await timers.all())
            await expect(timer).toHaveAttribute("aria-live", "off");
    }

    await page.getByRole("button", { name: "Pause badge updates" }).press("Space");
    const resume = page.getByRole("button", { name: "Resume badge updates" });
    await expect(resume).toBeFocused();
    await expect(page.getByRole("status")).toHaveText("Badge updates paused.");
    await page.clock.fastForward(86_400_000);
    await expect(page.getByRole("timer")).toHaveText(["2d", "2d"]);
    await resume.press("Enter");
    await expect(page.getByRole("timer", { name: "for 3 days" })).toHaveText(["3d", "3d"]);
    await expect(page.getByRole("status")).toHaveText("Badge updates resumed.");
});

test("only Live pulses in standard motion, and loading the badge at 320px does not overflow", async ({
    page,
}) => {
    await page.setViewportSize({ width: 320, height: 780 });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.goto(storyUrl("status-interaction"));
    const live = page.locator('.ks-live-status-badge[data-state="live"]');
    const stale = page.locator('.ks-live-status-badge[data-state="stale"]');
    await expect(live).toHaveCount(2);
    const animations = (badges: typeof live) =>
        badges.evaluateAll((nodes) =>
            nodes.flatMap((node) =>
                node
                    .getAnimations({ subtree: true })
                    .map((animation) => animation.effect?.getTiming().iterations),
            ),
        );
    expect(await animations(live)).toEqual([]);
    await page.emulateMedia({ reducedMotion: "no-preference" });
    expect(await animations(live)).toEqual([Infinity, Infinity]);
    expect(await animations(stale)).toEqual([]);
    await page.getByRole("button", { name: "Pause badge updates" }).click();
    await expect(page.getByRole("button", { name: "Resume badge updates" })).toBeVisible();
    await expect
        .poll(() =>
            live.evaluateAll((nodes) =>
                nodes.flatMap((node) =>
                    node.getAnimations({ subtree: true }).map((animation) => animation.playState),
                ),
            ),
        )
        .toEqual(["paused", "paused"]);
    expect(
        await page.evaluate(
            () => document.documentElement.scrollWidth <= document.documentElement.clientWidth,
        ),
    ).toBe(true);
});
