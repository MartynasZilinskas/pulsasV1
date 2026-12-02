import type { Preview } from "@storybook/react-vite";
import "../src/components/ui/theme.css";

export default {
    globalTypes: {
        theme: {
            description: "Pulsas appearance",
            toolbar: { icon: "contrast", items: ["light", "dark"], dynamicTitle: true },
        },
    },
    initialGlobals: { theme: "light" },
    parameters: { a11y: { test: "error" } },
    decorators: [
        (Story, { globals }) => {
            const theme = globals.theme === "dark" ? "dark" : "light";
            const root = document.documentElement;
            root.dataset.theme = theme;
            return (
                <div
                    style={{
                        background: "var(--ks-ground)",
                        color: "var(--ks-ink)",
                        font: "0.875rem/1.5 var(--ks-sans)",
                    }}
                >
                    <Story />
                </div>
            );
        },
    ],
} satisfies Preview;
