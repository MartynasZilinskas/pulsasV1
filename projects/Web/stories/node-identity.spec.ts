import { expect, test } from "playwright/test";

const explorerId = "nodes-node-identity--explorer";
const story = "/iframe.html?id=nodes-node-identity--identity-interaction&viewMode=story";
const gallery = "/iframe.html?id=nodes-node-identity--roles-and-modifiers&viewMode=story";
const clientPaths = [
    "M11 3h10v8h-3l-4 2v-2h-3l0 -8",
    "M15 16v4a1 1 0 0 1 -1 1h-8a1 1 0 0 1 -1 -1v-14a1 1 0 0 1 1 -1h2",
    "M10 18v.01",
];

test("Storybook Controls change the role and modifiers without putting controls in the canvas", async ({
    page,
}) => {
    await page.goto(`/?path=/story/${explorerId}&addonPanel=addon-controls`);
    const canvas = page.frameLocator("#storybook-preview-iframe");
    const status = canvas.getByRole("status", { name: "Node identity preview" });
    await expect(status).toHaveText("Preview: Room server · Observer");
    await expect(canvas.getByRole("combobox")).toHaveCount(0);
    await expect(canvas.getByRole("checkbox")).toHaveCount(0);
    await expect(
        page.locator('a[href*="/story/nodes-node-identity--identity-interaction"]'),
    ).toHaveCount(0);
    await expect(
        page.locator('a[href*="/story/nodes-node-identity--agent-interaction"]'),
    ).toHaveCount(0);

    await page.getByRole("tab", { name: /^Controls/ }).click();
    const controls = page.getByRole("tabpanel", { name: /^Controls/ });
    const role = controls.getByRole("combobox", { name: "role", exact: true });
    await role.selectOption({ label: "Client" });
    await controls.getByRole("switch", { name: "observer", exact: true }).press("Space");
    await controls.getByRole("switch", { name: "warning", exact: true }).press("Space");
    await expect(status).toHaveText("Preview: Client · Warning: example node needs attention");
    const contact = canvas.getByRole("figure", { name: "Contact row" });
    await expect(contact.getByText("Client · Warning", { exact: true })).toBeVisible();

    await role.selectOption({ label: "Choose option..." });
    await expect(status).toHaveText("Preview: Room server · Warning: example node needs attention");
    await expect(contact.getByText("Room server · Warning", { exact: true })).toBeVisible();
});

test("selecting or dismissing a role restores focus; Space changes both modifiers", async ({
    page,
}) => {
    await page.goto(story);
    const role = page.getByRole("combobox", { name: "Advertised role" });
    const observer = page.getByRole("checkbox", { name: "Observer", exact: true });
    const warning = page.getByRole("checkbox", { name: "Warning", exact: true });
    const status = page.getByRole("status", { name: "Node identity preview" });
    const listbox = page.getByRole("listbox");

    await expect(status).toHaveText("Preview: Room server · Observer");
    await page.keyboard.press("Tab");
    await expect(role).toBeFocused();
    await expect(role).toHaveCSS("outline-style", "solid");
    await page.keyboard.press("ArrowDown");
    await expect(listbox).toBeVisible();
    await expect(page.getByRole("option", { name: "Room server" })).toBeFocused();
    await page.keyboard.press("Home");
    await page.keyboard.press("ArrowDown");
    await page.keyboard.press("Enter");
    await expect(listbox).toBeHidden();
    await expect(role).toBeFocused();
    await expect(status).toHaveText("Preview: Repeater · Observer");

    await page.keyboard.press("Enter");
    await expect(page.getByRole("option", { name: "Repeater" })).toBeFocused();
    const client = page.getByRole("option", { name: "Client", exact: true });
    expect(
        await client
            .locator("svg")
            .first()
            .locator("path")
            .evaluateAll((paths) => paths.map((path) => path.getAttribute("d"))),
    ).toEqual(clientPaths);
    await page.keyboard.press("End");
    await expect(page.getByRole("option", { name: "Unknown" })).toBeFocused();
    await page.keyboard.press("Escape");
    await expect(listbox).toBeHidden();
    await expect(role).toBeFocused();
    await expect(status).toHaveText("Preview: Repeater · Observer");

    await page.keyboard.press("Tab");
    await expect(observer).toBeFocused();
    await page.keyboard.press("Space");
    await expect(observer).not.toBeChecked();
    await page.keyboard.press("Tab");
    await expect(warning).toBeFocused();
    await page.keyboard.press("Space");
    await expect(warning).toBeChecked();
    await expect(status).toHaveText("Preview: Repeater · Warning: example node needs attention");
});

test("the role gallery preserves exact names, decorative glyphs, and both modifier marks", async ({
    page,
}) => {
    await page.goto(gallery);
    for (const name of ["Room server", "Repeater", "Client", "Sensor", "Unknown"]) {
        const variants = page.getByRole("region", { name, exact: true }).getByRole("listitem");
        await expect(variants).toHaveCount(4);
        for (const [index, suffix, marks] of [
            [0, "", 0],
            [1, " · Observer", 1],
            [2, " · Warning", 1],
            [3, " · Observer · Warning", 2],
        ] as const) {
            const variant = variants.nth(index);
            const avatar = variant.locator(".ks-avatar");
            const badge = variant.locator(".ks-role-badge");
            await expect(avatar).toHaveAttribute("aria-hidden", "true");
            await expect(avatar.locator(".ks-avatar-mark")).toHaveCount(marks);
            await expect(badge).toHaveText(`${name}${suffix}`);
            await expect(badge).toMatchAriaSnapshot(`- text: ${name}${suffix}`);
            await expect(variant.locator('svg:not([aria-hidden="true"])')).toHaveCount(0);
        }
    }
    const client = page
        .getByRole("region", { name: "Client", exact: true })
        .getByRole("listitem")
        .first();
    expect(
        await client
            .locator("svg")
            .evaluateAll((icons) =>
                icons.map((icon) =>
                    Array.from(icon.querySelectorAll("path"), (path) => path.getAttribute("d")),
                ),
            ),
    ).toEqual([clientPaths, clientPaths]);
});

for (const theme of ["light", "dark"]) {
    test(`node role and modifier artwork on ${theme}`, async ({ page }) => {
        await page.goto(`${gallery}&globals=theme:${theme}`);
        await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
        await expect(page.getByRole("listitem")).toHaveCount(20);
        await expect(page).toHaveScreenshot(`node-identity-roles-${theme}.png`, { fullPage: true });
    });
}

test.describe("touch node identity", () => {
    test.use({ viewport: { width: 320, height: 780 }, isMobile: true, hasTouch: true });

    test("sets both modifiers in contact and marker contexts without overflow", async ({
        page,
    }) => {
        await page.goto(story);
        await page.getByRole("combobox", { name: "Advertised role" }).tap();
        await page.getByRole("option", { name: "Sensor" }).tap();
        const warning = page.getByRole("checkbox", { name: "Warning", exact: true });
        await warning.tap();
        const status = page.getByRole("status", { name: "Node identity preview" });
        await expect(status).toHaveText(
            "Preview: Sensor · Observer · Warning: example node needs attention",
        );

        const [light, dark] = await page
            .locator(".identity-display")
            .evaluateAll((elements) =>
                elements.map((element) => element.getBoundingClientRect().toJSON()),
            );
        expect(light.right).toBeLessThanOrEqual(dark.left);
        expect(dark.right).toBeLessThanOrEqual(320);
        const context = page.getByRole("region", { name: "Node identity in context" });
        await expect(
            context.getByText("Sensor · Observer · Warning", { exact: true }),
        ).toBeVisible();
        await expect(
            context.locator('.ks-avatar[data-size="contact"] .ks-avatar-mark'),
        ).toHaveCount(2);
        await expect(context.locator('.ks-avatar[data-size="marker"]')).toHaveCount(2);
        await expect(context.locator('.ks-avatar[data-size="marker"] .ks-avatar-mark')).toHaveCount(
            4,
        );
        for (const [size, pixels] of [
            ["marker", 24],
            ["contact", 40],
            ["display", 64],
        ] as const) {
            await expect(
                page.getByRole("region", { name: "Avatar sizes" }).locator(`[data-size="${size}"]`),
            ).toHaveCSS("inline-size", `${pixels}px`);
        }

        const root = page.locator("html");
        await root.evaluate((node) => {
            node.dataset.theme = "dark";
        });
        await expect(root).toHaveCSS("color-scheme", "dark");
        await expect(warning).toBeChecked();
        await expect(status).toHaveText(
            "Preview: Sensor · Observer · Warning: example node needs attention",
        );
        expect(
            await page.evaluate(
                () => document.documentElement.scrollWidth <= document.documentElement.clientWidth,
            ),
        ).toBe(true);
    });
});
