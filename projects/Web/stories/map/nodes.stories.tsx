import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, waitFor } from "storybook/test";
import { mapStoryMeta } from "./map-story-meta";

const meta = {
    ...mapStoryMeta,
    title: "Map/Nodes",
    args: { category: "nodes" },
} satisfies Meta<typeof mapStoryMeta.component>;

export default meta;
type Story = StoryObj<typeof meta>;

export const RegionalNodes: Story = {
    name: "5,000 regional nodes",
    args: { scenario: "regional-nodes" },
    parameters: { __id: "map-map-preview--regional-nodes" },
};

export const DistantDots: Story = { args: { scenario: "dots" } };
export const RoleGlyphs: Story = { args: { scenario: "roles" } };
export const LabelsAndCollision: Story = {
    name: "Labels & collision",
    args: { scenario: "labels" },
};

export const RaisedSelection: Story = {
    args: { scenario: "selected" },
    parameters: { __id: "map-map-preview--node-states" },
    play: async ({ canvas, canvasElement }) => {
        await expect(
            canvas.getByText("Selected on map: LT-KM ROOT ED", { exact: true }),
        ).toBeVisible();
        await waitFor(
            () =>
                expect(canvasElement.querySelector(".map-preview")).toHaveAttribute(
                    "data-map-state",
                    "ready",
                ),
            { timeout: 8000 },
        );
    },
};

export const ClustersAndCounts: Story = {
    name: "Clusters & counts",
    args: { scenario: "clusters" },
};
export const EveryRoleAndFallback: Story = {
    name: "Every role & fallback",
    args: { scenario: "role-specimens" },
};

export const OverlappingMarkers: Story = {
    args: { scenario: "overlap" },
    parameters: { __id: "map-map-preview--overlapping-nodes" },
};

export const NearOverlappingMarkers: Story = {
    name: "Near-overlapping markers",
    args: { scenario: "near-overlap" },
};
export const DenseOverlappingMarkers: Story = { args: { scenario: "dense-overlap" } };
export const LongNodeLabel: Story = { args: { scenario: "long-label" } };

export const RegionalNodeSearch: Story = {
    tags: ["!dev"],
    args: { scenario: "regional-nodes" },
    play: async ({ canvas, userEvent }) => {
        await canvas.findByText(/5,000 nodes in view/, {}, { timeout: 8000 });
        const search = canvas.getByRole("searchbox", { name: "Search visible nodes" });
        await userEvent.type(search, "regional-0036");
        await expect(canvas.getByRole("option", { name: /Klaipėda 0036/ })).toBeVisible();
    },
};

export const SpiderfyInteraction: Story = {
    tags: ["!dev"],
    args: { scenario: "overlap" },
    play: async ({ canvas, userEvent }) => {
        const toggle = canvas.getByRole("button", { name: "Spiderfy" });
        await waitFor(() => expect(toggle).toBeEnabled(), { timeout: 8000 });
        await expect(toggle).toHaveAttribute("aria-pressed", "false");
        await userEvent.click(toggle);
        const stack = await canvas.findByRole(
            "button",
            { name: "Choose 8 overlapping nodes" },
            { timeout: 8000 },
        );
        await userEvent.click(stack);
        const fan = await canvas.findByRole("dialog", { name: "8 overlapping nodes" });
        await expect(fan).toBeVisible();
        await userEvent.keyboard("{Escape}");
        await waitFor(() => expect(fan).not.toBeVisible());
        await expect(canvas.getByLabelText("Overlapping markers fixture map")).toHaveFocus();
        await userEvent.click(stack);
        await expect(
            await canvas.findByRole("dialog", { name: "8 overlapping nodes" }),
        ).toBeVisible();
    },
};
