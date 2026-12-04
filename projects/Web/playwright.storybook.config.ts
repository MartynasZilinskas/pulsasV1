import { defineConfig } from "playwright/test";
import { fileURLToPath } from "node:url";

const url = "http://127.0.0.1:46006";

export default defineConfig({
    testDir: "stories",
    testMatch: "**/*.spec.{ts,mjs}",
    outputDir: "../../.tmp/storybook-test-results",
    snapshotPathTemplate: "{testDir}/baselines/{arg}{ext}",
    use: {
        baseURL: url,
        browserName: "chromium",
        launchOptions: {
            env: {
                ...process.env,
                FONTCONFIG_FILE: fileURLToPath(new URL("./.storybook/fonts.conf", import.meta.url)),
            },
        },
        colorScheme: "light",
        reducedMotion: "reduce",
        viewport: { width: 960, height: 640 },
        deviceScaleFactor: 1,
        locale: "en-US",
        timezoneId: "UTC",
        serviceWorkers: "block",
    },
    expect: {
        toHaveScreenshot: { animations: "disabled", caret: "hide", maxDiffPixelRatio: 0.001 },
    },
    webServer: {
        command:
            "./node_modules/.bin/vite preview --config .storybook/vite.config.ts --outDir storybook-static --host 127.0.0.1 --port 46006 --strictPort",
        url,
        reuseExistingServer: false,
    },
});
