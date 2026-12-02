import { expect, test as base } from "playwright/test";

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

test("desktop filters compose with code search and details open in the workspace", async ({
    page,
}) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto("/iframe.html?id=packets-packets-page--workspace&viewMode=story");
    const main = page.getByRole("main");
    await expect(main.getByRole("heading", { name: "Packets", exact: true })).toBeVisible();
    const filters = main.getByRole("region", { name: "Packet filters" });
    const table = main.getByRole("table", { name: "Packet receptions" });
    await expect(
        main.getByRole("figure", { name: /^All sample receptions over time/ }),
    ).toBeVisible();

    await main.getByRole("searchbox", { name: "Search by packet code" }).fill("a41000");
    await filters.getByRole("checkbox", { name: "Text", exact: true }).press("Space");
    await expect(main.getByText("No receptions match the current filters.")).toBeVisible();
    await filters.getByRole("button", { name: "Only Advert", exact: true }).press("Enter");
    await expect(filters.getByRole("checkbox", { name: "Text", exact: true })).not.toBeChecked();
    const receptions = table.getByRole("row", { name: /\bA41000\b/ });
    await expect(receptions).toHaveCount(2);

    const row = receptions.first();
    await row.press("Enter");
    const details = main.getByRole("region", { name: "Reception details" });
    await expect(details.getByText("A41000", { exact: true })).toBeVisible();
    await expect(row).toHaveAttribute("aria-current", "true");
    const [railBox, tableBox, detailsBox] = await Promise.all(
        [filters, table, details].map((panel) => panel.boundingBox()),
    );
    expect(railBox!.x + railBox!.width).toBeLessThanOrEqual(tableBox!.x + 1);
    expect(tableBox!.x + tableBox!.width).toBeLessThanOrEqual(detailsBox!.x + 1);
    await details.getByRole("button", { name: "Close reception details" }).press("Enter");
    await expect(details).toBeHidden();
    await expect(row).toBeFocused();
    await expect(page.getByRole("navigation", { name: "Main navigation" })).toHaveCount(0);
});

for (const width of [320, 390]) {
    test.describe(`Packets at ${width}px`, () => {
        test.use({ viewport: { width, height: 844 }, hasTouch: true, isMobile: true });

        test("filters and details use touch drawers without scrolling the canvas", async ({
            page,
        }) => {
            await page.goto(
                "/iframe.html?id=packets-packets-page--workspace&viewMode=story&globals=theme:dark",
            );
            await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
            const main = page.getByRole("main");
            const search = main.getByRole("searchbox", { name: "Search by packet code" });
            await search.fill("a41000");
            await main.getByRole("button", { name: "Show filters" }).tap();
            const filters = page.getByRole("dialog", { name: "Packet filters" });
            await filters.getByRole("checkbox", { name: "Text", exact: true }).tap();
            await filters.getByRole("button", { name: "Only Advert", exact: true }).tap();
            await expect(
                filters.getByRole("checkbox", { name: "Text", exact: true }),
            ).not.toBeChecked();
            await filters.getByRole("button", { name: "Close filters" }).tap();
            await expect(filters).toBeHidden();
            const receptions = main.getByRole("button", {
                name: /^View reception details for A41000,/,
            });
            await expect(receptions).toHaveCount(2);
            const card = receptions.first();
            await card.tap();
            const details = page.getByRole("dialog", { name: "Reception details" });
            await expect(details.getByText("A41000", { exact: true })).toBeVisible();
            await expect(details).toHaveAttribute("aria-modal", "true");
            expect((await details.boundingBox())?.width).toBeCloseTo(width, 0);
            await details.getByRole("button", { name: "Close reception details" }).tap();
            await expect(details).toBeHidden();
            await expect(card).toBeFocused();
            expect(
                await page.evaluate(
                    () =>
                        document.documentElement.scrollWidth <= innerWidth &&
                        document.documentElement.scrollHeight <= innerHeight,
                ),
            ).toBe(true);
        });
    });
}
