import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, waitFor } from "storybook/test";
import { defaultFlowSettings, hopTiming } from "./map-specimens";
import { mapStoryMeta } from "./map-story-meta";

const meta = {
    ...mapStoryMeta,
    title: "Map/Packet flow",
    args: { category: "flow", ...defaultFlowSettings },
    parameters: { ...mapStoryMeta.parameters, controls: { disable: false } },
    argTypes: {
        category: { table: { disable: true } },
        scenario: { table: { disable: true } },
        hopMs: { name: "Time per hop (ms)", control: { type: "range", ...hopTiming } },
        forceReduced: { name: "Reduced-motion preview", control: "boolean" },
    },
} satisfies Meta<typeof mapStoryMeta.component>;

export default meta;
type Story = StoryObj<typeof meta>;

export const MovingPacketAndTrail: Story = {
    name: "Moving packet & trail",
    args: { scenario: "route" },
};
export const SingleNodeArrival: Story = {
    name: "Single-node arrival",
    args: { scenario: "arrival" },
};
export const SharedPrefixAndBranches: Story = {
    name: "Shared prefix & branches",
    args: { scenario: "branch" },
    parameters: { __id: "map-map-preview--packet-flow" },
};
export const ConcurrentArrivals: Story = { args: { scenario: "concurrent" } };
export const RevisitAndRepeatedArrival: Story = {
    name: "Revisit & repeated arrival",
    args: { scenario: "revisit" },
};
export const SchematicUnresolvedStop: Story = { args: { scenario: "schematic" } };

export const BranchPlayback: Story = {
    tags: ["!dev"],
    args: { scenario: "branch", forceReduced: true },
    play: async ({ canvas, userEvent }) => {
        const loop = canvas.getByRole("button", { name: "Loop preview" });
        await waitFor(() => expect(loop).toBeEnabled(), { timeout: 8000 });
        await userEvent.click(loop);
        await expect(canvas.getByText("Looping preview · static marks.")).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: "Pause & clear" }));
        await expect(canvas.getByText("No preview running.")).toBeVisible();
    },
};
