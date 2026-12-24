import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { expect, within } from "storybook/test";
import { InspectorExample } from "./inspector-example";

export default {
    title: "Shared/Inspectors/Reception details",
    parameters: { layout: "fullscreen" },
} satisfies Meta;

export const Complete: StoryObj = {
    render: () => <InspectorExample initial={0} />,
    play: async ({ canvas }) => {
        await expect(await canvas.findByText("Heard by observer")).toBeVisible();
        await expect(canvas.getByRole("region", { name: "Path" })).toHaveTextContent(
            "Estimated distance:",
        );
        await expect(canvas.getByRole("button", { name: "View packet group" })).toBeVisible();
        await expect(
            canvas.queryByRole("button", { name: "Back to group overview" }),
        ).not.toBeInTheDocument();
    },
};

export const MissingObserverTimestamp: StoryObj = {
    name: "Missing observer timestamp",
    render: () => <InspectorExample initial={1} grouped />,
    play: async ({ canvas }) => {
        await expect(await canvas.findByText("Server arrival")).toBeVisible();
        const heard = canvas.getByText("Heard by observer");
        await expect(heard.nextElementSibling).toHaveTextContent(/^Unknown$/);
        await expect(
            canvas.queryByRole("button", { name: /^Heard by observer:/ }),
        ).not.toBeInTheDocument();
        await expect(canvas.getByText("RSSI")).toBeVisible();
        await expect(canvas.getByText(/Possible repeat/)).toBeVisible();
    },
};

export const AmbiguousCandidates: StoryObj = {
    name: "Ambiguous candidates",
    render: () => <InspectorExample initial={2} />,
    play: async ({ canvas, userEvent }) => {
        const hop = await canvas.findByRole("button", { name: /^Inspect hop 1\b/ });
        await userEvent.click(canvas.getByRole("button", { name: "View path on map" }));
        await expect(canvas.getByText("Simulated: View path on map")).toBeVisible();
        await userEvent.click(hop);
        const picker = within(await canvas.findByRole("dialog", { name: "Hop 1 · B4" }));
        await userEvent.click(picker.getByRole("radio", { name: /^Riverside relay/ }));
        await userEvent.click(
            picker.getByRole("button", { name: "Open Node overview for North relay" }),
        );
        await expect(await canvas.findByRole("heading", { name: "North relay" })).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: "Back to reception" }));
        await expect(hop).toHaveFocus();
        await expect(hop).toHaveAccessibleName(/Riverside relay.*Manual choice/);
        await userEvent.click(canvas.getByRole("button", { name: "Hide" }));
        await userEvent.click(canvas.getByRole("button", { name: "Show reception details" }));
        await expect(hop).toHaveAccessibleName(/Riverside relay.*Manual choice/);
        await userEvent.click(canvas.getByRole("button", { name: "Close" }));
        await userEvent.click(canvas.getByRole("button", { name: "Reopen inspector" }));
        await expect(
            await canvas.findByRole("button", { name: /^Inspect hop 1\b/ }),
        ).toHaveAccessibleName(/North relay.*Automatic/);
    },
};

export const MissingPathEvidence: StoryObj = {
    name: "Missing path evidence",
    render: () => <InspectorExample initial={3} />,
    play: async ({ canvas }) => {
        const path = await canvas.findByRole("region", { name: "Path" });
        await expect(path).toHaveTextContent("Distance unavailable");
        await expect(
            within(path).getByRole("button", { name: /^Inspect hop 2\b/ }),
        ).toHaveAccessibleName(/No candidates/);
        await expect(
            within(path).getByRole("button", { name: /^Inspect hop 3\b/ }),
        ).toHaveAccessibleName(/Candidate evidence unavailable/);
    },
};

export const GroupedReception: StoryObj = {
    name: "Grouped reception",
    render: () => <InspectorExample initial={0} grouped />,
    play: async ({ canvasElement, mount, userEvent }) => {
        const agent = createAgent();
        await mount();
        const page = within(canvasElement);
        const previous = await page.findByRole("button", { name: "Previous reception" });
        const back = page.getByRole("button", { name: "Back to group overview" });
        await expect(back.closest("header")).toContainElement(
            page.getByRole("heading", { name: "Reception details" }),
        );
        await expect(back.closest("header")).toContainElement(
            page.getByRole("button", { name: "Copy link" }),
        );
        await expect(page.getByRole("group", { name: "Browse receptions" })).toContainElement(
            previous,
        );
        await expect(previous).toHaveAttribute("aria-disabled", "true");
        const signalTop = page.getByText("RSSI").getBoundingClientRect().top;
        const result = await agent.act({ steps: [{ ref: "Next reception", action: "press" }] });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(await page.findByText("2 of 2 on this path")).toBeVisible();
        await expect(page.getByRole("button", { name: "Next reception" })).toHaveAttribute(
            "aria-disabled",
            "true",
        );
        await expect(page.getByText("Heard by observer").nextElementSibling).toHaveTextContent(
            /^Unknown$/,
        );
        await expect(page.getByText("RSSI").getBoundingClientRect().top).toBe(signalTop);
        await userEvent.click(previous);
        await expect(page.getByText("1 of 2 on this path")).toBeVisible();
        await expect(page.getByRole("button", { name: /^Heard by observer:/ })).toBeVisible();
    },
};

export const DirectReception: StoryObj = {
    name: "Direct reception",
    render: () => <InspectorExample initial={4} />,
    play: async ({ canvas }) => {
        await expect(
            await canvas.findByText(/Remaining route · Path assessment not supported/),
        ).toBeVisible();
        await expect(canvas.getByRole("region", { name: "Path" })).toHaveTextContent(
            "Distance unavailable",
        );
        await expect(
            canvas.queryByRole("button", { name: "View packet group" }),
        ).not.toBeInTheDocument();
    },
};
