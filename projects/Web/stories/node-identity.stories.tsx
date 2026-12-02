import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { Checkbox, CheckboxIndicator } from "@ui-sdk/react/checkbox";
import {
    Select,
    SelectContent,
    SelectItem,
    SelectItemIndicator,
    SelectLabel,
    SelectTrigger,
    SelectValue,
} from "@ui-sdk/react/select";
import { useState, type ReactNode } from "react";
import { expect, waitFor, within } from "storybook/test";
import { NodeAvatar } from "../src/components/nodes/node-avatar";
import { NodeRoleBadge } from "../src/components/nodes/node-role-badge";
import {
    NodeRoleIcon,
    nodeRoles,
    type NodeIdentity,
    type NodeRole,
} from "../src/components/nodes/node-role";
import { LucideGlyph } from "../src/components/ui/lucide-glyph";
import "./node-identity.css";

const roles = ["ROOM_SERVER", "REPEATER", "CLIENT", "SENSOR", "NONE"] satisfies NodeRole[];
const roleItems = roles.map((value) => ({ value, label: nodeRoles[value].label }));
const modifiers = [
    { label: "None", observer: false, warning: false },
    { label: "Observer", observer: true, warning: false },
    { label: "Warning", observer: false, warning: true },
    { label: "Observer and warning", observer: true, warning: true },
] as const;
const avatarSizes = [
    { size: "marker", label: "Marker", pixels: 24 },
    { size: "contact", label: "Contact", pixels: 40 },
    { size: "display", label: "Display", pixels: 64 },
] as const;
const themes = [
    { theme: "light", label: "Light surface" },
    { theme: "dark", label: "Dark surface" },
] as const;
const agent = createAgent();
const defaultIdentity = {
    role: "ROOM_SERVER",
    observer: true,
    warning: false,
} satisfies NodeIdentity;

function RoleGlyph({ role }: { role: NodeRole }) {
    return (
        <span className="identity-role-glyph" data-tone={nodeRoles[role].tone}>
            <NodeRoleIcon role={role} />
        </span>
    );
}

function IdentityInteractionFixture() {
    const [role, setRole] = useState<NodeRole>(defaultIdentity.role);
    const [observer, setObserver] = useState<boolean>(defaultIdentity.observer);
    const [warning, setWarning] = useState<boolean>(defaultIdentity.warning);

    const controls = (
        <div className="identity-controls">
            <Select<NodeRole>
                items={roleItems}
                value={role}
                onValueChange={(value) => {
                    if (value !== null) setRole(value);
                }}
            >
                <SelectLabel>Advertised role</SelectLabel>
                <SelectTrigger className="identity-trigger">
                    <RoleGlyph role={role} />
                    <SelectValue />
                    <span className="identity-chevron" aria-hidden="true" />
                </SelectTrigger>
                <SelectContent className="identity-options" align="start" sideOffset={5}>
                    {roleItems.map(({ value, label }) => (
                        <SelectItem
                            className="identity-option"
                            value={value}
                            label={label}
                            key={value}
                        >
                            <RoleGlyph role={value} />
                            <span>{label}</span>
                            <SelectItemIndicator aria-hidden="true">
                                <LucideGlyph name="check" />
                            </SelectItemIndicator>
                        </SelectItem>
                    ))}
                </SelectContent>
            </Select>
            <fieldset>
                <legend>Modifiers</legend>
                {[
                    { title: "Observer", checked: observer, setChecked: setObserver },
                    { title: "Warning", checked: warning, setChecked: setWarning },
                ].map(({ title, checked, setChecked }) => (
                    <label key={title} className="identity-toggle">
                        <Checkbox
                            className="identity-checkbox"
                            checked={checked}
                            onCheckedChange={(value) => setChecked(value === true)}
                        >
                            <CheckboxIndicator aria-hidden="true">
                                <LucideGlyph name="check" />
                            </CheckboxIndicator>
                        </Checkbox>
                        {title}
                    </label>
                ))}
            </fieldset>
        </div>
    );

    return <IdentityExplorer identity={{ role, observer, warning }} controls={controls} />;
}

function IdentityExplorer({
    identity,
    controls,
}: {
    identity: NodeIdentity;
    controls?: ReactNode;
}) {
    const { role, observer, warning } = identity;
    const label = `${nodeRoles[role].label}${observer ? " · Observer" : ""}${warning ? " · Warning" : ""}`;

    return (
        <main className="identity-story">
            <h1>Node identity</h1>
            <p>
                Compare an advertised role and its modifiers in badges, contact rows, and static
                markers.
            </p>
            <div className="identity-explorer">
                {controls}
                <div>
                    <div className="identity-surfaces">
                        {themes.map(({ theme, label }) => (
                            <figure key={theme} className="identity-surface" data-theme={theme}>
                                <figcaption>{label}</figcaption>
                                <div className="identity-display" aria-hidden="true">
                                    <NodeAvatar {...identity} size="display" />
                                    <NodeRoleBadge {...identity} />
                                </div>
                            </figure>
                        ))}
                    </div>
                    <p
                        className="identity-status"
                        role="status"
                        aria-label="Node identity preview"
                        aria-atomic="true"
                    >
                        Preview: {label}
                        {warning && ": example node needs attention"}
                    </p>
                </div>
            </div>
            <section aria-labelledby="identity-sizes">
                <h2 id="identity-sizes">Avatar sizes</h2>
                <ul className="identity-sizes" role="list">
                    {avatarSizes.map(({ size, label, pixels }) => (
                        <li key={size}>
                            <NodeAvatar {...identity} size={size} />
                            <span>
                                {label} <code>{pixels}px</code>
                            </span>
                        </li>
                    ))}
                </ul>
            </section>
            <section aria-labelledby="identity-context">
                <h2 id="identity-context">Node identity in context</h2>
                <div className="identity-context">
                    <figure className="identity-surface">
                        <figcaption>Contact row</figcaption>
                        <div className="identity-contact">
                            <NodeAvatar {...identity} />
                            <div>
                                <strong>Example node</strong>
                                <div>{label}</div>
                            </div>
                        </div>
                    </figure>
                    <figure className="identity-surface">
                        <figcaption>
                            Static markers <span className="ks-visually-hidden">· {label}</span>
                        </figcaption>
                        <div className="identity-surfaces">
                            {themes.map(({ theme, label }) => (
                                <div key={theme} className="identity-marker" data-theme={theme}>
                                    <NodeAvatar {...identity} size="marker" />
                                    <span>{label}</span>
                                </div>
                            ))}
                        </div>
                    </figure>
                </div>
            </section>
        </main>
    );
}

function RoleGallery() {
    return (
        <main className="identity-story">
            <h1>Role specimens</h1>
            <p>Advertised roles, including the unknown fallback, with each modifier combination.</p>
            {roles.map((role) => (
                <section aria-label={nodeRoles[role].label} key={role}>
                    <h2>{nodeRoles[role].label}</h2>
                    <ul className="identity-variants" role="list">
                        {modifiers.map(({ label, observer, warning }) => {
                            const identity: NodeIdentity = { role, observer, warning };
                            return (
                                <li key={label} className="identity-surface">
                                    <span className="identity-caption">{label}</span>
                                    <div className="identity-variant">
                                        <NodeAvatar {...identity} />
                                        <NodeRoleBadge {...identity} />
                                    </div>
                                </li>
                            );
                        })}
                    </ul>
                </section>
            ))}
        </main>
    );
}

const meta = { title: "Nodes/Node Identity", parameters: { layout: "padded" } } satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

export const RolesAndModifiers: Story = { render: () => <RoleGallery /> };

export const Explorer: StoryObj<NodeIdentity> = {
    args: defaultIdentity,
    argTypes: {
        role: {
            name: "Advertised role",
            options: roles,
            control: {
                type: "select",
                labels: Object.fromEntries(roleItems.map(({ value, label }) => [value, label])),
            },
        },
        observer: { name: "Observer", control: "boolean" },
        warning: { name: "Warning", control: "boolean" },
    },
    render: ({ role = defaultIdentity.role, ...modifiers }) => (
        <IdentityExplorer identity={{ role, ...modifiers }} />
    ),
};

export const IdentityInteraction: Story = {
    tags: ["!dev"],
    render: () => <IdentityInteractionFixture />,
};

export const AgentInteraction: Story = {
    ...IdentityInteraction,
    tags: ["!dev"],
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        const components = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        await expect(components.every(({ label }) => Boolean(label))).toBe(true);
        await expect(components.map(({ label }) => label)).toEqual(
            expect.arrayContaining(["Advertised role", "Observer", "Warning"]),
        );
        const unknown = components
            .find((entry) => entry.label === "Advertised role")
            ?.items?.find((item) => item.label === "Unknown");
        if (!unknown) throw new Error("The role picker does not expose the Unknown option");
        const result = await agent.act({
            steps: [
                { ref: "Advertised role", action: "setValue", args: [unknown.value] },
                { ref: "Observer", action: "setChecked", args: [false] },
                { ref: "Warning", action: "setChecked", args: [true] },
            ],
        });
        await expect(result.ok, result.error?.message).toBe(true);
        await waitFor(() =>
            expect(canvas.getByRole("status", { name: "Node identity preview" })).toHaveTextContent(
                "Unknown · Warning: example node needs attention",
            ),
        );
    },
};
