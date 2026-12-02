import { expect, test } from "playwright/test";

const story = "/iframe.html?id=packets-searchable-multi-select--packet-filters&viewMode=story";

test.beforeEach(async ({ context, baseURL, page }) => {
    await context.route("**/*", (route) => {
        const url = new URL(route.request().url());
        return url.origin === baseURL && !/^\/(graphql|api)(\/|$)/.test(url.pathname)
            ? route.continue()
            : route.abort();
    });
    await page.goto(story);
    await expect(page.getByRole("heading", { name: "Packet filters" })).toBeVisible();
});

test("packet filters with the initial selection", async ({ page }) => {
    const types = page.getByRole("group", { name: "Packet type options" });
    await expect(types.getByRole("searchbox")).toHaveAttribute("placeholder", "Search…");
    await expect(types.getByText("Search packet type", { exact: true })).not.toBeVisible();
    await expect(types.locator('[data-packet-type="0x04"]')).toBeVisible();
    expect(
        await types
            .locator(".ks-searchable-multi-select-scroll")
            .evaluate(
                (node) =>
                    node.scrollHeight > node.clientHeight &&
                    /^(auto|scroll)$/.test(getComputedStyle(node).overflowY),
            ),
    ).toBe(true);
    await expect(page.getByRole("checkbox", { name: "Advert", exact: true })).toBeChecked();
    await expect(page).toHaveScreenshot("packet-filters-light.png");
});

test.describe("touch packet filters", () => {
    test.use({ viewport: { width: 320, height: 700 }, hasTouch: true, isMobile: true });

    test("Only remains visible after searching and changes only the targeted filter", async ({
        page,
    }) => {
        const scope = page.getByRole("group", { name: "Scope options" });
        const types = page.getByRole("group", { name: "Packet type options" });
        const unscoped = scope.getByRole("checkbox", { name: "No scope" });
        await unscoped.tap();
        const search = types.getByRole("searchbox", { name: "Search packet type" });
        await search.tap();
        await search.fill("Trace");
        const advert = types.getByRole("checkbox", { name: "Advert", exact: true });
        await expect(advert).toHaveCount(0);
        const onlyTrace = types.getByRole("button", { name: "Only Trace", exact: true });
        await expect(onlyTrace).toBeVisible();
        await expect(onlyTrace).toHaveCSS("opacity", "1");
        await onlyTrace.tap();
        await expect(types.getByRole("checkbox", { name: "Trace", exact: true })).toBeChecked();
        await expect(search).toHaveValue("Trace");
        await search.clear();
        await expect(advert).toBeVisible();
        await expect(advert).not.toBeChecked();
        await expect(scope.getByRole("checkbox", { name: "#baltics" })).toBeChecked();
        await expect(unscoped).toBeChecked();
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(
            true,
        );
    });
});
