import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, waitFor, within } from "storybook/test";
import {
    AdvertReceptionCard,
    EvidenceCardSkeleton,
    NeighborCard,
} from "../src/components/nodes/node-evidence-cards";
import { createTimestampFormatter } from "../src/components/ui/timestamp-format";
import "./node-evidence-cards.css";

const timestamp = createTimestampFormatter("Europe/Vilnius");
const reception = {
    id: "advert-1",
    regionCode: "VNO",
    arrivedAt: "2026-03-06T15:43:02Z",
    heardAt: "2026-03-06T15:43:01Z",
    snr: 8.5,
    rssi: -93,
    hops: 2,
};
const agent = createAgent();

function Cards({ expanded = false }: { expanded?: boolean }) {
    const [selection, setSelection] = useState("No selection");
    return (
        <main className="evidence-cards-story" data-expanded={expanded}>
            <h1>Neighbors</h1>
            <NeighborCard
                name="Hilltop"
                role="REPEATER"
                prefix="AE41"
                observations={12}
                outgoing={10}
                incoming={2}
                onSelect={() => setSelection("Hilltop")}
            />
            <NeighborCard
                name="North station"
                role="SENSOR"
                prefix="A1"
                observations={6}
                outgoing={6}
                incoming={0}
                onSelect={() => setSelection("North station")}
            />
            <NeighborCard
                name="Riverside relay"
                role="REPEATER"
                observations={2}
                outgoing={0}
                incoming={2}
                onSelect={() => setSelection("Riverside relay")}
            />
            <h2>Recent receptions</h2>
            <AdvertReceptionCard
                reception={reception}
                age="2m ago"
                timestamp={timestamp}
                expanded={expanded}
                link={
                    <a
                        href="#advert-1"
                        onClick={(event) => {
                            event.preventDefault();
                            setSelection("Advert 1");
                        }}
                    />
                }
            />
            <AdvertReceptionCard
                reception={{
                    ...reception,
                    id: "advert-2",
                    regionCode: null,
                    heardAt: null,
                    arrivedAt: "2026-03-06T15:38:02Z",
                    snr: 0,
                    rssi: null,
                    hops: 0,
                }}
                age="7m ago"
                timestamp={timestamp}
                expanded={expanded}
                link={
                    <a
                        href="#advert-2"
                        onClick={(event) => {
                            event.preventDefault();
                            setSelection("Advert 2");
                        }}
                    />
                }
            />
            <output aria-label="Selected evidence">{selection}</output>
        </main>
    );
}

const meta = { title: "Nodes/Evidence cards", parameters: { layout: "padded" } } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

export const Compact: Story = {
    render: () => <Cards />,
    play: async ({ canvasElement, userEvent }) => {
        const canvas = within(canvasElement);
        const status = canvas.getByRole("status", { name: "Selected evidence" });
        const arrows = canvas.getByRole("button", {
            name: "Bidirectional observations for Hilltop",
        });
        const paths = arrows.querySelectorAll("path");
        await expect(paths).toHaveLength(2);
        await expect(getComputedStyle(paths[0]).stroke).not.toEqual(
            getComputedStyle(paths[1]).stroke,
        );
        await expect(
            canvas.getByRole("button", { name: /^Outgoing observations/ }).querySelectorAll("path"),
        ).toHaveLength(1);
        await expect(
            canvas.getByRole("button", { name: /^Incoming observations/ }).querySelectorAll("path"),
        ).toHaveLength(1);
        await userEvent.click(arrows);
        await expect(await canvas.findByRole("tooltip")).toHaveTextContent(
            /Outgoing: 10.*Incoming: 2/,
        );
        await expect(status).toHaveTextContent("No selection");
        await userEvent.keyboard("{Escape}");
        await waitFor(() => expect(canvas.queryByRole("tooltip")).not.toBeInTheDocument());
        await userEvent.tab();
        await expect(
            canvas.getByRole("button", { name: /Hilltop.*12 direct observations/ }),
        ).toHaveFocus();
        await userEvent.keyboard("{Enter}");
        await expect(status).toHaveTextContent("Hilltop");
        const metric = canvas.getByRole("button", { name: "SNR 8.5 dB" });
        await userEvent.hover(metric);
        await expect(await canvas.findByRole("tooltip")).toHaveTextContent("Signal-to-noise ratio");
        await expect(status).toHaveTextContent("Hilltop");
        await userEvent.unhover(metric);
        await userEvent.click(canvas.getByRole("link", { name: /Advert VNO/ }));
        await expect(status).toHaveTextContent("Advert 1");
        await expect(canvas.getByRole("button", { name: "RSSI unknown" })).toHaveTextContent("—");
        await expect(canvas.getByRole("button", { name: "Hops 0" })).toHaveTextContent("0");
        await expect(canvasElement.querySelector("a button, button a, button button")).toBeNull();
    },
};

export const Expanded: Story = {
    globals: { theme: "dark" },
    render: () => <Cards expanded />,
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        await expect(canvas.getAllByText("Received", { exact: true })).toHaveLength(2);
        const station = agent
            .snapshot()
            .find((entry) => !entry.offPage && entry.label?.startsWith("North station"));
        if (!station) throw new Error("North station was not exposed to the UI SDK agent");
        const result = await agent.act({ steps: [{ ref: station.ref, action: "press" }] });
        await expect(result.ok, result.error?.message).toBe(true);
        await waitFor(() =>
            expect(canvas.getByRole("status", { name: "Selected evidence" })).toHaveTextContent(
                "North station",
            ),
        );
    },
};

export const Loading: Story = {
    render: () => (
        <main className="evidence-cards-story" aria-busy="true">
            <h1>Neighbors</h1>
            <EvidenceCardSkeleton kind="neighbor" />
            <EvidenceCardSkeleton kind="neighbor" />
            <h2>Recent receptions</h2>
            <EvidenceCardSkeleton kind="reception" />
            <EvidenceCardSkeleton kind="reception" />
        </main>
    ),
};

export const MinimumWidth: Story = {
    render: () => (
        <main style={{ inlineSize: "11.25rem" }}>
            <NeighborCard
                name="Žirmūnai 5"
                role="NONE"
                prefix="aa"
                observations={22}
                outgoing={12}
                incoming={10}
                link={<a href="#neighbor" />}
            />
            <AdvertReceptionCard
                reception={{ ...reception, snr: -12.25, rssi: -115, hops: 12 }}
                age="2m ago"
                timestamp={timestamp}
                link={<a href="#advert-1" />}
            />
        </main>
    ),
    play: async ({ canvasElement }) => {
        const values = canvasElement.querySelectorAll(".ks-observations, .node-metric strong");
        await expect(values).toHaveLength(4);
        for (const value of values) {
            const digits = document.createRange();
            digits.selectNodeContents(value.firstChild!);
            await expect(digits.getClientRects()).toHaveLength(1);
            await expect(digits.getBoundingClientRect().width).toBeLessThanOrEqual(
                value.parentElement!.clientWidth + 1,
            );
        }
        const main = within(canvasElement).getByRole("main");
        await expect(main.scrollWidth).toBeLessThanOrEqual(main.clientWidth);
    },
};
