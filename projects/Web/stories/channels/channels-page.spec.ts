import { expect, test as base } from "playwright/test";

const storyUrl = (story: string) =>
    `/iframe.html?id=channels-channels-page--${story}&viewMode=story`;

const test = base.extend<{ isolated: void }>({
    isolated: [
        async ({ context, baseURL, page }, use) => {
            const unexpected: string[] = [];
            page.on("pageerror", (error) => unexpected.push(error.message));
            await context.routeWebSocket("**/*", (socket) => {
                unexpected.push(socket.url());
                socket.close();
            });
            await context.route("**/*", (route) => {
                const { origin, pathname } = new URL(route.request().url());
                if (origin === baseURL && !/^\/(graphql|api)(\/|$)/.test(pathname))
                    return route.continue();
                unexpected.push(route.request().url());
                return route.abort();
            });
            await use();
            expect(unexpected).toEqual([]);
        },
        { auto: true },
    ],
});

test("desktop keyboard browsing keeps the three panes in flow and loads older history", async ({
    page,
}) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto(storyUrl("directory"));
    const directory = page.getByRole("navigation", { name: "Channel directory" });
    const channel = directory.getByRole("button", { name: /^Browse Public / });
    await expect(page.getByText("Select a channel", { exact: true })).toBeVisible();
    await expect(page.getByText("Recommended scopes:", { exact: false })).toHaveCount(0);
    await channel.press("Enter");
    const thread = page.getByRole("region", { name: "Public", exact: true });
    await expect(channel).toHaveAttribute("aria-current", "true");
    await expect(thread.getByRole("heading")).toBeFocused();
    await expect(thread.getByText("Read only", { exact: true })).toBeVisible();
    const messages = thread.getByRole("list", { name: "Public messages" }).getByRole("listitem");
    await expect(messages).toHaveCount(20);
    await thread.getByLabel("Message timeline").press("Home");
    await expect(messages).toHaveCount(40);
    const latest = messages.last().getByRole("button");
    await latest.press("Enter");
    const evidence = page.getByRole("region", { name: "Packet evidence" });
    await expect(evidence.getByRole("heading", { name: "Packet evidence" })).toBeFocused();
    await expect(evidence.getByRole("article", { name: "Exact packet A4705E" })).toBeVisible();
    await expect(evidence.getByText("Kaunas 1", { exact: true })).toBeVisible();
    const [directoryBox, threadBox, evidenceBox] = await Promise.all(
        [directory, thread, evidence].map((panel) => panel.boundingBox()),
    );
    expect(directoryBox!.x + directoryBox!.width).toBeLessThanOrEqual(threadBox!.x + 1);
    expect(threadBox!.x + threadBox!.width).toBeLessThanOrEqual(evidenceBox!.x + 1);
    await page.keyboard.press("Escape");
    await expect(evidence).toBeHidden();
    await expect(latest).toBeFocused();
    await expect(page).toHaveURL(storyUrl("directory"));
});

test("directory error waits for explicit retry", async ({ page }) => {
    await page.goto(storyUrl("retry-directory"));
    const channel = page.getByRole("button", { name: /^Browse Public / });
    await expect(page.getByRole("alert")).toHaveText(/Channels couldn’t load/);
    await expect(channel).toHaveCount(0);
    await page.getByRole("button", { name: "Retry channels" }).press("Enter");
    await expect(channel).toBeVisible();
    await expect(page.getByRole("alert")).toBeHidden();
});

test("the metadata preview shows scoped and unscoped messages together in Public", async ({
    page,
}) => {
    await page.goto(storyUrl("message-metadata"));
    const thread = page.getByRole("region", { name: "Public", exact: true });
    const header = thread.locator("header");
    const heading = header.getByRole("heading", { name: "Public", exact: true });
    const subtitle = header.getByText("Recommended scopes: #eu, #lt", { exact: true });
    await expect(subtitle).toBeVisible();
    await expect(heading).toHaveAccessibleDescription("Recommended scopes: #eu, #lt");
    for (const scope of ["#eu", "#lt"])
        await expect(subtitle.getByText(scope, { exact: true })).toBeVisible();
    await expect(
        subtitle.locator('a, button, [tabindex], [role="button"], [role="link"]'),
    ).toHaveCount(0);
    const [titleBox, subtitleBox] = await Promise.all([
        heading.boundingBox(),
        subtitle.boundingBox(),
    ]);
    expect(subtitleBox!.y).toBeGreaterThanOrEqual(titleBox!.y + titleBox!.height - 1);
    expect(Math.abs(subtitleBox!.x - titleBox!.x)).toBeLessThanOrEqual(1);
    const messages = thread.getByRole("list", { name: "Public messages" });
    const scoped = messages.getByRole("button", {
        name: /^Inspect message from Unknown sender 4m ago /,
    });
    await expect(scoped.getByText("1 reception", { exact: true })).toBeVisible();
    await expect(scoped.getByText("#baltics", { exact: true })).toBeVisible();
    await expect(scoped).not.toContainText("Scope:");
    await expect(scoped).toHaveAccessibleDescription(/MeshCore scope: #baltics/);
    const unscoped = messages.getByRole("button", { name: /^Inspect message from Jonas 8m ago / });
    await expect(unscoped.getByText("1 reception", { exact: true })).toBeVisible();
    await expect(unscoped.getByText("#baltics", { exact: true })).toHaveCount(0);
    await page.getByRole("button", { name: /^Browse #baltics / }).press("Enter");
    await expect(page.getByRole("heading", { name: "#baltics", exact: true })).toBeVisible();
    await expect(page.getByText("Recommended scopes:", { exact: false })).toHaveCount(0);
});

for (const [width, role] of [
    [960, "dialog"],
    [1440, "region"],
] as const) {
    test(`the packet evidence story opens a ${role} at ${width}px`, async ({ page }) => {
        await page.setViewportSize({ width, height: 900 });
        await page.goto(storyUrl("packet-evidence"));
        const evidence = page.getByRole(role, { name: "Packet evidence" });
        await expect(evidence.getByRole("article", { name: "Exact packet A4705E" })).toBeVisible();
    });
}

for (const width of [320, 390]) {
    test.describe(`Channels at ${width}px`, () => {
        test.use({ viewport: { width, height: 844 }, hasTouch: true, isMobile: true });

        test("touch goes from directory to read-only messages to evidence and back", async ({
            page,
        }) => {
            await page.goto(storyUrl("directory"));
            const directory = page.getByRole("navigation", { name: "Channel directory" });
            const channel = directory.getByRole("button", { name: /^Browse Public / });
            await channel.tap();
            await expect(directory).toBeHidden();
            const thread = page.getByRole("region", { name: "Public", exact: true });
            await expect(thread.getByText("Read only", { exact: true })).toBeVisible();
            await expect(
                thread.getByText("Recommended scopes: #eu, #lt", { exact: true }),
            ).toBeVisible();
            const latest = thread.getByRole("button", {
                name: /^Inspect message from Unknown sender 4m ago /,
            });
            await expect(latest.getByText("#baltics", { exact: true })).toBeVisible();
            await latest.tap();
            const evidence = page.getByRole("dialog", { name: "Packet evidence" });
            await expect(
                evidence.getByRole("article", { name: "Exact packet A4705E" }),
            ).toBeVisible();
            await expect(page.locator(".channels-message-scroll")).toBeVisible();
            expect(
                await page.evaluate(
                    () =>
                        document.documentElement.scrollWidth <= innerWidth &&
                        document.documentElement.scrollHeight <= innerHeight,
                ),
            ).toBe(true);
            await evidence.getByRole("button", { name: "Close packet evidence" }).tap();
            await expect(evidence).toBeHidden();
            await expect(thread).toBeVisible();
            await expect(latest).toBeFocused();
            await thread.getByRole("button", { name: "Back to channels" }).tap();
            await expect(channel).toBeFocused();
            await expect(thread).toBeHidden();
        });
    });
}
