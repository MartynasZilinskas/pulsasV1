import type { StorybookConfig } from "@storybook/react-vite";
import { fileURLToPath } from "node:url";

export default {
    framework: "@storybook/react-vite",
    stories: ["../stories/**/*.stories.tsx"],
    addons: ["@storybook/addon-a11y", "@storybook/addon-vitest"],
    core: {
        builder: {
            name: "@storybook/builder-vite",
            options: {
                viteConfigPath: fileURLToPath(new URL("./vite.config.ts", import.meta.url)),
            },
        },
        disableTelemetry: true,
        disableWhatsNewNotifications: true,
        enableCrashReports: false,
    },
    viteFinal(config) {
        // Lowering light-dark() to document-wide tokens breaks nested light/dark examples.
        return { ...config, build: { ...config.build, cssTarget: "chrome123" } };
    },
    typescript: { reactDocgen: false },
} satisfies StorybookConfig;
