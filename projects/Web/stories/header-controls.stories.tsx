import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, waitFor } from "storybook/test";
import { HeaderControls } from "../src/components/layout/header-controls";
import type { Appearance } from "../src/components/ui/appearance";
import { liveActivityStore } from "../src/live-activity";
import "../src/components/layout/app-shell.css";

const agent = createAgent();

function HeaderPreview() {
    const [appearance, setAppearance] = useState<Appearance>("system");
    return (
        <header
            className="app-header"
            data-theme={appearance === "system" ? undefined : appearance}
        >
            <HeaderControls appearance={appearance} setAppearance={setAppearance} />
        </header>
    );
}

const meta = {
    title: "Layout/Header controls",
    component: HeaderPreview,
    parameters: { layout: "fullscreen" },
    beforeEach: () => {
        const previous = liveActivityStore.getState();
        liveActivityStore.setState({ packetLivePaused: false, transportStatus: "connected" });
        return () => liveActivityStore.setState(previous, true);
    },
} satisfies Meta<typeof HeaderPreview>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Live: Story = {
    play: async ({ canvas, userEvent }) => {
        const toggle = canvas.getByRole("button", { name: "Live updates", pressed: true });
        await expect(toggle.innerText).toBe("LIVE");
        const bounds = toggle.getBoundingClientRect();
        await expect(bounds.width).toBeLessThanOrEqual(64);
        await expect(bounds.height).toBeGreaterThanOrEqual(32);
        await expect(toggle).toHaveAttribute("data-tone", "green");
        const motion = matchMedia(
            "(prefers-reduced-motion: no-preference) and (forced-colors: none)",
        );
        const animations = () => toggle.getAnimations({ subtree: true });
        await expect(animations()).toHaveLength(motion.matches ? 1 : 0);
        await userEvent.click(toggle);
        await expect(toggle).toHaveTextContent("Paused");
        await expect(animations()).toHaveLength(0);
        await expect(toggle).toHaveAccessibleName("Live updates: Paused");
        await expect(toggle).toHaveAttribute("data-tone", "neutral");
        await expect(toggle).toHaveAttribute("aria-pressed", "false");
        await expect(liveActivityStore.getState().packetLivePaused).toBe(true);
        await expect(liveActivityStore.getState().activityPaused).toBe(false);
        await userEvent.keyboard(" ");
        await expect(toggle).toHaveTextContent("Live");
        await expect(toggle).toHaveAttribute("aria-pressed", "true");
    },
};

export const DisconnectedWhilePaused: Story = {
    play: async ({ canvas, userEvent }) => {
        const toggle = canvas.getByRole("button", { name: "Live updates" });
        liveActivityStore.setState({ transportStatus: "connecting" });
        await waitFor(() => expect(toggle).toHaveTextContent(/^Waiting$/));
        await expect(toggle).toHaveAccessibleName("Live updates: Waiting — Connecting");
        await expect(toggle).toHaveAttribute("data-tone", "amber");
        await userEvent.click(toggle);
        await expect(toggle).toHaveAccessibleName("Live updates: Paused — Connecting");
        liveActivityStore.setState({ transportStatus: "disconnected" });
        await waitFor(() =>
            expect(toggle).toHaveAccessibleName("Live updates: Paused — Disconnected"),
        );
        await expect(toggle).toHaveTextContent(/^Paused$/);
        await expect(toggle).toHaveAccessibleDescription("Packets and Map: Paused — Disconnected");
        await expect(toggle).toHaveAttribute(
            "title",
            "Paused — Disconnected. Resume live updates on Packets and Map",
        );
        await expect(toggle).toHaveAttribute("data-tone", "red");
        await expect(toggle).toHaveAttribute("aria-pressed", "false");
        await userEvent.click(toggle);
        await expect(toggle).toHaveTextContent(/^Offline$/);
        await expect(toggle).toHaveAccessibleName("Live updates: Offline — Disconnected");
        await expect(toggle).toHaveAttribute("data-tone", "red");
        await expect(toggle).toHaveAttribute("aria-pressed", "true");
        await userEvent.click(toggle);
    },
};

export const Personalization: Story = {
    play: async ({ canvas, userEvent }) => {
        const trigger = canvas.getByRole("button", { name: "Personalization" });
        trigger.focus();
        await userEvent.keyboard("{Enter}");
        await expect(await canvas.findByRole("dialog", { name: "Personalization" })).toBeVisible();
        const system = canvas.getByRole("radio", { name: "System", checked: true });
        await waitFor(() => expect(system).toHaveFocus());
        await userEvent.keyboard("{ArrowRight}");
        await expect(canvas.getByRole("radio", { name: "Light" })).toBeChecked();
        await userEvent.keyboard("{ArrowLeft}{Escape}");
        await waitFor(() => expect(trigger).toHaveFocus());
        await userEvent.click(trigger);
        await expect(canvas.getByRole("radio", { name: "System" })).toBeChecked();
        await userEvent.click(canvas.getByRole("button", { name: "Close personalization" }));
        await waitFor(() => expect(trigger).toHaveFocus());
        await userEvent.click(trigger);
    },
};

export const AgentInteraction: Story = {
    tags: ["!dev"],
    play: async ({ canvas }) => {
        const open = await agent.act({
            steps: [
                { ref: "Live updates", action: "setPressed", args: [false] },
                { ref: "Personalization", action: "setOpen", args: [true] },
            ],
        });
        await expect(open.ok, open.error?.message).toBe(true);
        await expect(await canvas.findByRole("radiogroup", { name: "Theme" })).toBeVisible();
        await expect(canvas.getByRole("button", { name: /^Live updates/ })).toHaveTextContent(
            "Paused",
        );
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        await expect(entries.map((entry) => entry.label)).toEqual(
            expect.arrayContaining(["Live updates: Paused", "Personalization", "Theme"]),
        );
        const dark = entries
            .find((entry) => entry.label === "Theme")
            ?.items?.find((item) => item.label === "Dark");
        if (!dark) throw new Error("Theme does not expose the Dark option");
        const change = await agent.act({
            steps: [{ ref: "Theme", action: "setValue", args: [dark.value] }],
        });
        await expect(change.ok, change.error?.message).toBe(true);
        await waitFor(() => expect(canvas.getByRole("radio", { name: "Dark" })).toBeChecked());
        await expect(canvas.getByRole("banner")).toHaveAttribute("data-theme", "dark");
    },
};
