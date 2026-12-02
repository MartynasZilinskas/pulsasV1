import { expect, test } from "playwright/test";

const story = "/iframe.html?id=channels-channel-browser--directory-and-messages&viewMode=story";

test.beforeEach(async ({ context, baseURL, page }) => {
    await context.route("**/*", (route) => {
        const url = new URL(route.request().url());
        return url.origin === baseURL && !/^\/(graphql|api)(\/|$)/.test(url.pathname)
            ? route.continue()
            : route.abort();
    });
    await page.goto(story);
});

test.describe("Touch channel browser", () => {
    test.use({ viewport: { width: 320, height: 780 }, hasTouch: true, isMobile: true });

    test("Stacks the directory and messages, and wraps long content with larger text", async ({
        page,
    }) => {
        const main = page.getByRole("main");
        const directory = main.getByRole("region", { name: "Directory", exact: true });
        const messages = main.getByRole("region", { name: "Field test messages", exact: true });
        await expect(messages).toBeVisible();
        const [directoryBounds, messagesBounds] = await Promise.all([
            directory.boundingBox(),
            messages.boundingBox(),
        ]);
        expect(directoryBounds!.y + directoryBounds!.height).toBeLessThanOrEqual(
            messagesBounds!.y + 1,
        );

        const message = messages.getByRole("button", { name: /^Inspect message from Jonas/ });
        await message.tap();
        await expect(message).toHaveAttribute("aria-pressed", "true");
        await directory.getByRole("button", { name: /^Browse #off-grid\b/ }).tap();
        const empty = main.getByRole("region", { name: "#off-grid messages", exact: true });
        await expect(empty.getByText("No messages in this channel", { exact: true })).toBeVisible();

        await page.evaluate(() => {
            document.documentElement.style.fontSize = "20px";
        });
        const long = main
            .getByRole("region", { name: "Long message with evidence", exact: true })
            .getByRole("button", {
                name: /^Inspect message from Kaunas \/ portable field station/,
            });
        await long.scrollIntoViewIfNeeded();
        expect(
            await long.evaluate(
                (node) =>
                    node.scrollWidth <= node.clientWidth &&
                    Array.from(node.querySelectorAll("span:not(.ks-visually-hidden)")).every(
                        (part) => part.scrollWidth <= part.clientWidth,
                    ),
            ),
        ).toBe(true);
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(
            true,
        );
        await long.tap();
        await expect(long).toHaveAttribute("aria-expanded", "true");
        await expect(empty.getByRole("status", { name: "Message selection" })).toHaveText(
            "No message selected",
        );
    });
});

test("The channel browser places the panes side by side at desktop width", async ({ page }) => {
    const main = page.getByRole("main");
    const directory = main.getByRole("region", { name: "Directory", exact: true });
    const messages = main.getByRole("region", { name: "Field test messages", exact: true });
    await expect(messages).toBeVisible();
    const [directoryBounds, messagesBounds] = await Promise.all([
        directory.boundingBox(),
        messages.boundingBox(),
    ]);
    expect(directoryBounds!.x + directoryBounds!.width).toBeLessThanOrEqual(messagesBounds!.x + 1);
    expect(directoryBounds!.y).toBeCloseTo(messagesBounds!.y, 0);
});
