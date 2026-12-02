import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, within } from "storybook/test";
import { PacketTypeBadge, type PacketTypeCode } from "../src/components/packets/packet-type-badge";
import {
    SearchableMultiSelect,
    type SearchableMultiSelectOption,
} from "../src/components/ui/searchable-multi-select";

const packetTypes: readonly SearchableMultiSelectOption<PacketTypeCode>[] = [
    { value: "0x04", label: "Advert" },
    { value: "0x02", label: "Text" },
    { value: "0x05", label: "Group text" },
    { value: "0x03", label: "Ack" },
    { value: "0x09", label: "Trace" },
    { value: "0x00", label: "Request" },
    { value: "0x01", label: "Response" },
    { value: "0x08", label: "Path" },
    { value: "0x0B", label: "Control" },
];

const scopes = [
    { value: "#baltics", label: "#baltics" },
    { value: "unscoped", label: "No scope" },
] as const satisfies readonly SearchableMultiSelectOption[];

function PacketFiltersFixture() {
    const [packetType, setPacketType] = useState<readonly PacketTypeCode[]>(["0x04"]);
    const [scope, setScope] = useState<readonly (typeof scopes)[number]["value"][]>(["#baltics"]);

    return (
        <main style={{ maxInlineSize: "44rem", font: "0.875rem/1.4 var(--ks-sans)" }}>
            <h1 style={{ margin: 0, fontSize: "1.25rem" }}>Packet filters</h1>
            <p style={{ marginBlock: "0.25rem 1rem", color: "var(--ks-muted)" }}>
                Search to narrow the choices. Use Only to select one option in that filter.
            </p>
            <div
                style={{
                    display: "grid",
                    gridTemplateColumns: "repeat(auto-fit, minmax(min(100%, 18rem), 1fr))",
                    gap: "1rem",
                }}
            >
                <div>
                    <h2 style={{ marginBlock: "0 0.375rem", fontSize: "inherit" }}>Packet type</h2>
                    <SearchableMultiSelect
                        label="Packet type options"
                        searchLabel="Search packet type"
                        options={packetTypes}
                        value={packetType}
                        onValueChange={setPacketType}
                        renderOptionLabel={({ value }) => <PacketTypeBadge code={value} passive />}
                    />
                </div>
                <div>
                    <h2 style={{ marginBlock: "0 0.375rem", fontSize: "inherit" }}>Scope</h2>
                    <SearchableMultiSelect
                        label="Scope options"
                        searchLabel="Search scope"
                        options={scopes}
                        value={scope}
                        onValueChange={setScope}
                    />
                </div>
            </div>
        </main>
    );
}

const meta = {
    title: "Packets/Searchable Multi-select",
    component: PacketFiltersFixture,
    parameters: { layout: "padded" },
} satisfies Meta<typeof PacketFiltersFixture>;

export default meta;

type Story = StoryObj<typeof meta>;

export const PacketFilters: Story = {};

export const KeyboardInteraction: Story = {
    play: async ({ canvasElement, userEvent, step }) => {
        const canvas = within(canvasElement);
        const packetTypeGroup = within(canvas.getByRole("group", { name: "Packet type options" }));
        const scopeGroup = within(canvas.getByRole("group", { name: "Scope options" }));
        const search = packetTypeGroup.getByRole("searchbox", { name: "Search packet type" });
        const scopeSearch = scopeGroup.getByRole("searchbox", { name: "Search scope" });
        const noScope = scopeGroup.getByRole("checkbox", { name: "No scope" });
        const choice = (name: string) => packetTypeGroup.getByRole("checkbox", { name });

        await step("Search without losing hidden selections", async () => {
            await expect(choice("Advert")).toBeChecked();
            await userEvent.click(search);
            await userEvent.keyboard(" TeXT ");
            await expect(
                packetTypeGroup.queryByRole("checkbox", { name: "Advert" }),
            ).not.toBeInTheDocument();
            await expect(choice("Group text")).toBeVisible();

            await userEvent.tab();
            await expect(choice("Text")).toHaveFocus();
            await userEvent.keyboard("[Space]");
            await expect(choice("Text")).toBeChecked();
            await expect(choice("Text")).toHaveFocus();
            await userEvent.tab({ shift: true });
            await expect(search).toHaveFocus();
            await expect(search).toHaveValue(" TeXT ");
            await userEvent.clear(search);
            await expect(choice("Advert")).toBeChecked();
            await expect(choice("Text")).toBeChecked();
        });

        await step("Use Only without changing the other filter", async () => {
            await userEvent.click(noScope);
            await expect(noScope).toBeChecked();
            await userEvent.click(search);
            await userEvent.keyboard("group text");
            await userEvent.tab();
            await expect(choice("Group text")).toHaveFocus();
            await userEvent.tab();
            const only = packetTypeGroup.getByRole("button", { name: "Only Group text" });
            await expect(only).toHaveFocus();
            await expect(only).toBeVisible();
            await expect(only).toHaveStyle({ opacity: "1" });
            await userEvent.keyboard("{Enter}");
            await expect(only).toHaveFocus();
            await expect(choice("Group text")).toBeChecked();
            await expect(search).toHaveValue("group text");
            await expect(scopeGroup.getByRole("checkbox", { name: "#baltics" })).toBeChecked();
            await expect(noScope).toBeChecked();

            await userEvent.tab();
            await expect(scopeSearch).toHaveFocus();
            await expect(scopeSearch).toHaveValue("");
            await userEvent.tab({ shift: true });
            await expect(only).toHaveFocus();
        });

        await step("Keep focus on search when there are no matches", async () => {
            await userEvent.click(search);
            await userEvent.clear(search);
            await userEvent.keyboard("no matching packet type");
            await expect(search).toHaveFocus();
            await expect(packetTypeGroup.getByRole("status")).toHaveTextContent(
                "No matching options.",
            );
            await expect(packetTypeGroup.queryAllByRole("checkbox")).toHaveLength(0);
            await userEvent.tab();
            await expect(scopeSearch).toHaveFocus();
            await userEvent.tab({ shift: true });
            await expect(search).toHaveFocus();
            await userEvent.clear(search);

            await expect(choice("Group text")).toBeChecked();
            await expect(choice("Advert")).not.toBeChecked();
            await expect(choice("Text")).not.toBeChecked();
            await expect(packetTypeGroup.queryByRole("status")).not.toBeInTheDocument();
        });
    },
};

export const AgentInteraction: Story = {
    play: async ({ canvasElement }) => {
        const agent = createAgent();
        const result = await agent.act({
            steps: [
                { ref: "Search packet type", action: "setValue", args: ["trace"] },
                { ref: "Only Trace", action: "press" },
                { ref: "Search packet type", action: "setValue", args: [""] },
            ],
        });
        await expect(result.ok, result.ok ? undefined : result.error?.message).toBe(true);
        const types = within(
            within(canvasElement).getByRole("group", { name: "Packet type options" }),
        );
        await expect(types.getByRole("checkbox", { name: "Trace" })).toBeChecked();
        await expect(types.getByRole("checkbox", { name: "Advert" })).not.toBeChecked();
    },
};
