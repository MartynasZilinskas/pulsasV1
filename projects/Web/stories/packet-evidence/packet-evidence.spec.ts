import { expect, test } from "playwright/test";
import { indicators } from "./path-fixtures";

const story = (id: string) => `/iframe.html?id=${id}&viewMode=story`;

test.beforeEach(async ({ context, baseURL }) => {
    await context.route("**/*", (route) => {
        const url = new URL(route.request().url());
        return url.origin === baseURL && !/^\/(graphql|api)(\/|$)/.test(url.pathname)
            ? route.continue()
            : route.abort();
    });
});

test("Storybook Controls apply all seven indicators to the dense paths without adding a canvas control", async ({
    page,
}) => {
    await page.goto("/?path=/story/packet-evidence-path-chains--dense-paths");
    await page.getByRole("tab", { name: /^Controls/ }).click();
    const picker = page.getByRole("combobox", { name: "indicator", exact: true });
    await expect(picker).toHaveValue("Extra count · horizontal (default)");

    const canvas = page.frameLocator("#storybook-preview-iframe").getByRole("main");
    const hops = canvas.getByRole("button", { name: /^Inspect hop / });
    await expect(canvas).toBeVisible();
    await expect(canvas.getByRole("combobox")).toHaveCount(0);
    await expect(hops).toHaveCount(115);
    for (const { value, label } of indicators) {
        await picker.selectOption({ label });
        await expect
            .poll(() =>
                hops.evaluateAll((nodes) =>
                    nodes.map((node) => node.getAttribute("data-indicator")),
                ),
            )
            .toEqual(Array(115).fill(value));
    }
});

test.describe("Touch packet evidence", () => {
    test.use({ viewport: { width: 320, height: 700 }, hasTouch: true, isMobile: true });

    test("Tapping packet and scoped route badges shows their explanations", async ({ page }) => {
        await page.goto(story("packet-evidence-badges--compact-labels"));
        const main = page.getByRole("main");
        const types = main
            .getByRole("region", { name: "Icon + text", exact: true })
            .getByRole("list");
        const anon = types.getByRole("button", { name: "Anon req", exact: true });
        await anon.tap();
        await expect(types.getByRole("tooltip")).toHaveText("ANON_REQ · Anonymous request (0x07)");

        const routes = main.getByRole("region", { name: "Route", exact: true });
        await routes.getByRole("button", { name: "T·Flood #baltics", exact: true }).tap();
        await expect(routes.getByRole("tooltip")).toHaveText(
            "Transport flood · Spreads through the mesh. Scope: #baltics",
        );
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(
            true,
        );
    });

    test("Candidate inspection stays in the viewport and supports a real tap", async ({ page }) => {
        await page.goto(story("packet-evidence-path-chains--candidate-inspection"));
        const main = page.getByRole("main");
        const hop = main
            .getByRole("list", { name: "Short path", exact: true })
            .getByRole("button", { name: /^Inspect hop 2: B4\b/ });
        const dialog = main.getByRole("dialog", { name: "Hop 2 · B4", exact: true });
        const status = main.getByRole("status", { name: "Packet path selection", exact: true });
        await hop.tap();
        await expect(dialog).toBeVisible();
        const bounds = await dialog.boundingBox();
        expect(bounds!.x).toBeGreaterThanOrEqual(0);
        expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(320);
        const close = dialog.getByRole("button", { name: "Close", exact: true });
        const closeBounds = await close.boundingBox();
        expect(closeBounds!.width).toBeGreaterThanOrEqual(44);
        expect(closeBounds!.height).toBeGreaterThanOrEqual(44);
        await close.tap();
        await expect(dialog).toBeHidden();
        await expect(status).toBeEmpty();
        await hop.tap();
        await dialog.getByRole("button", { name: /^Select North relay\b/ }).tap();
        await expect(dialog).toBeHidden();
        await expect(status).toHaveText("Selected North relay for hop 2 (B4).");
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(
            true,
        );
    });
});

test.describe("Long evidence at a narrow viewport", () => {
    test.use({ viewport: { width: 320, height: 400 } });

    test("The candidate list scrolls without moving the heading, close button, or page", async ({
        page,
    }) => {
        await page.goto(story("packet-evidence-path-chains--indicator-comparison"));
        const main = page.getByRole("main");
        const list = main.getByRole("list", { name: "Edge dots", exact: true });
        const hop = list.getByRole("button", { name: /^Inspect hop 5: AE,/ });
        await hop.press("Enter");
        const popup = main.getByRole("dialog", { name: "Hop 5 · AE", exact: true });
        const title = popup.getByRole("heading", { name: "Hop 5 · AE", exact: true });
        const close = popup.getByRole("button", { name: "Close", exact: true });
        const candidates = popup.getByRole("list");
        await expect(candidates.getByRole("listitem")).toHaveCount(7);
        const [titleBefore, closeBefore, listBefore] = await Promise.all([
            title.boundingBox(),
            close.boundingBox(),
            candidates.boundingBox(),
        ]);
        expect(closeBefore!.x).toBeGreaterThanOrEqual(titleBefore!.x + titleBefore!.width - 1);
        expect(closeBefore!.y).toBeLessThan(listBefore!.y);
        expect(closeBefore!.width).toBeGreaterThanOrEqual(44);
        expect(closeBefore!.height).toBeGreaterThanOrEqual(44);
        expect(await candidates.evaluate((node) => node.scrollHeight > node.clientHeight)).toBe(
            true,
        );

        const pageScroll = await page.evaluate(() => window.scrollY);
        await page.mouse.move(
            listBefore!.x + listBefore!.width / 2,
            listBefore!.y + listBefore!.height / 2,
        );
        await page.mouse.wheel(0, 160);
        await expect.poll(() => candidates.evaluate((node) => node.scrollTop)).toBeGreaterThan(0);
        expect(await page.evaluate(() => window.scrollY)).toBe(pageScroll);
        const last = candidates.getByRole("button", { name: /^Select Candidate 7\b/ });
        await last.focus();
        await expect(last).toBeFocused();
        expect(await popup.evaluate((node) => node.scrollTop)).toBe(0);
        expect(await title.boundingBox()).toEqual(titleBefore);
        expect(await close.boundingBox()).toEqual(closeBefore);
        await close.click();
        await expect(popup).toBeHidden();
        await expect(hop).toBeFocused();
    });
});
