import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { Button } from "@ui-sdk/react/button";
import { useId, useState } from "react";
import { expect, within } from "storybook/test";
import { ChannelKindIcon } from "../src/components/channels/channel-kind-icon";
import { MeshBrandMark } from "../src/components/mesh-brand-mark";
import { LiveStatusBadge } from "../src/components/ui/live-status-badge";
import "./shared-icons.css";

const channelKinds = [
    { kind: "public", label: "Public channel", description: "The standard Public channel." },
    {
        kind: "hashtag",
        label: "Hashtag channel",
        description: "Uses a shared key derived from the exact hashtag.",
    },
    {
        kind: "shared-key",
        label: "Shared-key channel",
        description: "Uses an explicitly supplied shared key.",
    },
    {
        kind: "unknown",
        label: "Unknown channel",
        description: "Fallback when the channel kind is unavailable.",
    },
] as const;
const surfaces = [
    { theme: "light", label: "Light surface" },
    { theme: "dark", label: "Dark surface" },
] as const;
const channelSizes = [16, 20, 24];
const markSizes = [16, 24, 48];
const agent = createAgent();

function ChannelIcons() {
    return (
        <main className="shared-icon-story">
            <h1>Channel kind icons</h1>
            <p>Icons identify the channel kind and key origin, not who can read its messages.</p>
            <div className="shared-icon-catalogue">
                {channelKinds.map(({ kind, label, description }) => (
                    <section key={kind} aria-label={label}>
                        <h2>{label}</h2>
                        <p>{description}</p>
                        <div className="shared-icon-surfaces">
                            {surfaces.map(({ theme, label }) => (
                                <figure
                                    key={theme}
                                    className="shared-icon-surface"
                                    data-theme={theme}
                                >
                                    <figcaption>{label}</figcaption>
                                    <ul className="shared-icon-samples">
                                        {channelSizes.map((size) => (
                                            <li key={size}>
                                                <ChannelKindIcon kind={kind} size={size} />
                                                <code>{size}px</code>
                                            </li>
                                        ))}
                                    </ul>
                                </figure>
                            ))}
                        </div>
                    </section>
                ))}
            </div>
        </main>
    );
}

function BrandIcons() {
    return (
        <main className="shared-icon-story">
            <h1>Mesh icon</h1>
            <p>The static Pulsas mark used in the header, shown at sample and actual icon sizes.</p>
            <div className="shared-icon-surfaces">
                {surfaces.map(({ theme, label }) => (
                    <figure key={theme} className="shared-icon-surface" data-theme={theme}>
                        <figcaption>{label}</figcaption>
                        <div className="shared-icon-mark">
                            <MeshBrandMark size={72} />
                        </div>
                        <ul className="shared-icon-samples" aria-label="Actual icon sizes">
                            {markSizes.map((size) => (
                                <li key={size}>
                                    <MeshBrandMark size={size} />
                                    <code>{size}px</code>
                                </li>
                            ))}
                        </ul>
                    </figure>
                ))}
            </div>
        </main>
    );
}

function StatusBadges({
    fixed = false,
    paused = false,
    controls = false,
}: {
    fixed?: boolean;
    paused?: boolean;
    controls?: boolean;
}) {
    const previewId = useId();
    const [fixturePaused, setFixturePaused] = useState<boolean>();
    const [staleSince] = useState(() => Date.now() - (fixed ? 12 * 60_000 : 0));
    const updatesPaused = fixed || (fixturePaused ?? paused);
    return (
        <main className="shared-icon-story">
            <h1>Live status badge</h1>
            <p>
                {fixed
                    ? "Both states are simulated. The elapsed example is fixed at twelve minutes."
                    : "Both states are simulated. The Stale timer counts from when this example opens."}
            </p>
            {controls && (
                <>
                    <Button
                        className="shared-icon-control"
                        aria-controls={previewId}
                        onClick={() => setFixturePaused(!updatesPaused)}
                    >
                        {updatesPaused ? "Resume badge updates" : "Pause badge updates"}
                    </Button>
                    <p className="ks-visually-hidden" role="status">
                        {fixturePaused === undefined
                            ? ""
                            : fixturePaused
                              ? "Badge updates paused."
                              : "Badge updates resumed."}
                    </p>
                </>
            )}
            <div id={previewId} className="shared-icon-surfaces">
                {surfaces.map(({ theme, label }) => (
                    <figure key={theme} className="shared-icon-surface" data-theme={theme}>
                        <figcaption>{label}</figcaption>
                        <ul className="shared-icon-badges">
                            <li>
                                <LiveStatusBadge state="live" paused={updatesPaused} />
                            </li>
                            <li>
                                <LiveStatusBadge
                                    state="stale"
                                    staleSince={staleSince}
                                    paused={updatesPaused}
                                />
                            </li>
                        </ul>
                    </figure>
                ))}
            </div>
        </main>
    );
}

const meta = {
    title: "Shared/Icons and Live Status",
    parameters: { layout: "padded" },
} satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

export const ChannelKinds: Story = {
    render: () => <ChannelIcons />,
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        for (const [name, glyph, parts] of [
            ["Public channel", "radio", "path,path,path,path,circle"],
            ["Hashtag channel", "hash", "line,line,line,line"],
            ["Shared-key channel", "lock", "rect,path"],
            ["Unknown channel", "circle-question-mark", "circle,path,path"],
        ]) {
            const section = within(canvas.getByRole("region", { name }));
            for (const surface of section.getAllByRole("figure")) {
                const icons = Array.from(surface.querySelectorAll("svg"));
                await expect(icons.map((icon) => icon.getAttribute("width"))).toEqual([
                    "16",
                    "20",
                    "24",
                ]);
                for (const icon of icons) {
                    await expect(icon).toHaveAttribute("data-glyph", glyph);
                    await expect(icon).toHaveAttribute("aria-hidden", "true");
                    await expect(
                        Array.from(icon.children, (node) => node.localName).join(","),
                    ).toBe(parts);
                }
            }
            await expect(section.getByText("Light surface")).toBeVisible();
            await expect(section.getByText("Dark surface")).toBeVisible();
            await expect(section.queryAllByRole("img")).toHaveLength(0);
        }
    },
};

export const MeshMark: Story = {
    render: () => <BrandIcons />,
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        await expect(canvas.getByText("Light surface")).toBeVisible();
        await expect(canvas.getByText("Dark surface")).toBeVisible();
        for (const surface of canvas.getAllByRole("figure")) {
            const marks = Array.from(surface.querySelectorAll("svg"));
            await expect(marks.map((mark) => mark.getAttribute("width"))).toEqual([
                "72",
                "16",
                "24",
                "48",
            ]);
            for (const mark of marks) {
                await expect(mark).toHaveAttribute("aria-hidden", "true");
                await expect(
                    Array.from(mark.querySelectorAll("path"), (path) => path.getAttribute("d")),
                ).toEqual(["M4 12 L12 4 L20 12", "M4 12 L12 20 L20 12", "M4 12 H20"]);
                await expect(mark.querySelectorAll("circle")).toHaveLength(4);
            }
        }
    },
};

export const FixedStatus: Story = {
    render: () => <StatusBadges fixed />,
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        await expect(canvas.getAllByText("Live", { exact: true })).toHaveLength(2);
        for (const timer of canvas.getAllByRole("timer", { name: "for 12 minutes" })) {
            await expect(timer).toHaveTextContent("12m");
            await expect(timer).toHaveAttribute("aria-live", "off");
            await expect(timer).toHaveAttribute("datetime", "PT12M");
        }
    },
};

export const UpdatingStatus: StoryObj<{ paused: boolean }> = {
    args: { paused: false },
    argTypes: { paused: { name: "Pause badge updates", control: "boolean" } },
    render: ({ paused }) => <StatusBadges paused={paused} />,
};

export const StatusInteraction: Story = { tags: ["!dev"], render: () => <StatusBadges controls /> };

export const PauseUpdatesWithAgent: Story = {
    ...StatusInteraction,
    tags: ["!dev"],
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        await expect(
            agent
                .snapshot()
                .some(({ label, offPage }) => label === "Pause badge updates" && !offPage),
        ).toBe(true);
        const result = await agent.act({
            steps: [{ ref: "Pause badge updates", action: "press" }],
        });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(
            await canvas.findByRole("button", { name: "Resume badge updates" }),
        ).toBeVisible();
        await expect(canvas.getByRole("status")).toHaveTextContent("Badge updates paused.");
    },
};
