import react from "@vitejs/plugin-react";
import { storybookTest } from "@storybook/addon-vitest/vitest-plugin";
import { playwright } from "@vitest/browser-playwright";
import { fileURLToPath } from "node:url";
import { defineConfig } from "vitest/config";

export default defineConfig({
    plugins: [
        react(),
        storybookTest({ configDir: fileURLToPath(new URL("./.storybook", import.meta.url)) }),
    ],
    optimizeDeps: {
        include: [
            "@tanstack/react-query",
            "@tanstack/react-router",
            "@ui-sdk/react/accordion",
            "@ui-sdk/react/segmented-control",
            "@ui-sdk/react/tabs",
            "graphql",
            "graphql-ws",
            "zustand",
            "zustand/vanilla",
        ],
    },
    test: {
        browser: {
            enabled: true,
            provider: playwright(),
            headless: true,
            instances: [{ browser: "chromium" }],
        },
    },
});
