import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import {
    createMemoryHistory,
    createRootRoute,
    createRoute,
    createRouter,
    RouterProvider,
    useNavigate,
    useSearch,
} from "@tanstack/react-router";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, userEvent, waitFor, within } from "storybook/test";
import ChannelsPage from "../../src/routes/channels/page";
import {
    installChannelsPageData,
    previewRecommendedScopes,
    previewScopeNames,
} from "./channels-page-data";
import "../workspace-content.css";

function PreviewThread() {
    const { channel, message } = useSearch({ from: "/app/channels" });
    const navigate = useNavigate({ from: "/channels" });
    return (
        <ChannelsPage
            channelId={channel ?? null}
            linkedMessageId={message}
            onSelectMessage={(message) =>
                void navigate({ search: { channel, message }, replace: true })
            }
            onClearLinkedMessage={() => void navigate({ search: { channel }, replace: true })}
            onSelectChannel={(id) => void navigate({ search: { channel: id ?? undefined } })}
            previewScopeNames={previewScopeNames}
            recommendedScopes={channel ? previewRecommendedScopes.get(channel) : undefined}
        />
    );
}

function ChannelsWorkspace({ initialChannelId = null }: { initialChannelId?: string | null }) {
    const [client] = useState(
        () =>
            new QueryClient({
                defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
            }),
    );
    const [router] = useState(() => {
        const root = createRootRoute();
        const app = createRoute({ getParentRoute: () => root, id: "app" });
        const channels = createRoute({
            getParentRoute: () => app,
            path: "/channels",
            component: PreviewThread,
        });
        const map = createRoute({
            getParentRoute: () => app,
            path: "/map",
            component: () => <p>Map preview</p>,
        });
        return createRouter({
            routeTree: root.addChildren([app.addChildren([channels, map])]),
            history: createMemoryHistory({
                initialEntries: [
                    initialChannelId ? `/channels?channel=${initialChannelId}` : "/channels",
                ],
            }),
        });
    });

    return (
        <QueryClientProvider client={client}>
            <main className="story-workspace">
                <RouterProvider router={router} />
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
        await expect(
            await surface.findByRole("heading", { name: "Packet group overview" }),
        ).toBeVisible();
        const evidence = within(await surface.findByRole("region", { name: /^Packet group$/ }));
        if (inline) await expect(latest).toHaveAttribute("aria-expanded", "true");
        await userEvent.click(
            await evidence.findByRole("button", { name: /Open first reception in KUN/ }),
        );
        const reception = within(await surface.findByRole("region", { name: "Packet overview" }));
        await expect(await reception.findByText("A4705E", { exact: true })).toBeVisible();
        await expect(reception.getByText("Kaunas 1", { exact: true })).toBeVisible();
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
