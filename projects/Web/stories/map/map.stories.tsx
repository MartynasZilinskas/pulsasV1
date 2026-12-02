import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, waitFor } from "storybook/test";
import { mapStoryMeta } from "./map-story-meta";

const meta = {
    ...mapStoryMeta,
    title: "Map/Appearance and recovery",
} satisfies Meta<typeof mapStoryMeta.component>;

export default meta;
type Story = StoryObj<typeof meta>;

export const DarkMap: Story = {
    parameters: { __id: "map-map-preview--dark-map" },
    globals: { theme: "dark" },
    args: { category: "nodes", scenario: "role-specimens" },
    play: async ({ canvas, canvasElement, userEvent }) => {
        await userEvent.click(canvas.getByRole("radio", { name: "Dark" }));
        await waitFor(
            () =>
                expect(canvasElement.querySelector(".map-preview")).toHaveAttribute(
                    "data-basemap-state",
                    "ready",
                ),
            { timeout: 8000 },
        );
        await expect(canvas.getByRole("radio", { name: "Dark" })).toBeChecked();
    },
};

export const BasemapUnavailable: Story = {
    args: { category: "paths", scenario: "strong" },
    parameters: { __id: "map-map-preview--basemap-unavailable", basemap: "unavailable" },
    play: async ({ canvas }) => {
        await canvas.findByRole("button", { name: "Retry basemap" }, { timeout: 8000 });
        await expect(canvas.getAllByText("LT-KM ROOT ED", { exact: true })[0]).toBeVisible();
    },
};
