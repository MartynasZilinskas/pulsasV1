import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, waitFor, within } from "storybook/test";
import {
    PacketSummaryContent,
    type PacketSummary,
} from "../../src/components/packets/packet-summary";
import {
    PacketTypeBadge,
    type PacketTypeCode,
} from "../../src/components/packets/packet-type-badge";
import { packetTypeAppearance } from "../../src/components/packets/packet-type-palette";
import { RouteBadge, type RouteKind } from "../../src/components/packets/route-badge";
import { packetTypes } from "../../src/receptions/packet-data";
import "./packet-evidence.css";

const packetVariants = [
    ["0x00", "Request", "arrow-up-right"],
    ["0x01", "Response", "arrow-down-left"],
    ["0x02", "Text", "message-square"],
    ["0x03", "Ack", "check"],
    ["0x04", "Advert", "radio"],
    ["0x05", "Text", "users"],
    ["0x06", "Data", "users"],
    ["0x07", "Anon req", "arrow-up-right"],
    ["0x08", "Path", "route"],
    ["0x09", "Trace", "waypoints"],
    ["0x0A", "Multipart", "layers"],
    ["0x0B", "Control", "settings-2"],
    ["0x0C", "Rsv 0xC", "circle-dashed"],
    ["0x0D", "Rsv 0xD", "circle-dashed"],
    ["0x0E", "Rsv 0xE", "circle-dashed"],
    ["0x0F", "Custom", "braces"],
    [undefined, "???", "circle-question-mark"],
] as const satisfies readonly [PacketTypeCode | undefined, string, string][];

const routes = [
    ["direct", "Direct", undefined, "circle,path,circle"],
    ["flood", "Flood", undefined, "rect,rect,rect,path,path"],
    ["transportDirect", "T·Direct", undefined, "circle,path,circle"],
    ["transportFlood", "T·Flood", undefined, "rect,rect,rect,path,path"],
    ["unavailable", "???", undefined, "circle,path,path"],
    ["transportDirect", "T·Direct #vno", "#vno", "circle,path,circle"],
    ["transportFlood", "T·Flood #baltics", "#baltics", "rect,rect,rect,path,path"],
] as const satisfies readonly [RouteKind, string, string | undefined, string][];

const samplePackets = [
    { type: "0x04", summary: { role: "REPEATER", name: "Hilltop" } },
    { type: "0x02", summary: "Source a1 · Destination b2" },
    { type: "0x07", summary: "Destination b2" },
    { type: "0x0C", summary: "" },
] as const satisfies readonly { type: PacketTypeCode; summary: PacketSummary }[];

const presentations = [
    { id: "icons", label: "Icon + text", icons: true },
    { id: "text", label: "Text only", icons: false },
] as const;

function BadgeGallery() {
    return (
        <main className="story-packet-evidence">
            <header>
                <h1>Packet badges</h1>
                <p>
                    Compact labels identify packet types and transport. Hover, focus or tap a badge
                    for details.
                </p>
            </header>
            <section aria-labelledby="evidence-types-heading">
                <h2 id="evidence-types-heading">Packet type</h2>
                <div className="evidence-badge-columns">
                    {presentations.map(({ id, label, icons }) => (
                        <section
                            className="evidence-badge-panel"
                            aria-labelledby={`evidence-type-${id}`}
                            key={id}
                        >
                            <h3 id={`evidence-type-${id}`}>{label}</h3>
                            <ul className="evidence-badge-list" role="list">
                                {packetVariants.map(([code]) => (
                                    <li key={code ?? "unavailable"}>
                                        <PacketTypeBadge code={code} icons={icons} />
                                    </li>
                                ))}
                            </ul>
                            <table>
                                <caption>{label} · sample packets</caption>
                                <thead>
                                    <tr>
                                        <th scope="col">Type</th>
                                        <th scope="col">Summary</th>
                                    </tr>
                                </thead>
                                <tbody>
                                    {samplePackets.map(({ type, summary }) => (
                                        <tr key={type}>
                                            <td>
                                                <PacketTypeBadge code={type} icons={icons} />
                                            </td>
                                            <td>
                                                <PacketSummaryContent summary={summary} />
                                            </td>
                                        </tr>
                                    ))}
                                </tbody>
                            </table>
                        </section>
                    ))}
                </div>
            </section>
            <section className="evidence-badge-panel" aria-labelledby="evidence-route-heading">
                <h2 id="evidence-route-heading">Route</h2>
                <ul className="evidence-badge-list" role="list" aria-label="Transport badges">
                    {routes.map(([route, label, scope]) => (
                        <li key={label}>
                            <RouteBadge route={route} scope={scope} />
                        </li>
                    ))}
                </ul>
            </section>
            <section className="evidence-badge-panel" aria-labelledby="evidence-passive-heading">
                <h2 id="evidence-passive-heading">Passive labels</h2>
                <ul className="evidence-badge-list" role="list">
                    <li>
                        <PacketTypeBadge code="0x05" passive />
                    </li>
                    <li>
                        <PacketTypeBadge passive />
                    </li>
                    <li>
                        <RouteBadge route="transportFlood" scope="#baltics" passive />
                    </li>
                    <li>
                        <RouteBadge route="unavailable" passive />
                    </li>
                </ul>
            </section>
        </main>
    );
}

const meta = {
    title: "Packet Evidence/Badges",
    component: BadgeGallery,
    parameters: { layout: "padded" },
} satisfies Meta<typeof BadgeGallery>;
export default meta;
type Story = StoryObj<typeof meta>;

export const PacketTypePalette: Story = {
    render: () => (
        <main className="story-packet-evidence">
            <header>
                <h1>Packet type palette</h1>
                <p>Compare each histogram label with its packet badge.</p>
            </header>
            <table className="evidence-palette-table" aria-label="Packet type colors">
                <thead>
                    <tr>
                        <th scope="col">Histogram label</th>
                        <th scope="col">Badge</th>
                    </tr>
                </thead>
                <tbody>
                    {packetVariants.map(([code]) => {
                        const { histogramColor } = packetTypeAppearance(code ?? "unavailable");
                        return (
                            <tr key={code ?? "unavailable"}>
                                <th scope="row">
                                    <span className="evidence-palette-label">
                                        <span
                                            className="evidence-palette-swatch"
                                            style={{ backgroundColor: histogramColor }}
                                            aria-hidden="true"
                                        />
                                        <span>{code ? packetTypes[code][1] : "Unavailable"}</span>
                                    </span>
                                </th>
                                <td>
                                    <PacketTypeBadge code={code} passive />
                                </td>
                            </tr>
                        );
                    })}
                </tbody>
            </table>
        </main>
    ),
};

export const CompactLabels: Story = {
    play: async ({ canvasElement, step }) => {
        const main = within(within(canvasElement).getByRole("main"));
        await step("Keep compact protocol labels in both presentations and rows", async () => {
            for (const { label, icons } of presentations) {
                const panel = within(main.getByRole("region", { name: label }));
                const items = within(panel.getByRole("list")).getAllByRole("listitem");
                await expect(items).toHaveLength(17);
                for (const [index, [code, text, glyph]] of packetVariants.entries()) {
                    const button = within(items[index]).getByRole("button", {
                        name: code ? text : "??? (unavailable)",
                    });
                    await expect(button).toHaveTextContent(text);
                    const icon = button.querySelector("svg");
                    if (icons) {
                        await expect(icon).toHaveAttribute("data-glyph", glyph);
                        await expect(icon).toHaveAttribute("aria-hidden", "true");
                    } else await expect(icon).toBeNull();
                }
                const table = panel.getByRole("table", { name: `${label} · sample packets` });
                const compactRows = within(table).getAllByRole("button");
                await expect(compactRows.map((button) => button.textContent)).toEqual([
                    "Advert",
                    "Text",
                    "Anon req",
                    "Rsv 0xC",
                ]);
                await expect(
                    [...table.querySelectorAll("tbody td:last-child")].map(
                        (cell) => cell.textContent,
                    ),
                ).toEqual(["Repeater Hilltop", "Source a1 · Destination b2", "Destination b2", ""]);
                await expect(table.querySelector(".ks-role-badge")).toHaveTextContent("Repeater");
            }
        });
        await step("Keep legacy route glyphs and provide readable passive labels", async () => {
            const badges = within(main.getByRole("list", { name: "Transport badges" }));
            await expect(badges.getAllByRole("listitem")).toHaveLength(7);
            for (const [route, label, , shape] of routes) {
                const badge = badges.getByRole("button", {
                    name: route === "unavailable" ? "??? (unavailable)" : label,
                });
                await expect(badge).toHaveTextContent(label);
                const icon = badge.querySelector("svg");
                await expect(icon).toHaveAttribute("aria-hidden", "true");
                await expect([...icon!.children].map((part) => part.localName).join(",")).toBe(
                    shape,
                );
            }
            const passive = within(main.getByRole("region", { name: "Passive labels" }));
            await expect(passive.queryAllByRole("button")).toHaveLength(0);
            await expect(passive.getAllByRole("listitem").map((item) => item.textContent)).toEqual([
                "Text",
                "Unavailable",
                "T·Flood #baltics",
                "Unavailable",
            ]);
        });
    },
};

export const BadgeExplanations: Story = {
    play: async ({ canvasElement, userEvent }) => {
        const main = within(within(canvasElement).getByRole("main"));
        const gallery = within(main.getByRole("region", { name: "Icon + text" }));
        const items = within(gallery.getByRole("list")).getAllByRole("listitem");
        within(items[4]).getByRole("button", { name: "Advert" }).focus();
        await userEvent.tab();
        const groupText = within(items[5]).getByRole("button", { name: "Text" });
        await expect(groupText).toHaveFocus();
        await expect(await gallery.findByRole("tooltip")).toHaveTextContent(
            "GRP_TXT · Group text message (0x05)",
        );
        await userEvent.keyboard("{Escape}");
        await waitFor(() => expect(gallery.queryByRole("tooltip")).not.toBeInTheDocument());
        await expect(groupText).toHaveFocus();

        const route = within(main.getByRole("region", { name: "Route" }));
        const scoped = route.getByRole("button", { name: "T·Flood #baltics" });
        await userEvent.hover(scoped);
        await expect(await route.findByRole("tooltip")).toHaveTextContent(
            "Transport flood · Spreads through the mesh. Scope: #baltics",
        );
        await userEvent.unhover(scoped);
        await waitFor(() => expect(route.queryByRole("tooltip")).not.toBeInTheDocument());
    },
};
