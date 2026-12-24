import assert from "node:assert/strict";
import { after, before, test } from "node:test";
import { chromium } from "playwright";

const origin = `http://127.0.0.1:${process.env.PULSAS_WEB_TEST_PORT ?? 5173}`;
const packetsUrl = `${origin}/packets`;
let browser;

before(async () => {
    browser = await chromium.launch({
        executablePath: process.env.CHROMIUM_EXECUTABLE ?? "/usr/bin/chromium",
    });
});

after(async () => {
    await browser?.close();
});

async function withAppearance(options, verify) {
    const context = await browser.newContext({
        reducedMotion: "reduce",
        serviceWorkers: "block",
        ...options,
    });
    const errors = [];
    const unexpected = [];
    context.on("page", (page) => page.on("pageerror", (error) => errors.push(error.message)));
    await context.routeWebSocket("**/*", (socket) => socket.close());
    await context.route("**/*", (route) => {
        const target = new URL(route.request().url());
        if (target.origin === origin && target.pathname === "/src/routes/packets/page.tsx") {
            return route.fulfill({
                contentType: "text/javascript",
                body: 'export { PacketTrafficDemoWorkspace as default } from "/stories/packets/packet-traffic-demo-workspace.tsx";',
            });
        }
        if (target.origin !== origin || /^\/(graphql|api)(\/|$)/.test(target.pathname)) {
            unexpected.push(target.href);
            return route.abort();
        }
        return route.continue();
    });
    try {
        await verify(context);
        assert.deepEqual(errors, []);
        assert.deepEqual(unexpected, []);
    } finally {
        await context.close();
    }
}

const packetsHeading = (page) =>
    page.getByRole("heading", { name: "Packets", exact: true, level: 1 });
const packetsWorkspace = (page) =>
    page.getByRole("region", { name: "Packets workspace", exact: true });
const appearanceControl = (page) =>
    page.getByRole("button", { name: "Personalization", exact: true });

async function openPackets(context, { agent = false } = {}) {
    const page = await context.newPage();
    if (agent) {
        await page.route(packetsUrl, async (route) => {
            const response = await route.fetch({ maxRedirects: 0 });
            const html = await response.text();
            const body = html.replace(
                /src="\/src\/main\.tsx(?:\?[^"]*)?"/,
                'src="/tests/app-agent.mjs"',
            );
            assert.notEqual(body, html, "Install the SDK agent bridge before the app mounts");
            await route.fulfill({ response, body });
        });
    }
    assert.equal((await page.goto(packetsUrl)).status(), 200);
    await packetsHeading(page).waitFor();
    return page;
}

async function assertTheme(page, theme, appearance) {
    await page.waitForFunction(
        ({ theme, appearance }) => {
            const root = document.documentElement;
            return root.dataset.theme === theme && root.dataset.appearance === appearance;
        },
        { theme, appearance },
    );
    assert.equal(
        await page.locator("html").evaluate((node) => getComputedStyle(node).colorScheme),
        theme,
    );
}

async function chooseAppearance(page, label) {
    await appearanceControl(page).click();
    await page.getByRole("radio", { name: label, exact: true }).click();
    await page.keyboard.press("Escape");
}

const colors = (locator) =>
    locator.evaluate((node) => {
        const style = getComputedStyle(node);
        return {
            fill: style.backgroundColor,
            text: style.color,
            edge: style.borderTopColor,
            focus:
                style.outlineStyle === "none" || style.outlineWidth === "0px"
                    ? null
                    : style.outlineColor,
        };
    });

function rgbChannels(color) {
    const rgb = /^rgb\((\d+), (\d+), (\d+)\)$/.exec(color);
    assert.ok(rgb, `Expected an opaque sRGB color, got ${color}`);
    return rgb.slice(1).map(Number);
}

function contrastRatio(first, second) {
    const luminance = (color) => {
        const channels = rgbChannels(color).map((value) => {
            const channel = value / 255;
            return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
        });
        return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722;
    };
    const a = luminance(first);
    const b = luminance(second);
    return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

test("system appearance follows OS changes while explicit choices persist and synchronize between tabs", async () => {
    await withAppearance(
        { colorScheme: "dark", viewport: { width: 1440, height: 900 } },
        async (context) => {
            const page = await openPackets(context);
            await assertTheme(page, "dark", "system");
            await page.emulateMedia({ colorScheme: "light" });
            await assertTheme(page, "light", "system");
            const other = await openPackets(context);
            await chooseAppearance(page, "Light");
            await assertTheme(other, "light", "light");
            await chooseAppearance(page, "Dark");
            await assertTheme(page, "dark", "dark");
            await assertTheme(other, "dark", "dark");
            await page.reload();
            await packetsHeading(page).waitFor();
            await assertTheme(page, "dark", "dark");
            await page.emulateMedia({ colorScheme: "dark" });
            await page.emulateMedia({ colorScheme: "light" });
            await assertTheme(page, "dark", "dark");
            await chooseAppearance(page, "System");
            await assertTheme(page, "light", "system");
            await assertTheme(other, "dark", "system");
            await chooseAppearance(page, "Dark");
            await assertTheme(other, "dark", "dark");
            await other.evaluate(() => localStorage.clear());
            await assertTheme(page, "light", "system");
        },
    );
});

test("appearance initializes before React and invalid preferences use the system theme", async () => {
    for (const [stored, theme, appearance] of [
        ["light", "light", "light"],
        ["dark", "dark", "dark"],
        ["invalid", "dark", "system"],
    ]) {
        await withAppearance({ colorScheme: "dark" }, async (context) => {
            await context.addInitScript(
                ({ origin, stored }) => {
                    if (location.origin === origin)
                        localStorage.setItem("pulsas.appearance", stored);
                },
                { origin, stored },
            );
            const page = await context.newPage();
            await page.route("**/src/main.tsx*", (route) => route.abort());
            assert.equal((await page.goto(packetsUrl)).status(), 200);
            assert.equal(await page.locator("#root").innerHTML(), "");
            assert.equal(await page.locator("html").getAttribute("data-theme"), theme);
            assert.equal(await page.locator("html").getAttribute("data-appearance"), appearance);
        });
    }
});

test("appearance remains usable when persistent storage is blocked", async () => {
    await withAppearance(
        { colorScheme: "light", viewport: { width: 390, height: 844 } },
        async (context) => {
            await context.addInitScript(() => {
                Object.defineProperty(window, "localStorage", {
                    get() {
                        throw new DOMException("Storage blocked", "SecurityError");
                    },
                });
            });
            const page = await openPackets(context);
            await assertTheme(page, "light", "system");
            await chooseAppearance(page, "Dark");
            await assertTheme(page, "dark", "dark");
            await chooseAppearance(page, "System");
            await assertTheme(page, "light", "system");
        },
    );
});

test("keyboard appearance selection fits narrow fine-pointer and touch screens and restores focus", async () => {
    for (const hasTouch of [false, true]) {
        await withAppearance(
            {
                colorScheme: "light",
                viewport: { width: 320, height: 844 },
                isMobile: hasTouch,
                hasTouch,
            },
            async (context) => {
                const page = await openPackets(context);
                const appearance = appearanceControl(page);
                const ghost = await appearance.evaluate((button) => {
                    const style = getComputedStyle(button);
                    return (
                        style.backgroundColor === "rgba(0, 0, 0, 0)" &&
                        (style.borderTopWidth === "0px" ||
                            style.borderTopColor === "rgba(0, 0, 0, 0)")
                    );
                });
                assert.ok(ghost, "The idle cog has no visible fill or border");
                const gear = await appearance.locator("svg").evaluate((icon) => {
                    const { width, height } = icon.getBBox();
                    return { width, height };
                });
                assert.ok(Math.abs(gear.width - gear.height) < 1, "The gear outline is square");
                const panel = page.getByRole("dialog", { name: "Personalization", exact: true });
                await appearance.focus();
                await appearance.press("Enter");
                await panel.waitFor();
                const bounds = await panel.boundingBox();
                assert.ok(bounds.x >= 0 && bounds.x + bounds.width <= 320);
                assert.ok(bounds.height < 210);
                await panel.getByRole("radio", { name: "System" }).press("ArrowRight");
                await page.keyboard.press("ArrowRight");
                await assertTheme(page, "dark", "dark");
                await page.keyboard.press("Escape");
                await panel.waitFor({ state: "hidden" });
                assert.ok(await appearance.evaluate((node) => node === document.activeElement));
                assert.equal(
                    await page.evaluate(() => document.documentElement.scrollWidth > innerWidth),
                    false,
                );
                const control = await appearance.boundingBox();
                assert.equal(
                    await page.evaluate(() => matchMedia("(pointer: coarse)").matches),
                    hasTouch,
                );
                const minimumSize = hasTouch ? 44 : 32;
                assert.ok(
                    control.width >= minimumSize && control.height >= minimumSize,
                    `${hasTouch ? "touch" : "fine-pointer"} appearance target`,
                );
            },
        );
    }
});

test("shell and Packets text, controls, and focus tokens meet contrast targets in both themes", async () => {
    await withAppearance({ viewport: { width: 1440, height: 900 } }, async (context) => {
        const page = await openPackets(context);
        for (const theme of ["Light", "Dark"]) {
            await chooseAppearance(page, theme);
            const tokens = await packetsWorkspace(page).evaluate((node) => {
                const names = [
                    "--ks-ground",
                    "--ks-paper",
                    "--ks-ink",
                    "--ks-muted",
                    "--ks-control-edge",
                    "--ks-accent",
                    "--ks-focus",
                ];
                const probe = document.createElement("span");
                node.append(probe);
                const colors = Object.fromEntries(
                    names.map((name) => {
                        const value = getComputedStyle(node).getPropertyValue(name).trim();
                        if (!value) throw new Error(`Missing theme token ${name}`);
                        probe.style.color = `var(${name})`;
                        return [name, getComputedStyle(probe).color];
                    }),
                );
                probe.remove();
                return colors;
            });
            const ratio = (a, b) => contrastRatio(tokens[a], tokens[b]);
            for (const background of ["--ks-ground", "--ks-paper"]) {
                for (const foreground of ["--ks-ink", "--ks-muted", "--ks-accent"]) {
                    assert.ok(
                        ratio(foreground, background) >= 4.5,
                        `${theme}: ${foreground} on ${background} needs 4.5:1`,
                    );
                }
                for (const foreground of ["--ks-control-edge", "--ks-focus"]) {
                    assert.ok(
                        ratio(foreground, background) >= 3,
                        `${theme}: ${foreground} on ${background} needs 3:1`,
                    );
                }
            }
            const selected = await colors(
                page.getByRole("link", { name: "Packets", exact: true, current: "page" }),
            );
            assert.ok(
                contrastRatio(selected.text, selected.fill) >= 4.5,
                `${theme}: selected text needs 4.5:1`,
            );
        }
    });
});

test("SDK agents can discover and change the appearance preference", async () => {
    await withAppearance(
        { colorScheme: "light", viewport: { width: 390, height: 844 } },
        async (context) => {
            const page = await openPackets(context, { agent: true });
            const result = await page.evaluate(async () => {
                const { agent } = await import("/tests/app-agent.mjs");
                return agent.act({
                    steps: [
                        { ref: "Personalization", action: "setOpen", args: [true] },
                        { ref: "Theme", action: "setValue", args: ["dark"] },
                    ],
                });
            });
            assert.equal(result.ok, true, result.error?.message);
            await assertTheme(page, "dark", "dark");
        },
    );
});

test("neutral and semantic packet type labels stay distinct and readable in both themes", async () => {
    await withAppearance({ viewport: { width: 1440, height: 900 } }, async (context) => {
        const page = await openPackets(context);
        await page.getByRole("button", { name: "Packet type", exact: true }).click();
        const badges = page
            .getByRole("group", { name: "Packet type options", exact: true })
            .locator(".ks-type-badge");
        const neutralBadge = badges.filter({ hasText: /^Unavailable$/ });
        const semanticBadge = badges.filter({ hasText: /^Text$/ });
        for (const theme of ["Light", "Dark"]) {
            await chooseAppearance(page, theme);
            const neutral = await colors(neutralBadge);
            for (const color of [neutral.fill, neutral.text]) {
                const [r, g, b] = rgbChannels(color);
                assert.ok(Math.max(r, g, b) - Math.min(r, g, b) <= 16);
                assert.ok(b >= g && g >= r, `${theme}: neutral labels must not have a green cast`);
            }
            assert.ok(
                contrastRatio(neutral.text, neutral.fill) >= 4.5,
                `${theme}: neutral label text contrast`,
            );
            const semantic = await colors(semanticBadge);
            assert.notEqual(
                semantic.fill,
                neutral.fill,
                `${theme}: semantic and neutral labels have distinct fills`,
            );
            assert.notEqual(
                semantic.text,
                neutral.text,
                `${theme}: semantic and neutral labels have distinct text colors`,
            );
            const [r, g, b] = rgbChannels(semantic.text);
            assert.ok(g > r && g > b, `${theme}: Text retains its green category color`);
            assert.ok(
                contrastRatio(semantic.text, semantic.fill) >= 4.5,
                `${theme}: semantic label text contrast`,
            );
        }
    });
});

test("system theme changes reach open Packets details and filters without remounting the workspace", async () => {
    await withAppearance(
        {
            colorScheme: "dark",
            viewport: { width: 390, height: 844 },
            isMobile: true,
            hasTouch: true,
        },
        async (context) => {
            const page = await openPackets(context);
            await assertTheme(page, "dark", "system");
            const list = page.getByRole("region", {
                name: "Reception list scroll area",
                exact: true,
            });
            const originalList = await list.elementHandle();
            await list
                .getByRole("button", { name: /^View reception details for / })
                .first()
                .tap();
            const details = page.getByRole("dialog", { name: "Reception details", exact: true });
            await details.waitFor();
            const originalDetails = await details.elementHandle();
            const darkDetails = await colors(details);
            assert.notEqual(darkDetails.fill, "rgb(255, 255, 255)");
            assert.ok(
                contrastRatio(darkDetails.text, darkDetails.fill) >= 4.5,
                "Dark reception details text contrast",
            );
            await page.emulateMedia({ colorScheme: "light" });
            await assertTheme(page, "light", "system");
            assert.ok(
                await originalDetails.evaluate((node) => node.isConnected),
                "Changing theme keeps the open details drawer mounted",
            );
            assert.notEqual((await colors(details)).fill, darkDetails.fill);
            await details
                .getByRole("button", { name: "Close reception details", exact: true })
                .click();
            await details.waitFor({ state: "hidden" });

            await page.getByRole("button", { name: "Show filters", exact: true }).tap();
            const filters = page.getByRole("dialog", { name: "Packet filters", exact: true });
            const edit = filters.getByRole("button", { name: /^Edit arrival time · Vilnius/i });
            await edit.tap();
            const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
            const from = editor.getByLabel("From", { exact: true });
            const originalEditor = await editor.elementHandle();
            await from.fill("2026-11-19 16:00");
            const lightEditor = await colors(editor);
            await page.emulateMedia({ colorScheme: "dark" });
            await assertTheme(page, "dark", "system");
            assert.ok(
                await originalEditor.evaluate((node) => node.isConnected),
                "Changing theme keeps the open filter editor mounted",
            );
            const darkEditor = await colors(editor);
            assert.notEqual(darkEditor.fill, lightEditor.fill);
            assert.ok(
                contrastRatio(darkEditor.text, darkEditor.fill) >= 4.5,
                "Dark filter editor text contrast",
            );
            assert.equal(await from.evaluate((node) => getComputedStyle(node).colorScheme), "dark");
            assert.equal(await from.inputValue(), "2026-11-19 16:00");
            await page.keyboard.press("Escape");
            await editor.waitFor({ state: "hidden" });
            await filters.getByRole("button", { name: "Close filters", exact: true }).click();
            await filters.waitFor({ state: "hidden" });
            await list.getByRole("list", { name: "Packet receptions", exact: true }).waitFor();
            assert.ok(
                await originalList.evaluate((node) => node.isConnected),
                "Changing theme keeps the reception list mounted",
            );
            assert.equal(
                await page.evaluate(() => document.documentElement.scrollWidth > innerWidth),
                false,
            );
        },
    );
});

test("texture stays on environmental surfaces and is disabled for forced colors and print", async () => {
    await withAppearance(
        { colorScheme: "light", viewport: { width: 1440, height: 900 } },
        async (context) => {
            const page = await openPackets(context);
            const backgroundImage = (locator) =>
                locator.evaluate((node) => getComputedStyle(node).backgroundImage);
            const shell = page.locator(".app-shell");
            const flatSurfaces = [
                page.getByRole("banner"),
                appearanceControl(page),
                packetsWorkspace(page),
                page.getByRole("region", { name: "Packet filters", exact: true }),
                page.getByRole("region", { name: "Reception list scroll area", exact: true }),
            ];
            for (const theme of ["light", "dark"]) {
                await page.emulateMedia({ colorScheme: theme });
                await assertTheme(page, theme, "system");
                assert.match(await backgroundImage(shell), /data:image\/svg\+xml/);
                for (const surface of flatSurfaces)
                    assert.equal(await backgroundImage(surface), "none");
            }
            await page.emulateMedia({ forcedColors: "active" });
            assert.equal(await backgroundImage(shell), "none");
            await page.emulateMedia({ forcedColors: "none", media: "print" });
            assert.equal(await backgroundImage(shell), "none");
        },
    );
});

test("dark action fills, inputs, and focus use readable roles alongside crisp white light surfaces", async () => {
    await withAppearance(
        { colorScheme: "dark", viewport: { width: 1440, height: 900 } },
        async (context) => {
            const page = await openPackets(context);
            const shell = page.locator(".app-shell");
            const chrome = page.getByRole("banner");
            const workspace = packetsWorkspace(page);
            const [shellFill, chromeFill, workspaceFill] = await Promise.all(
                [shell, chrome, workspace].map(async (surface) => (await colors(surface)).fill),
            );
            for (const fill of [shellFill, chromeFill, workspaceFill]) {
                const channels = rgbChannels(fill);
                assert.ok(
                    channels.every((channel) => channel === channels[0] && channel < 64),
                    "dark surfaces use neutral charcoal",
                );
            }
            assert.notEqual(
                chromeFill,
                workspaceFill,
                "chrome and working surfaces have distinct roles",
            );
            const filters = page.getByRole("region", { name: "Packet filters", exact: true });
            await filters.getByRole("button", { name: "Packet type", exact: true }).press("Enter");
            const textFilter = filters
                .getByRole("group", { name: "Packet type options", exact: true })
                .getByRole("checkbox", { name: "Text", exact: true });
            await textFilter.press("Space");
            assert.equal(await textFilter.getAttribute("aria-checked"), "true");
            assert.ok(await textFilter.evaluate((node) => node.matches(":focus-visible")));
            const checked = await colors(textFilter);
            assert.ok(
                contrastRatio(checked.text, checked.fill) >= 4.5,
                "checked indicator contrast",
            );
            assert.ok(
                contrastRatio(checked.focus, checked.fill) >= 3,
                "focus against checked fill",
            );

            await filters
                .getByRole("button", { name: /^Edit arrival time · Vilnius/i })
                .press("Enter");
            const editor = page.getByRole("dialog", { name: "Arrival time", exact: true });
            const input = editor.getByLabel("From", { exact: true });
            await input.and(page.locator(":focus-visible")).waitFor();
            const field = await colors(input);
            assert.ok(contrastRatio(field.text, field.fill) >= 4.5, "input text contrast");
            assert.ok(contrastRatio(field.edge, field.fill) >= 3, "input boundary contrast");
            assert.ok(contrastRatio(field.focus, field.fill) >= 3, "input focus contrast");
            const action = await colors(
                editor.getByRole("button", { name: "Apply range", exact: true }),
            );
            assert.ok(
                contrastRatio(action.text, action.fill) >= 4.5,
                "filled action text contrast",
            );
            assert.notEqual(action.fill, checked.focus, "action and focus have distinct roles");
            await page.keyboard.press("Escape");
            await editor.waitFor({ state: "hidden" });

            await chooseAppearance(page, "Light");
            assert.equal((await colors(workspace)).fill, "rgb(255, 255, 255)");
            for (const locator of [shell, chrome]) {
                const channels = rgbChannels((await colors(locator)).fill);
                assert.ok(Math.min(...channels) >= 240, "light framing stays near white");
                assert.ok(
                    Math.max(...channels) - Math.min(...channels) <= 5,
                    "light framing avoids a beige cast",
                );
                assert.ok(channels[2] >= channels[0], "light framing stays neutral or cool");
            }
        },
    );
});
