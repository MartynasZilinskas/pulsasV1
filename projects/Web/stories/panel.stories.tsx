import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { Button } from "@ui-sdk/react/button";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import {
    Drawer,
    DrawerBackdrop,
    DrawerClose,
    DrawerContent,
    DrawerTitle,
    DrawerTrigger,
} from "@ui-sdk/react/drawer";
import { Resizable, ResizablePanel } from "@ui-sdk/react/resizable";
import { useId, useRef, useState, useSyncExternalStore } from "react";
import { flushSync } from "react-dom";
import { expect, within } from "storybook/test";
import { LucideGlyph } from "../src/components/ui/lucide-glyph";
import {
    Panel,
    PanelActionBar,
    PanelActionGroup,
    PanelBody,
    PanelHeader,
    PanelIconButton,
} from "../src/components/ui/panel";
import { WorkspaceResizeHandle } from "../src/components/ui/workspace-resize-handle";
import "./panel.css";

const fieldNotes = [
    ["Waterline after the rain", "South bank"],
    ["Hawthorn in flower", "Old track"],
    ["Wind over the ridge", "High meadow"],
    ["Footbridge repairs", "Alder bend"],
    ["A new gravel bar", "South bank"],
    ["Ferns along the cut", "Old track"],
    ["Meadow boundary stones", "High meadow"],
    ["Tracks beside the ford", "Alder bend"],
    ["Silt at the landing", "South bank"],
    ["The lane at first light", "Old track"],
    ["Evening birdsong", "High meadow"],
    ["Water marks on the piers", "Alder bend"],
    ["Reeds at the inlet", "South bank"],
    ["The first frost", "High meadow"],
    ["Last light under the alders", "Alder bend"],
];
const agent = createAgent();
const sideBySide = "(width >= 48rem)";

function listenForSidebars(notify: () => void) {
    const media = matchMedia(sideBySide);
    media.addEventListener("change", notify);
    return () => media.removeEventListener("change", notify);
}

function useDesktop() {
    return useSyncExternalStore(
        listenForSidebars,
        () => matchMedia(sideBySide).matches,
        () => true,
    );
}

function DesktopSidebarsExample() {
    const desktop = useDesktop();
    const [reversed, setReversed] = useState(false);
    const [locations, setLocations] = useState(true);
    const collectionsTitle = useId();
    const notesTitle = useId();
    const collections = (
        <Panel aria-labelledby={collectionsTitle}>
            <PanelHeader title={<h2 id={collectionsTitle}>Collections</h2>} />
            <PanelBody scrollable={false} inset={false}>
                <ul
                    className="panel-story-scroll panel-story-list"
                    aria-label="Notebook collections"
                >
                    {["South bank", "Old track", "High meadow", "Alder bend"].map((name) => (
                        <li key={name}>
                            <strong>{name}</strong>
                        </li>
                    ))}
                </ul>
            </PanelBody>
        </Panel>
    );
    const notes = (
        <Panel aria-labelledby={notesTitle}>
            <PanelHeader
                title={<h2 id={notesTitle}>Field notes</h2>}
                middle={<span className="panel-story-count">{fieldNotes.length}</span>}
                trailing={
                    <PanelIconButton
                        label="Show note locations"
                        aria-pressed={locations}
                        onClick={() => setLocations((value) => !value)}
                    >
                        <LucideGlyph name="layers" />
                    </PanelIconButton>
                }
            />
            <PanelActionBar>
                <Button
                    className="panel-story-button"
                    onClick={() => setReversed((value) => !value)}
                >
                    Reverse order
                </Button>
                <span role="status" className="panel-story-meta">
                    {reversed ? "Oldest first" : "Newest first"}
                </span>
            </PanelActionBar>
            <PanelBody inset={false} role="group" aria-label="Note list" tabIndex={0}>
                <ol className="panel-story-list">
                    {(reversed ? [...fieldNotes].reverse() : fieldNotes).map(
                        ([title, location]) => (
                            <li key={title}>
                                <strong>{title}</strong>
                                {locations && <span>{location}</span>}
                            </li>
                        ),
                    )}
                </ol>
            </PanelBody>
        </Panel>
    );
    const article = (
        <article className="panel-story-article panel-story-scroll">
            <p className="panel-story-meta">South bank · 24 May</p>
            <h2>Waterline after the rain</h2>
            <p>
                The river reached the lower step overnight. By late morning the water had fallen
                below the landing, leaving a narrow line of silt along the bank.
            </p>
            <p>
                Reeds at the inlet were still bent downstream. The gravel path was dry enough to
                follow as far as the footbridge.
            </p>
        </article>
    );
    return (
        <main className="panel-story-desktop">
            <div className="panel-story-intro">
                <h1>Field notebook</h1>
                <p>
                    {desktop
                        ? "Drag either divider, or focus it and use the arrow keys."
                        : "Collections and field notes sit below the current entry on narrow screens."}
                </p>
            </div>
            {desktop ? (
                <Resizable className="panel-story-split" step={4}>
                    <ResizablePanel
                        className="panel-story-pane"
                        defaultSize={22}
                        minSize="11rem"
                        maxSize={32}
                    >
                        {collections}
                    </ResizablePanel>
                    <WorkspaceResizeHandle aria-label="Resize collections" />
                    <ResizablePanel className="panel-story-pane" minSize={34}>
                        {article}
                    </ResizablePanel>
                    <WorkspaceResizeHandle aria-label="Resize field notes" />
                    <ResizablePanel
                        className="panel-story-pane"
                        defaultSize={25}
                        minSize="12rem"
                        maxSize={34}
                    >
                        {notes}
                    </ResizablePanel>
                </Resizable>
            ) : (
                <div className="panel-story-stack">
                    {article}
                    {collections}
                    {notes}
                </div>
            )}
        </main>
    );
}

function FloatingPanelExample() {
    const [highlight, setHighlight] = useState(true);
    const title = useId();
    return (
        <main className="panel-story-map">
            <svg
                className="panel-story-map-art"
                aria-hidden="true"
                viewBox="0 0 950 620"
                preserveAspectRatio="xMidYMid slice"
            >
                <path
                    className="panel-story-map-park"
                    d="M358 0H950V170L748 221 636 203 527 122ZM0 338 142 278 291 361 310 507 216 620H0Z"
                />
                <path
                    className="panel-story-map-water"
                    d="M430 -30C329 107 443 178 587 237S692 385 589 463 436 576 519 662"
                />
                <path
                    className="panel-story-map-roads"
                    d="M-5 178 498 179 732 117 965 134M-9 236 271 232 388 295 532 302 755 261 951 280M502 -10 551 132 562 233 724 380 744 626M280 -10 255 119 268 271 382 409 412 626M-15 482 218 474 370 431 589 464 798 490 961 457M-20 566 219 541 412 563 643 562 965 591"
                />
                <path
                    className="panel-story-map-trail"
                    data-highlight={highlight ? "" : undefined}
                    d="M493 300 532 302 587 287 627 279 665 326 693 395 743 467"
                />
                <circle className="panel-story-map-point" cx="743" cy="467" r="9" />
            </svg>
            <h1 className="panel-story-map-title">Alder River</h1>
            <Panel className="panel-story-floating" aria-labelledby={title}>
                <PanelHeader
                    leading={<LucideGlyph name="route" size={18} />}
                    title={<h2 id={title}>Riverside walk</h2>}
                    trailing={
                        <Button
                            className="panel-story-button"
                            aria-pressed={highlight}
                            onClick={() => setHighlight((value) => !value)}
                        >
                            Highlight trail
                        </Button>
                    }
                />
                <PanelBody className="panel-story-map-info">
                    <p>Follow the river from the old landing to the footbridge.</p>
                    <dl>
                        <div>
                            <dt>Distance</dt>
                            <dd>2.4 km</dd>
                        </div>
                        <div>
                            <dt>Surface</dt>
                            <dd>Gravel</dd>
                        </div>
                    </dl>
                </PanelBody>
            </Panel>
        </main>
    );
}

function MobileDrawerExample({ inspector = false }) {
    const trigger = useRef<HTMLButtonElement>(null);
    return (
        <Drawer defaultOpen side="right" modal>
            <main className="panel-story-drawer-page">
                <h1>Field notebook</h1>
                <p>Reopen the saved notes when you want to keep reading.</p>
                <DrawerTrigger ref={trigger} className="panel-story-button">
                    Open saved notes
                </DrawerTrigger>
            </main>
            <DrawerBackdrop className="panel-story-backdrop" />
            <DrawerContent
                className="panel-story-drawer"
                render={<Panel className={inspector ? "panel-inspector" : undefined} />}
                initialFocus="content"
                finalFocus={() => trigger.current}
            >
                {inspector ? (
                    <NoteInspector nested drawer />
                ) : (
                    <>
                        <PanelHeader
                            title={<DrawerTitle>Saved notes</DrawerTitle>}
                            middle={<span className="panel-story-count">{fieldNotes.length}</span>}
                            trailing={
                                <DrawerClose className="panel-story-button" data-drawer-no-drag="">
                                    Close
                                </DrawerClose>
                            }
                        />
                        <PanelBody
                            inset={false}
                            role="group"
                            aria-label="Saved note list"
                            tabIndex={0}
                            data-drawer-no-drag=""
                        >
                            <ul className="panel-story-list">
                                {fieldNotes.map(([title, location]) => (
                                    <li key={title}>
                                        <strong>{title}</strong>
                                        <span>{location}</span>
                                    </li>
                                ))}
                            </ul>
                        </PanelBody>
                    </>
                )}
            </DrawerContent>
        </Drawer>
    );
}

function NoteInspector({
    nested = false,
    details = false,
    loading = false,
    drawer = false,
}: {
    nested?: boolean;
    details?: boolean;
    loading?: boolean;
    drawer?: boolean;
}) {
    const [index, setIndex] = useState<number | null>(nested ? 1 : 0);
    const [hidden, setHidden] = useState(false);
    const [copied, setCopied] = useState(false);
    const body = useRef<HTMLDivElement>(null);
    const heading = useRef<HTMLHeadingElement>(null);
    const note = index === null ? null : fieldNotes[index];
    const Title = drawer ? DrawerTitle : "h2";

    function select(next: number | null, focusHeading = false) {
        setIndex(next);
        setCopied(false);
        body.current?.scrollTo(0, 0);
        if (next === null || focusHeading) heading.current?.focus();
    }

    if (hidden) {
        return (
            <Button
                autoFocus
                className="panel-story-button"
                onClick={() => {
                    flushSync(() => setHidden(false));
                    heading.current?.focus();
                }}
            >
                Show {note?.[0]}
            </Button>
        );
    }

    return (
        <>
            <PanelHeader
                leading={
                    nested &&
                    note && (
                        <PanelIconButton
                            label="Back to saved notes"
                            data-drawer-no-drag=""
                            onClick={() => select(null)}
                        >
                            ←
                        </PanelIconButton>
                    )
                }
                title={
                    <Title ref={heading} tabIndex={-1}>
                        {note ? "Note overview" : "Saved notes"}
                    </Title>
                }
                trailing={
                    <>
                        {note && details && (
                            <PanelIconButton
                                label="Full details"
                                showLabel
                                render={<a href={`#note-${index}`} />}
                            >
                                <LucideGlyph name="arrow-up-right" size={16} />
                            </PanelIconButton>
                        )}
                        {note && (
                            <PanelIconButton
                                label="Copy link"
                                tooltip={copied ? "Link copied" : undefined}
                                data-drawer-no-drag=""
                                onClick={() => setCopied(true)}
                            >
                                {copied ? (
                                    <LucideGlyph name="check" size={16} />
                                ) : (
                                    <svg
                                        width="16"
                                        height="16"
                                        viewBox="0 0 16 16"
                                        fill="none"
                                        stroke="currentColor"
                                        strokeWidth="1.4"
                                        strokeLinecap="round"
                                    >
                                        <path d="M6 10l4-4M7 5l2-2a3 3 0 0 1 4 4l-2 2m-2 2-2 2a3 3 0 0 1-4-4l2-2" />
                                    </svg>
                                )}
                            </PanelIconButton>
                        )}
                        <span className="ks-visually-hidden" role="status">
                            {copied && "Link copied"}
                        </span>
                        {!drawer && note && (
                            <PanelIconButton
                                label="Hide"
                                tooltip="Hide and keep selection"
                                onClick={() => setHidden(true)}
                            >
                                −
                            </PanelIconButton>
                        )}
                        {(drawer || note) && (
                            <PanelIconButton
                                label="Close"
                                tooltip={drawer ? "Close drawer" : "Close and clear selection"}
                                render={drawer ? <DrawerClose data-drawer-no-drag="" /> : undefined}
                                onClick={drawer ? undefined : () => select(null)}
                            >
                                ×
                            </PanelIconButton>
                        )}
                    </>
                }
            />
            {index !== null && (
                <PanelActionBar data-drawer-no-drag="">
                    <PanelActionGroup aria-label="Browse notes">
                        <PanelIconButton
                            label="Previous note"
                            disabled={index === 0 || loading}
                            onClick={() => select(index - 1)}
                        >
                            ↑
                        </PanelIconButton>
                        <PanelIconButton
                            label="Next note"
                            disabled={index === fieldNotes.length - 1 || loading}
                            aria-busy={loading || undefined}
                            tooltip={loading ? "Loading next note" : undefined}
                            onClick={() => select(index + 1)}
                        >
                            {loading ? <LucideGlyph name="circle-dashed" /> : "↓"}
                        </PanelIconButton>
                    </PanelActionGroup>
                </PanelActionBar>
            )}
            <PanelBody
                ref={body}
                role="group"
                aria-label="Notebook content"
                tabIndex={0}
                data-drawer-no-drag=""
            >
                {note && (
                    <div className="panel-story-note">
                        <span className="panel-story-meta">{note[1]}</span>
                        <h3>{note[0]}</h3>
                        {loading && <p role="status">Loading next note…</p>}
                        {drawer && <p className="panel-story-meta">Copy feedback is simulated.</p>}
                        <Collapsible>
                            <CollapsibleTrigger className="panel-story-disclosure">
                                <span aria-hidden="true">▸</span> Entry reference
                            </CollapsibleTrigger>
                            <CollapsiblePanel>
                                <code>
                                    field-notebook/alder-river/saved/{note[0].replaceAll(" ", "-")}
                                </code>
                            </CollapsiblePanel>
                        </Collapsible>
                        <h3>Other notes</h3>
                    </div>
                )}
                <ul className="panel-story-list">
                    {fieldNotes.map(
                        ([name], i) =>
                            i !== index && (
                                <li key={name}>
                                    <Button
                                        className="panel-story-open"
                                        onClick={() => select(i, true)}
                                    >
                                        {name} <span aria-hidden="true">›</span>
                                    </Button>
                                </li>
                            ),
                    )}
                </ul>
            </PanelBody>
        </>
    );
}

function InspectorWorkspace({
    width = "24rem",
    ...props
}: React.ComponentProps<typeof NoteInspector> & { width?: `${number}rem` }) {
    const desktop = useDesktop();
    const inspector = (
        <Panel className="panel-inspector" aria-label="Note inspector">
            <NoteInspector {...props} />
        </Panel>
    );
    const entries = (
        <Panel aria-label="Notebook entries">
            <PanelHeader title={<h2>Notebook entries</h2>} />
            <PanelBody inset={false} role="group" aria-label="All notes" tabIndex={0}>
                <ol className="panel-story-list">
                    {fieldNotes.map(([title, location], i) => (
                        <li key={title} id={`note-${i}`} tabIndex={-1}>
                            <strong>{title}</strong>
                            <span>{location}</span>
                        </li>
                    ))}
                </ol>
            </PanelBody>
        </Panel>
    );
    return (
        <main className="panel-story-desktop">
            <div className="panel-story-intro">
                <h1>Field notebook</h1>
                <p>Copy feedback is simulated. No links are written to the clipboard.</p>
            </div>
            {desktop ? (
                <Resizable className="panel-story-split panel-story-inspector">
                    <ResizablePanel className="panel-story-pane" minSize="16rem">
                        {entries}
                    </ResizablePanel>
                    <WorkspaceResizeHandle aria-label="Resize note inspector" />
                    <ResizablePanel
                        className="panel-story-pane"
                        defaultSize={width}
                        minSize="15rem"
                        maxSize="36rem"
                    >
                        {inspector}
                    </ResizablePanel>
                </Resizable>
            ) : (
                <div className="panel-story-stack">
                    {inspector}
                    {entries}
                </div>
            )}
        </main>
    );
}

const meta = {
    title: "Shared/Panel",
    component: Panel,
    parameters: {
        layout: "fullscreen",
        docs: {
            description: {
                component:
                    "Inspectors keep Back, the title and item actions in PanelHeader. Use PanelActionBar only to browse related items. PanelBody scrolls by default; pass scrollable={false} for a child scroller and inset={false} for edge-to-edge content. The host owns focus, selection, resizing and routes. Copy feedback is simulated in these stories.",
            },
        },
        viewport: {
            options: {
                desktop: {
                    name: "Desktop · 1280 × 800",
                    styles: { width: "1280px", height: "800px" },
                    type: "desktop",
                },
                phone: {
                    name: "Phone · 390 × 844",
                    styles: { width: "390px", height: "844px" },
                    type: "mobile",
                },
            },
        },
    },
} satisfies Meta<typeof Panel>;
export default meta;
type Story = StoryObj<typeof meta>;

export const DesktopSidebars: Story = {
    globals: { viewport: { value: "desktop", isRotated: false } },
    render: () => <DesktopSidebarsExample />,
};

export const FloatingPanel: Story = {
    globals: { viewport: { value: "desktop", isRotated: false } },
    render: () => <FloatingPanelExample />,
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        const action = canvas.getByRole("button", { name: "Highlight trail" });
        await expect(agent.snapshot().filter((entry) => !entry.offPage)).toEqual(
            expect.arrayContaining([
                expect.objectContaining({
                    label: "Highlight trail",
                    actions: expect.arrayContaining(["press"]),
                }),
            ]),
        );
        for (const pressed of ["false", "true"]) {
            const result = await agent.act({
                steps: [{ ref: "Highlight trail", action: "press" }],
            });
            await expect(result.ok, result.error?.message).toBe(true);
            await expect(action).toHaveAttribute("aria-pressed", pressed);
        }
    },
};

export const MobileDrawer: Story = {
    globals: { viewport: { value: "phone", isRotated: false } },
    render: () => <MobileDrawerExample />,
};

export const HeaderOnly: Story = {
    render: () => (
        <Panel aria-label="Collections" className="panel-story-floating">
            <PanelHeader title={<h2>Collections</h2>} />
            <PanelBody>South bank · Old track · High meadow · Alder bend</PanelBody>
        </Panel>
    ),
};

export const NavigationAndCopy: Story = {
    globals: { viewport: { value: "desktop", isRotated: false } },
    render: () => <InspectorWorkspace />,
    play: async ({ canvasElement, userEvent }) => {
        const canvas = within(canvasElement);
        const active = agent.snapshot().filter((entry) => !entry.offPage);
        for (const entry of active) await expect(entry.label, entry.component).toBeTruthy();
        await expect(active.map((entry) => entry.label)).toEqual(
            expect.arrayContaining(["Hide", "Close", "Previous note", "Next note", "Copy link"]),
        );
        const previous = canvas.getByRole("button", { name: "Previous note" });
        await expect(previous).toHaveAttribute("aria-disabled", "true");
        const next = canvas.getByRole("button", { name: "Next note" });
        const body = canvas.getByRole("group", { name: "Notebook content" });
        const top = next.getBoundingClientRect().top;
        body.scrollTop = body.scrollHeight;
        await expect(body.scrollTop).toBeGreaterThan(0);
        await expect(next.getBoundingClientRect().top).toBe(top);
        const result = await agent.act({ steps: [{ ref: "Next note", action: "press" }] });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(body.scrollTop).toBe(0);
        await expect(within(body).getByRole("heading", { name: fieldNotes[1][0] })).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: "Copy link" }));
        await expect(canvas.getByRole("status")).toHaveTextContent("Link copied");
        await userEvent.click(previous);
        await expect(canvas.getByRole("status")).toBeEmptyDOMElement();
        await userEvent.click(canvas.getByRole("button", { name: "Hide" }));
        await expect(
            canvas.getByRole("button", { name: `Show ${fieldNotes[0][0]}` }),
        ).toHaveFocus();
        await userEvent.keyboard("{Enter}");
        await expect(canvas.getByRole("heading", { name: "Note overview" })).toHaveFocus();
    },
};

export const NarrowNestedNavigation: Story = {
    globals: { viewport: { value: "desktop", isRotated: false } },
    render: () => <InspectorWorkspace nested details width="15rem" />,
    play: async ({ canvasElement, userEvent }) => {
        const canvas = within(canvasElement);
        const inspector = canvas.getByRole("region", { name: "Note inspector" });
        await expect(inspector.scrollWidth).toBe(inspector.clientWidth);
        const full = canvas.getByRole("link", { name: "Full details" });
        await expect(full).toHaveAttribute("href", "#note-1");
        await userEvent.click(canvas.getByRole("button", { name: "Back to saved notes" }));
        await expect(canvas.getByRole("heading", { name: "Saved notes" })).toHaveFocus();
        await userEvent.click(canvas.getByRole("button", { name: fieldNotes[1][0] }));
        await expect(canvas.getByRole("heading", { name: "Note overview" })).toHaveFocus();
    },
};

export const WideFullDetailsAndCopy: Story = {
    globals: { viewport: { value: "desktop", isRotated: false } },
    render: () => <InspectorWorkspace details width="36rem" />,
};

export const LoadingNextNote: Story = {
    render: () => <InspectorWorkspace loading />,
};

export const InspectorDrawer: Story = {
    globals: { viewport: { value: "phone", isRotated: false } },
    render: () => <MobileDrawerExample inspector />,
};
