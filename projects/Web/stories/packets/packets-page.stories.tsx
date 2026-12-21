import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { expect } from "storybook/test";
import { PacketTrafficDemoWorkspace } from "./packet-traffic-demo-workspace";
import "../workspace-content.css";

const agent = createAgent();

const meta = {
    title: "Packets/Packets Page",
    component: PacketTrafficDemoWorkspace,
    parameters: { layout: "fullscreen", controls: { disable: true } },
    decorators: [
        (Story) => (
            <main className="story-workspace">
                <Story />
            </main>
        ),
    ],
} satisfies Meta<typeof PacketTrafficDemoWorkspace>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Workspace: Story = {};

async function openReception({ canvas, userEvent }: Parameters<NonNullable<Story["play"]>>[0]) {
    const search = canvas.getByRole("searchbox", { name: "Search by packet code" });
    const result = await agent.act({
        steps: [{ ref: "Search by packet code", action: "setValue", args: ["a41000"] }],
    });
    await expect(result.ok, result.error?.message).toBe(true);
    await expect(search).toHaveValue("a41000");
    await expect(
        await canvas.findByText("2 receptions loaded", { selector: ".packets-results-count" }),
    ).toBeVisible();

    const [reception] = canvas.queryAllByRole("row", { name: /\bA41000\b/ });
    const opener =
        reception ??
        canvas.getAllByRole("button", { name: /^View reception details for A41000,/ })[0];
    opener.focus();
    await userEvent.keyboard("{Enter}");
    const details = await canvas.findByRole(
        window.matchMedia("(min-width: 64rem)").matches ? "region" : "dialog",
        { name: "Reception details" },
    );
    await expect(details).toHaveTextContent("A41000");
}

export const ReceptionDetails: Story = { play: openReception };

export const PacketOverview: Story = {
    name: "Packet Overview",
    play: async (context) => {
        await openReception(context);
        const snapshot = agent.snapshot().filter((entry) => !entry.offPage);
        for (const label of ["Previous", "Next", "Copy link"]) {
            await expect(snapshot.some((entry) => entry.label === label)).toBe(true);
        }
        const { canvas } = context;
        const overview = await canvas.findByRole("region", { name: /^Packet overview$/ });
        await expect(overview).toHaveAttribute("data-overview-reception", "reception-0-1");
        await expect(overview).toHaveTextContent("Kaunas 1");
        await expect(overview).toHaveTextContent("Hilltop");
        await expect(overview).toHaveTextContent("Repeater");
        await expect(overview).toHaveTextContent("Remaining route");
        await expect(overview).toHaveTextContent("Other hearings");
        const result = await agent.act({ steps: [{ ref: "Next", action: "press" }] });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(
            await canvas.findByRole("region", { name: /^Packet overview$/ }),
        ).toHaveAttribute("data-overview-reception", "reception-0-0");
    },
};
