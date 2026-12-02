import type { Meta, StoryObj } from "@storybook/react-vite";
import { useId, useState } from "react";
import { expect, within } from "storybook/test";
import { ChannelDirectoryItem } from "../../src/components/channels/channel-directory-item";
import { ChannelKindIcon } from "../../src/components/channels/channel-kind-icon";
import { ChannelMessageRow } from "../../src/components/channels/channel-message-row";
import {
    channels,
    iconSizes,
    kinds,
    longMessage,
    referenceTime,
    type Message,
} from "./channel-fixtures";
import "./channels.css";

function KindGallery() {
    return (
        <main className="story-channels">
            <header>
                <h1>Channel kind icons</h1>
                <p>Glyphs show how a channel is identified, not who can read its messages.</p>
            </header>
            <div className="channel-kind-gallery">
                {kinds.map(({ kind, label, description }) => (
                    <section
                        className="channel-kind-specimen"
                        key={kind}
                        aria-labelledby={`kind-${kind}`}
                    >
                        <h2 id={`kind-${kind}`}>{label}</h2>
                        <p>{description}</p>
                        {(["light", "dark"] as const).map((theme) => (
                            <figure
                                key={theme}
                                data-theme={theme}
                                aria-labelledby={`${kind}-${theme}`}
                            >
                                <figcaption id={`${kind}-${theme}`}>
                                    {theme === "light" ? "Light surface" : "Dark surface"}
                                </figcaption>
                                <ul className="channel-kind-sizes" role="list">
                                    {iconSizes.map((size) => (
                                        <li key={size}>
                                            <ChannelKindIcon kind={kind} size={size} />
                                            <code>{size}px</code>
                                        </li>
                                    ))}
                                </ul>
                            </figure>
                        ))}
                    </section>
                ))}
            </div>
        </main>
    );
}

function MessageRow({
    message,
    selected,
    onSelect,
    evidenceId,
}: {
    message: Message;
    selected: boolean;
    onSelect: () => void;
    evidenceId?: string;
}) {
    const { sender, arrival, text, packetObservers } = message;
    return (
        <ChannelMessageRow
            sender={sender}
            arrival={arrival}
            text={text}
            referenceTime={referenceTime}
            variants={packetObservers?.length}
            observers={packetObservers && new Set(packetObservers.flat()).size}
            selected={selected}
            onSelect={onSelect}
            evidenceId={evidenceId}
        />
    );
}

function ChannelBrowser({ initialChannel = "Field test" }: { initialChannel?: string }) {
    const [channel, setChannel] = useState(
        channels.find(({ name }) => name === initialChannel) ?? channels[2],
    );
    const [selected, setSelected] = useState<string | null>(null);
    const [expanded, setExpanded] = useState(false);
    const evidenceId = useId();

    return (
        <main className="story-channels">
            <header>
                <h1>Channel browser</h1>
                <p>
                    Packet variants and unique observers are separate counts. A message with
                    unavailable counts omits them.
                </p>
            </header>
            <div className="channel-story-grid">
                <section
                    className="channel-story-directory"
                    aria-labelledby="story-channel-directory"
                >
                    <h2 id="story-channel-directory">Directory</h2>
                    {channels.map((item) => (
                        <ChannelDirectoryItem
                            key={item.name}
                            name={item.name}
                            kind={item.kind}
                            latestArrival={item.messages.at(-1)?.arrival ?? null}
                            selected={item === channel}
                            onSelect={() => {
                                setChannel(item);
                                setSelected(null);
                            }}
                        />
                    ))}
                </section>
                <section aria-labelledby="story-channel-messages">
                    <h2 id="story-channel-messages">{channel.name} messages</h2>
                    {channel.messages.map((message) => (
                        <MessageRow
                            message={message}
                            key={message.arrival}
                            selected={selected === message.arrival}
                            onSelect={() =>
                                setSelected((current) =>
                                    current === message.arrival ? null : message.arrival,
                                )
                            }
                        />
                    ))}
                    {!channel.messages.length && (
                        <p className="channel-story-empty">No messages in this channel</p>
                    )}
                    <p
                        className="channel-story-status"
                        role="status"
                        aria-label="Message selection"
                    >
                        {selected ? "Message selected" : "No message selected"}
                    </p>
                </section>
            </div>
            <section className="channel-story-long" aria-labelledby="story-channel-long">
                <h2 id="story-channel-long">Long message with evidence</h2>
                <MessageRow
                    message={longMessage}
                    selected={expanded}
                    onSelect={() => setExpanded((current) => !current)}
                    evidenceId={evidenceId}
                />
                {expanded && (
                    <div className="channel-story-evidence" id={evidenceId}>
                        <p>Heard by Hill station and River station.</p>
                    </div>
                )}
            </section>
        </main>
    );
}

const meta = {
    title: "Channels/Channel Browser",
    component: ChannelBrowser,
    parameters: { layout: "padded" },
} satisfies Meta<typeof ChannelBrowser>;

export default meta;
type Story = StoryObj<typeof meta>;

export const DirectoryAndMessages: Story = {};
export const EmptyChannel: Story = { args: { initialChannel: "#off-grid" } };

export const ChannelKinds: Story = {
    render: () => <KindGallery />,
    play: async ({ canvasElement }) => {
        const main = within(within(canvasElement).getByRole("main"));
        for (const { label, glyph } of kinds) {
            const specimen = within(main.getByRole("region", { name: label }));
            for (const name of ["Light surface", "Dark surface"]) {
                const surface = within(specimen.getByRole("figure", { name }));
                const examples = surface.getAllByRole("listitem");
                await expect(examples).toHaveLength(3);
                for (const [index, size] of iconSizes.entries()) {
                    await expect(examples[index]).toHaveTextContent(`${size}px`);
                    const icon = examples[index].querySelector("svg");
                    await expect(icon).toHaveAttribute("data-glyph", glyph);
                    await expect(icon).toHaveAttribute("width", String(size));
                    await expect(icon).toHaveAttribute("height", String(size));
                    await expect(icon).toHaveAttribute("aria-hidden", "true");
                }
            }
        }
    },
};

export const InspectMessages: Story = {
    play: async ({ canvasElement, userEvent, step }) => {
        const main = within(within(canvasElement).getByRole("main"));
        const directory = within(main.getByRole("region", { name: "Directory" }));
        const browse = (name: string) =>
            directory.getByRole("button", {
                name: new RegExp(`^Browse ${name} (?:Arrived |No messages$)`),
            });
        const messages = (name: string) =>
            within(main.getByRole("region", { name: `${name} messages` }));
        const message = (name: string, sender: string) =>
            messages(name).getByRole("button", {
                name: new RegExp(`^Inspect message from ${sender}\\b`),
            });

        await step("Select and deselect a message with the keyboard", async () => {
            await expect(browse("Field test")).toHaveAttribute("aria-current", "true");
            await expect(browse("Field test")).toHaveAccessibleName(
                "Browse Field test Arrived 13:54 UTC",
            );
            const row = message("Field test", "Jonas");
            await expect(row).toHaveAccessibleName(
                "Inspect message from Jonas 1 variant · 1 observer 8m ago Antenna adjusted; the link looks much better now.",
            );
            await expect(row).toHaveAccessibleDescription("First arrived 2026-11-20T13:52:00.123Z");
            await expect(row.querySelector("time")).toHaveTextContent("8m ago");
            await expect(row.querySelector("time")).toHaveAttribute(
                "datetime",
                "2026-11-20T13:52:00.123Z",
            );
            await expect(row.querySelector("time")).toHaveAttribute(
                "title",
                "First arrived Fri, 20 Nov 2026 13:52:00 GMT",
            );
            const unknown = message("Field test", "Unknown sender");
            await expect(unknown).toHaveAccessibleName(
                "Inspect message from Unknown sender 6m ago Packet text stays text: <b>diagnostic</b>",
            );
            await expect(unknown.querySelector("b")).toBeNull();
            row.focus();
            await userEvent.keyboard("[Space]");
            await expect(row).toHaveAttribute("aria-pressed", "true");
            await expect(row).toHaveFocus();
            await expect(
                messages("Field test").getByRole("status", { name: "Message selection" }),
            ).toHaveTextContent(/^Message selected$/);
            await userEvent.keyboard("{Enter}");
            await expect(row).toHaveAttribute("aria-pressed", "false");
            await userEvent.keyboard("[Space]");
        });

        await step(
            "Change channels without carrying over the selection or duplicating observers",
            async () => {
                await userEvent.click(browse("Public"));
                await expect(browse("Field test")).not.toHaveAttribute("aria-current");
                await expect(browse("Public")).toHaveAttribute("aria-current", "true");
                await expect(
                    messages("Public").getByRole("status", { name: "Message selection" }),
                ).toHaveTextContent(/^No message selected$/);
                await expect(message("Public", "Ieva")).toHaveAccessibleName(
                    /^Inspect message from Ieva 2 variants · 1 observer /,
                );
                await userEvent.click(browse("#baltics"));
                await expect(message("#baltics", "Rūta")).toHaveAccessibleName(
                    /^Inspect message from Rūta 2 variants · 3 observers /,
                );
                await userEvent.click(browse("#off-grid"));
                await expect(browse("#off-grid")).toHaveAccessibleName(
                    "Browse #off-grid No messages",
                );
                await expect(
                    messages("#off-grid").getByText("No messages in this channel", { exact: true }),
                ).toBeVisible();
                await expect(messages("#off-grid").queryAllByRole("button")).toHaveLength(0);
                await userEvent.click(browse("Unidentified channel"));
                await expect(browse("Unidentified channel").querySelector("svg")).toHaveAttribute(
                    "data-glyph",
                    "circle-question-mark",
                );
                await expect(
                    messages("Unidentified channel").getByText("No messages in this channel", {
                        exact: true,
                    }),
                ).toBeVisible();
                await userEvent.click(browse("#off-grid"));
            },
        );

        await step(
            "Expand and collapse the evidence without changing channel selection",
            async () => {
                const section = within(
                    main.getByRole("region", { name: "Long message with evidence" }),
                );
                const row = section.getByRole("button", {
                    name: /^Inspect message from Kaunas \/ portable field station/,
                });
                await expect(row).toHaveAccessibleName(
                    /^Inspect message from Kaunas .* 1 variant · 2 observers .* Synthetic diagnostic token: [A-F0-9]+\s+End of diagnostic\.$/,
                );
                await expect(row).toHaveAttribute("aria-expanded", "false");
                await expect(row).not.toHaveAttribute("aria-pressed");
                await userEvent.click(row);
                await expect(row).toHaveAttribute("aria-expanded", "true");
                const evidence = section.getByText("Heard by Hill station and River station.", {
                    exact: true,
                });
                await expect(evidence).toBeVisible();
                await expect(row).toHaveAttribute("aria-controls", evidence.parentElement?.id);
                await expect(browse("#off-grid")).toHaveAttribute("aria-current", "true");
                await userEvent.keyboard("{Enter}");
                await expect(evidence).not.toBeInTheDocument();
                await expect(row).toHaveFocus();
            },
        );
    },
};
