import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { InspectorExample } from "./inspector-example";

export default {
    title: "Shared/Inspectors/Node overview",
    parameters: { layout: "fullscreen" },
} satisfies Meta;

export const Repeater: StoryObj = {
    render: () => <InspectorExample initial="node" />,
    play: async ({ canvas, userEvent }) => {
        await expect(await canvas.findByRole("heading", { name: "North relay" })).toBeVisible();
        await expect(canvas.getByText("Stale advert")).toBeVisible();
        await expect(canvas.getByText(/node may still be online/)).toBeVisible();
        await userEvent.click(canvas.getByRole("link", { name: "Full details" }));
        await expect(canvas.getByText("Simulated: Full details")).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: /^Riverside relay/ }));
        await expect(canvas.getByRole("heading", { name: "Riverside relay" })).toBeVisible();
        await expect(canvas.getByText("Pending deletion")).toBeVisible();
        await expect(canvas.getByText(/Scheduled deletion:/)).toHaveTextContent("2026");
        await expect(canvas.queryByRole("button", { name: /^Back/ })).not.toBeInTheDocument();
        await userEvent.click(canvas.getByRole("button", { name: "Hide" }));
        await userEvent.keyboard("{Enter}");
        await expect(canvas.getByRole("heading", { name: "Riverside relay" })).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: "Close node overview" }));
        await userEvent.click(canvas.getByRole("button", { name: "Reopen inspector" }));
        await expect(await canvas.findByRole("heading", { name: "North relay" })).toBeVisible();
    },
};

export const Observer: StoryObj = {
    render: () => <InspectorExample initial="observer" />,
    play: async ({ canvas }) => {
        await expect(
            await canvas.findByRole("heading", { name: "Hilltop repeater" }),
        ).toBeVisible();
        const heading = canvas.getByRole("heading", { name: "Observer info" });
        await expect(heading).toBeVisible();
        await expect(canvas.queryByText(/Scheduled deletion:/)).not.toBeInTheDocument();
        const section = heading.closest("section")!;
        const right = section.getBoundingClientRect().right;
        for (const value of within(section).getAllByRole("definition")) {
            const text = document.createRange();
            text.selectNodeContents(value);
            await expect(Math.abs(text.getBoundingClientRect().right - right)).toBeLessThan(1);
        }
    },
};
