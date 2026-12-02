import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect } from "storybook/test";
import { mapStoryMeta } from "./map-story-meta";

const meta = {
    ...mapStoryMeta,
    title: "Map/Path evidence",
    args: { category: "paths" },
} satisfies Meta<typeof mapStoryMeta.component>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SingleStrong: Story = {
    args: { scenario: "strong" },
    parameters: { __id: "map-map-preview--catalogue" },
};
export const SingleWeak: Story = { args: { scenario: "weak" } };
export const MultipleWeak: Story = { args: { scenario: "weak-alternatives" } };
export const MultipleStrong: Story = {
    args: { scenario: "strong-alternatives" },
    parameters: { __id: "map-map-preview--path-evidence" },
};
export const StrongAndWeak: Story = { name: "Strong + weak", args: { scenario: "mixed" } };
export const MissingMiddleHop: Story = { args: { scenario: "missing" } };
export const ConsecutiveMissingHops: Story = { args: { scenario: "consecutive-missing" } };
export const RepeatedNode: Story = { args: { scenario: "repeat" } };
export const CandidateWithoutLocation: Story = { args: { scenario: "unlocated" } };
export const EmptyRawPath: Story = {
    args: { scenario: "empty" },
    parameters: { __id: "map-map-preview--empty-path" },
    play: async ({ canvas }) => {
        await expect(canvas.getByText("No hops recorded.")).toBeVisible();
    },
};
export const OnlyUnresolvedPrefix: Story = { args: { scenario: "unresolved" } };
export const MissingOuterHops: Story = { args: { scenario: "exterior-missing" } };

export const CandidateVisibility: Story = {
    tags: ["!dev"],
    args: { scenario: "strong-alternatives" },
    play: async ({ canvas, userEvent }) => {
        const rawHop = canvas.getByRole("button", { name: /Hop 2.*7d8e31/i });
        await userEvent.click(canvas.getByRole("button", { name: "Show candidates on map" }));
        const candidate = canvas.getByRole("checkbox", { name: /LT-KM Panerys C14A/ });
        await userEvent.click(candidate);
        await expect(candidate).not.toBeChecked();
        await expect(rawHop).toBeVisible();
        await expect(canvas.getByRole("checkbox", { name: /LT-KM Vilijampolė FF/ })).toBeDisabled();
    },
};
