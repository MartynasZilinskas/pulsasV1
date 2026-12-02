import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { Button } from "@ui-sdk/react/button";
import {
    Drawer,
    DrawerBackdrop,
    DrawerClose,
    DrawerContent,
    DrawerTitle,
    DrawerTrigger,
} from "@ui-sdk/react/drawer";
import { Resizable, ResizableHandle, ResizablePanel } from "@ui-sdk/react/resizable";
import { useId, useRef, useState, useSyncExternalStore } from "react";
import { expect, within } from "storybook/test";
import { LucideGlyph } from "../src/components/ui/lucide-glyph";
import { Panel, PanelActionBar, PanelHeader } from "../src/components/ui/panel";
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

function DesktopSidebarsExample() {
    const desktop = useSyncExternalStore(
        listenForSidebars,
        () => matchMedia(sideBySide).matches,
        () => true,
    );
    const [reversed, setReversed] = useState(false);
    const [locations, setLocations] = useState(true);
    const collectionsTitle = useId();
    const notesTitle = useId();
    const collections = (
        <Panel aria-labelledby={collectionsTitle}>
            <PanelHeader title={<h2 id={collectionsTitle}>Collections</h2>} />
            <ul className="panel-story-scroll panel-story-list" aria-label="Notebook collections">
                {["South bank", "Old track", "High meadow", "Alder bend"].map((name) => (
                    <li key={name}>
                        <strong>{name}</strong>
                    </li>
                ))}
            </ul>
        </Panel>
    );
    const notes = (
        <Panel aria-labelledby={notesTitle}>
            <PanelHeader
                title={<h2 id={notesTitle}>Field notes</h2>}
                middle={<span className="panel-story-count">{fieldNotes.length}</span>}
                trailing={
                    <Button
                        className="panel-story-button panel-story-icon-button"
                        aria-label="Show note locations"
                        title="Show note locations"
                        aria-pressed={locations}
                        onClick={() => setLocations((value) => !value)}
                    >
                        <LucideGlyph name="layers" />
                    </Button>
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
            <div className="panel-story-scroll" role="group" aria-label="Note list" tabIndex={0}>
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
            </div>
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
                    <ResizableHandle
                        className="panel-story-divider"
                        aria-label="Resize collections"
                    >
                        <span aria-hidden="true" />
                    </ResizableHandle>
                    <ResizablePanel className="panel-story-pane" minSize={34}>
                        {article}
                    </ResizablePanel>
                    <ResizableHandle
                        className="panel-story-divider"
                        aria-label="Resize field notes"
                    >
                        <span aria-hidden="true" />
                    </ResizableHandle>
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
                <div className="panel-story-scroll panel-story-map-info">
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
                </div>
            </Panel>
        </main>
    );
}

function MobileDrawerExample() {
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
                render={<Panel />}
                initialFocus="content"
                finalFocus={() => trigger.current}
            >
                <PanelHeader
                    title={<DrawerTitle>Saved notes</DrawerTitle>}
                    middle={<span className="panel-story-count">{fieldNotes.length}</span>}
                    trailing={
                        <DrawerClose className="panel-story-button" data-drawer-no-drag="">
                            Close
                        </DrawerClose>
                    }
                />
                <div
                    className="panel-story-scroll"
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
                </div>
            </DrawerContent>
        </Drawer>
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
                    "Panel and its header and action bar provide structure and shared chrome. Choose one body scroll owner. Resize, placement, dismissal and focus stay with the host.",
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
