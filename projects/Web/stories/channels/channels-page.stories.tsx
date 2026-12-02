import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, waitFor, within } from "storybook/test";
import ChannelsPage from "../../src/routes/channels/page";
import {
    installChannelsPageData,
    previewRecommendedScopes,
    previewScopeNames,
} from "./channels-page-data";
import "../workspace-content.css";

function ChannelsWorkspace({ initialChannelId = null }: { initialChannelId?: string | null }) {
    const [client] = useState(
        () =>
            new QueryClient({
                defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
            }),
    );
    const [channelId, setChannelId] = useState(initialChannelId);

    return (
        <QueryClientProvider client={client}>
            <main className="story-workspace">
                <ChannelsPage
                    channelId={channelId}
                    onSelectChannel={setChannelId}
                    previewScopeNames={previewScopeNames}
                    recommendedScopes={
                        channelId ? previewRecommendedScopes.get(channelId) : undefined
                    }
                />
            </main>
        </QueryClientProvider>
    );
}

const agent = createAgent();

const meta = {
    title: "Channels/Channels Page",
    component: ChannelsWorkspace,
    parameters: { layout: "fullscreen", controls: { disable: true } },
    beforeEach: ({ parameters }) => installChannelsPageData(parameters.channelScenario),
} satisfies Meta<typeof ChannelsWorkspace>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Directory: Story = {
    play: async ({ canvas }) => {
        await expect(await canvas.findByRole("button", { name: /^Browse Public / })).toBeVisible();
        await expect(canvas.getByRole("navigation", { name: "Channel directory" })).toBeVisible();
    },
};

export const MessageMetadata: Story = {
    args: { initialChannelId: "public" },
    parameters: {
        docs: {
            description: {
                story: "Fixture data showing recommended scopes for Public and total receptions and MeshCore scopes for individual messages.",
            },
        },
    },
};

export const PacketEvidence: Story = {
    play: async ({ canvas, canvasElement }) => {
        await canvas.findByRole("button", { name: /^Browse Public / });
        const selected = await agent.act({ steps: [{ ref: "Browse Public", action: "press" }] });
        await expect(selected.ok, selected.error?.message).toBe(true);
        await expect(await canvas.findByRole("heading", { name: /^Public$/ })).toBeVisible();
        const messages = await canvas.findByRole("list", { name: "Public messages" });
        const latestName = /^Inspect message from Unknown sender 4m ago /;
        const latest = within(messages).getByRole("button", { name: latestName });
        const entry = agent
            .snapshot()
            .find((item) => !item.offPage && latestName.test(item.label ?? ""));
        if (!entry)
            throw new Error("The latest Public message is missing from the UI SDK snapshot");
        const opened = await agent.act({ steps: [{ ref: entry.ref, action: "press" }] });
        await expect(opened.ok, opened.error?.message).toBe(true);
        const inline = window.matchMedia("(min-width: 64rem)").matches;
        const surface = inline ? canvas : within(canvasElement.ownerDocument.body);
        const evidence = within(
            await surface.findByRole(inline ? "region" : "dialog", { name: "Packet evidence" }),
        );
        if (inline) await expect(latest).toHaveAttribute("aria-expanded", "true");
        await expect(
            await evidence.findByRole("article", { name: "Exact packet A4705E" }),
        ).toBeVisible();
        await expect(evidence.getByText("Kaunas 1", { exact: true })).toBeVisible();
    },
};

export const EmptyDirectory: Story = {
    parameters: { channelScenario: "empty" },
    play: async ({ canvas }) => {
        await waitFor(() => expect(canvas.getByText("No public channels available")).toBeVisible());
    },
};

export const RetryDirectory: Story = {
    parameters: { channelScenario: "retry-directory" },
    play: async ({ canvas }) => {
        await expect(await canvas.findByRole("button", { name: "Retry channels" })).toBeVisible();
    },
};
