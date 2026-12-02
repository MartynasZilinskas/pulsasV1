import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, waitFor, within } from "storybook/test";
import {
    PacketPathChain,
    type PacketPathIndicator,
    type PacketPathSelection,
} from "../../src/components/packets/packet-path-chain";
import { comparisonHops, densityPaths, indicators, shortPath } from "./path-fixtures";
import "./packet-evidence.css";

function PathFixture({
    example = "inspection",
    indicator,
}: {
    example?: "inspection" | "density" | "comparison";
    indicator: PacketPathIndicator;
}) {
    const [selection, setSelection] = useState("");
    const onSelect = ({ hop, hopNumber, candidate }: PacketPathSelection) =>
        setSelection(`Selected ${candidate.name} for hop ${hopNumber} (${hop.prefix}).`);

    return (
        <main className="story-packet-evidence">
            <header>
                <h1>Packet path chains</h1>
                <p>
                    Prefixes are observations, not verified node identities. Open a hop to inspect
                    the candidates that match it.
                </p>
            </header>
            {example === "comparison" ? (
                <section className="evidence-path-comparison" aria-labelledby="evidence-compare">
                    <h2 id="evidence-compare">Compare indicators</h2>
                    <p>
                        Green marks strong evidence, amber weak evidence only, and a dashed outline
                        no candidates. Up to three marks show alternatives, weak first; +N counts
                        all alternatives.
                    </p>
                    <div className="evidence-path-board">
                        {indicators.map(({ value, label }) => (
                            <div className="evidence-path-row" key={value}>
                                <h3>{label}</h3>
                                <PacketPathChain
                                    hops={comparisonHops}
                                    indicator={value}
                                    label={label}
                                    onSelect={onSelect}
                                />
                            </div>
                        ))}
                    </div>
                </section>
            ) : (
                <div className="evidence-path-board">
                    <div className="evidence-path-row">
                        <h2>
                            Short path{" "}
                            <span className="evidence-path-state">· 1-byte prefixes · 3 hops</span>
                        </h2>
                        <PacketPathChain
                            hops={shortPath}
                            indicator={indicator}
                            label="Short path"
                            onSelect={onSelect}
                        />
                    </div>
                    {example === "density" && (
                        <>
                            {densityPaths.map(({ label, hops }) => (
                                <div className="evidence-path-row" key={label}>
                                    <h2>{label}</h2>
                                    <PacketPathChain
                                        hops={hops}
                                        indicator={indicator}
                                        label={label}
                                        onSelect={onSelect}
                                    />
                                </div>
                            ))}
                            <div className="evidence-path-row">
                                <h2>Reserved prefix width</h2>
                                <p>No hops supplied</p>
                            </div>
                        </>
                    )}
                </div>
            )}
            <p
                className="evidence-path-status"
                role="status"
                aria-label="Packet path selection"
                aria-atomic="true"
            >
                {selection}
            </p>
        </main>
    );
}

const meta = {
    title: "Packet Evidence/Path Chains",
    component: PathFixture,
    parameters: { layout: "padded" },
    args: { indicator: "count-horizontal" },
    argTypes: {
        example: { table: { disable: true } },
        indicator: {
            name: "Indicator variant",
            description: "Appearance of the candidate indicator on each hop.",
            options: indicators.map(({ value }) => value),
            control: {
                type: "select",
                labels: Object.fromEntries(indicators.map(({ value, label }) => [value, label])),
            },
        },
    },
} satisfies Meta<typeof PathFixture>;
export default meta;
type Story = StoryObj<typeof meta>;
const fixedIndicator = { indicator: { table: { disable: true } } } as const;

export const IndicatorComparison: Story = {
    args: { example: "comparison" },
    argTypes: fixedIndicator,
};

export const CompareIndicators: Story = {
    args: { example: "comparison" },
    argTypes: fixedIndicator,
    play: async ({ canvasElement, userEvent }) => {
        const main = within(within(canvasElement).getByRole("main"));
        const comparison = within(main.getByRole("region", { name: "Compare indicators" }));
        const expected = [
            ["AA", "Resolved", "1 candidate", "1 strong · 0 weak", "green"],
            ["AB", "Ambiguous", "2 candidates", "1 strong · 1 weak", "green"],
            ["AC", "Ambiguous", "3 candidates", "1 strong · 2 weak", "green"],
            ["AD", "Ambiguous", "4 candidates", "1 strong · 3 weak", "green"],
            ["AE", "Ambiguous", "7 candidates", "1 strong · 6 weak", "green"],
            ["AF", "Ambiguous", "3 candidates", "0 strong · 3 weak", "amber"],
            ["B0", "Missing", "0 candidates", "0 strong · 0 weak", "neutral"],
            ["B1", "Ambiguous", "4 candidates", "3 strong · 1 weak", "green"],
            ["B2", "Tentative", "1 candidate", "0 strong · 1 weak", "amber"],
        ] as const;
        for (const { value, label } of indicators) {
            const list = within(comparison.getByRole("list", { name: label }));
            await expect(list.getAllByRole("button")).toHaveLength(expected.length);
            for (const [index, [prefix, state, count, details, tone]] of expected.entries()) {
                const hop = list.getByRole("button", {
                    name: new RegExp(`^Inspect hop ${index + 1}: ${prefix}\\b`),
                });
                const alternatives = parseInt(count, 10) - 1;
                const countLabel =
                    value.startsWith("count") && alternatives > 0 ? ` +${alternatives}` : "";
                await expect(hop).toHaveAccessibleName(
                    `Inspect hop ${index + 1}: ${prefix}${countLabel}, ${state}, ${count} · ${label}`,
                );
                await expect(hop).toHaveAttribute("data-indicator", value);
                await expect(hop).toHaveAttribute("data-tone", tone);
                await expect(hop).toHaveAccessibleDescription(details);
                await expect(hop.querySelector("code")).toHaveTextContent(prefix);
            }
            const many = list.getByRole("button", { name: /^Inspect hop 5: AE\b/ });
            if (value === "count" || value === "count-horizontal")
                await expect(many.querySelector(".ks-hop-count")).toHaveTextContent("+6");
            else if (value === "ambiguity")
                await expect(many.querySelector(".ks-hop-marks")).toHaveTextContent("≋");
            else {
                await expect(many.querySelectorAll('[data-confidence="weak"]')).toHaveLength(3);
                const mixed = list.getByRole("button", { name: /^Inspect hop 8: B1,/ });
                await expect(
                    [...mixed.querySelectorAll("[data-confidence]")].map((mark) =>
                        mark.getAttribute("data-confidence"),
                    ),
                ).toEqual(["weak", "strong", "strong"]);
            }
        }
        const longHop = within(comparison.getByRole("list", { name: "Edge dots" })).getByRole(
            "button",
            { name: /^Inspect hop 5: AE,/ },
        );
        longHop.focus();
        await userEvent.keyboard("{Enter}");
        const popup = within(await main.findByRole("dialog", { name: "Hop 5 · AE" }));
        await expect(popup.getByText("1 strong · 6 weak", { exact: true })).toBeVisible();
        await expect(popup.getAllByRole("listitem")).toHaveLength(7);
        await userEvent.click(popup.getByRole("button", { name: "Close" }));
        await waitFor(() =>
            expect(main.queryByRole("dialog", { name: "Hop 5 · AE" })).not.toBeInTheDocument(),
        );
        await expect(longHop).toHaveFocus();
    },
};

export const DensePaths: Story = {
    args: { example: "density" },
    play: async ({ args, canvasElement }) => {
        const main = within(within(canvasElement).getByRole("main"));
        for (const [bytes, count] of [
            [1, 64],
            [2, 32],
            [3, 16],
        ]) {
            const path = within(
                main.getByRole("list", { name: `${bytes}-byte prefixes, ${count} hops` }),
            );
            await expect(path.getAllByRole("button")).toHaveLength(count);
            await expect(path.getAllByRole("button")[0].querySelector("code")).toHaveTextContent(
                "AA".repeat(bytes),
            );
        }
        await expect(main.getByText("No hops supplied", { exact: true })).toBeVisible();
        const allHops = main.getAllByRole("button", { name: /^Inspect hop / });
        await expect(allHops).toHaveLength(115);
        await expect(allHops.map((hop) => hop.getAttribute("data-indicator"))).toEqual(
            Array(115).fill(args.indicator),
        );
    },
};

export const CandidateInspection: Story = {};

export const OpenCandidateEvidence: Story = {
    argTypes: fixedIndicator,
    play: async ({ canvasElement, userEvent }) => {
        const main = within(within(canvasElement).getByRole("main"));
        const path = within(main.getByRole("list", { name: "Short path" }));
        await userEvent.click(path.getByRole("button", { name: /^Inspect hop 2: B4\b/ }));
        const dialog = within(await main.findByRole("dialog", { name: "Hop 2 · B4" }));
        await expect(
            dialog.getByRole("button", { name: /^Select North relay\b/ }),
        ).toHaveAccessibleName(
            "Select North relay Strong B40000..000001 Prefix match · Neighbor support",
        );
        const weak = dialog.getByRole("button", { name: /^Select Riverside relay\b/ });
        await expect(weak).toHaveAccessibleName(
            "Select Riverside relay Weak B40000..000002 Prefix match only",
        );
        await expect(weak).toHaveAccessibleDescription(`Full public key: B4${"0".repeat(60)}02`);
    },
};

export const OpenSharedCandidateEvidence: Story = {
    args: { example: "comparison" },
    argTypes: fixedIndicator,
    play: async ({ canvasElement, userEvent }) => {
        const main = within(within(canvasElement).getByRole("main"));
        const path = within(main.getByRole("list", { name: "Edge dots" }));
        const hop = path.getByRole("button", { name: /^Inspect hop 5: AE\b/ });
        hop.focus();
        await userEvent.keyboard("{Enter}");
        const dialog = within(await main.findByRole("dialog", { name: "Hop 5 · AE" }));
        const first = dialog.getByRole("button", { name: /^Select Candidate 1\b/ });
        await expect(first).toHaveFocus();
        await expect(first).toHaveAccessibleName(
            "Select Candidate 1 Strong AE0000..000001 Prefix match · Neighbor support",
        );
        await expect(first).toHaveAccessibleDescription(`Full public key: AE${"0".repeat(60)}01`);
    },
};

export const KeyboardInspection: Story = {
    argTypes: fixedIndicator,
    play: async ({ canvasElement, userEvent, step }) => {
        const main = within(within(canvasElement).getByRole("main"));
        const path = within(main.getByRole("list", { name: "Short path" }));
        const ambiguous = path.getByRole("button", {
            name: "Inspect hop 2: B4 +1, Ambiguous, 2 candidates",
        });
        const missing = path.getByRole("button", {
            name: "Inspect hop 3: E7, Missing, 0 candidates",
        });
        const status = main.getByRole("status", { name: "Packet path selection" });
        const inspector = { name: "Hop 2 · B4" };

        await step("Escape closes without making a selection", async () => {
            ambiguous.focus();
            await userEvent.keyboard("{Enter}");
            const dialog = await main.findByRole("dialog", inspector);
            await expect(dialog).toHaveAccessibleDescription("1 strong · 1 weak");
            await userEvent.keyboard("{Escape}");
            await waitFor(() =>
                expect(main.queryByRole("dialog", inspector)).not.toBeInTheDocument(),
            );
            await expect(ambiguous).toHaveFocus();
            await expect(status).toBeEmptyDOMElement();
        });

        await step("Tab to a candidate and return focus after selecting it", async () => {
            await userEvent.keyboard("[Space]");
            const dialog = within(await main.findByRole("dialog", inspector));
            const strong = dialog.getByRole("button", { name: /^Select North relay\b/ });
            const weak = dialog.getByRole("button", { name: /^Select Riverside relay\b/ });
            await expect(strong).toHaveFocus();
            await expect(weak).toHaveAccessibleDescription(/^Full public key: B4[0-9A-F]{60}02$/);
            await expect(weak.querySelector("code")).toHaveTextContent("B40000..000002");
            await userEvent.tab();
            await expect(weak).toHaveFocus();
            await userEvent.keyboard("{Enter}");
            await waitFor(() =>
                expect(main.queryByRole("dialog", inspector)).not.toBeInTheDocument(),
            );
            await expect(ambiguous).toHaveFocus();
            await expect(status).toHaveTextContent(/^Selected Riverside relay for hop 2 \(B4\)\.$/);
        });

        await step("An unresolved prefix has nothing to select", async () => {
            await userEvent.tab();
            await expect(missing).toHaveFocus();
            await userEvent.keyboard("{Enter}");
            const unresolved = { name: "Hop 3 · E7" };
            const dialog = within(await main.findByRole("dialog", unresolved));
            await expect(
                dialog.getByText("No candidates for this prefix.", { exact: true }),
            ).toBeVisible();
            await expect(dialog.getAllByRole("button")).toHaveLength(1);
            await expect(dialog.getByRole("button", { name: "Close" })).toHaveFocus();
            await userEvent.keyboard("{Enter}");
            await waitFor(() =>
                expect(main.queryByRole("dialog", unresolved)).not.toBeInTheDocument(),
            );
            await expect(missing).toHaveFocus();
            await expect(status).toHaveTextContent(/^Selected Riverside relay for hop 2 \(B4\)\.$/);
        });
    },
};

export const AgentInspection: Story = {
    args: { indicator: "corner" },
    argTypes: fixedIndicator,
    play: async ({ canvasElement, mount }) => {
        const agent = createAgent();
        await mount();
        const main = within(within(canvasElement).getByRole("main"));
        const hops = await agent.query({ text: "B4", kind: "popover" });
        const name = "Inspect hop 2: B4, Ambiguous, 2 candidates";
        const hop = Array.isArray(hops) && hops.find((entry) => entry.label === name);
        if (!hop) throw new Error("Agent cannot find the ambiguous B4 hop");
        await expect(main.getByRole("button", { name })).toHaveAttribute(
            "data-indicator",
            "corner",
        );
        const opened = await agent.act({
            steps: [{ ref: hop.ref, action: "setOpen", args: [true] }],
        });
        await expect(opened.ok, opened.error?.message).toBe(true);
        const inspector = { name: "Hop 2 · B4" };
        await expect(await main.findByRole("dialog", inspector)).toBeVisible();
        const selected = await agent.act({
            steps: [{ ref: hop.ref, action: "press", args: ["Riverside relay"] }],
        });
        await expect(selected.ok, selected.error?.message).toBe(true);
        await waitFor(() => expect(main.queryByRole("dialog", inspector)).not.toBeInTheDocument());
        await expect(main.getByRole("status", { name: "Packet path selection" })).toHaveTextContent(
            /^Selected Riverside relay for hop 2 \(B4\)\.$/,
        );
    },
};
