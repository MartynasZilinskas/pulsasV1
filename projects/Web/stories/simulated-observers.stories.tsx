import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, userEvent } from "storybook/test";
import SimulatedObservers from "../src/routes/observers/simulated-observers";

const agent = createAgent();
let state: "stale" | "unavailable" | "online";

function GeneratorPreview() {
    const [client] = useState(() => new QueryClient());
    return (
        <QueryClientProvider client={client}>
            <SimulatedObservers />
        </QueryClientProvider>
    );
}

const meta = {
    title: "Observers/Simulated status",
    component: GeneratorPreview,
    beforeEach: () => {
        const fetch = window.fetch;
        state = "stale";
        window.fetch = async (input, init) => {
            if (input !== "/traffic/observers") return fetch(input, init);
            if (state === "unavailable") return new Response(null, { status: 502 });
            return Response.json([
                {
                    publicKey: "ab".repeat(32),
                    name: "Test radio",
                    region: "KUN",
                    model: "Generator",
                    firmwareVersion: "1.2.3",
                    timestamp: "2026-12-01T10:00:00Z",
                    state,
                },
            ]);
        };
        return () => {
            window.fetch = fetch;
        };
    },
} satisfies Meta<typeof GeneratorPreview>;

export default meta;

export const Recovery: StoryObj<typeof meta> = {
    play: async ({ canvas }) => {
        await expect(await canvas.findByText("Stale")).toBeVisible();
        await expect(canvas.getByText("Test radio")).toBeVisible();
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        await expect(entries.map((entry) => entry.label)).toContain("Refresh");
        state = "unavailable";
        const result = await agent.act({ steps: [{ ref: "Refresh", action: "press" }] });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(await canvas.findByText(/Showing the last snapshot/)).toBeVisible();
        await expect(canvas.getByText("Stale")).toBeVisible();
        const refresh = canvas.getByRole("button", { name: "Refresh" });
        state = "online";
        refresh.focus();
        await userEvent.keyboard("{Enter}");
        await expect(await canvas.findByText("Online")).toBeVisible();
        await expect(refresh).toHaveFocus();
    },
};
