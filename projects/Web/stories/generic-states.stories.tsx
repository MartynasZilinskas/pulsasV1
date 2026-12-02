import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { Button } from "@ui-sdk/react/button";
import { useEffect, useRef, useState } from "react";
import { expect, waitFor, within } from "storybook/test";
import {
    LoadingState,
    PageFailure,
    SectionError,
    StateRegion,
} from "../src/components/ui/generic-states";
import "./generic-states.css";

type FixtureState = "ready" | "loading" | "section-error" | "page-error";
type RenderState = { state: FixtureState; delayMs?: number };
const agent = createAgent();

function StateFixture({
    initial = { state: "ready" },
    controls = false,
}: {
    initial?: RenderState;
    controls?: boolean;
}) {
    const [fixture, setFixture] = useState(initial);
    const timer = useRef<number | undefined>(undefined);
    const { state, delayMs } = fixture;
    const retrySection = () => transition({ state: "loading" }, 900);
    const restore = () => transition({ state: "ready" });

    useEffect(() => () => window.clearTimeout(timer.current), []);

    function transition(next: RenderState, duration?: number) {
        window.clearTimeout(timer.current);
        setFixture(next);
        if (duration !== undefined) timer.current = window.setTimeout(restore, duration);
    }

    return (
        <main className="generic-state-story">
            <h1>Loading &amp; failures</h1>
            <p>
                {controls
                    ? "Change the fixture state to see what remains available. No control makes a network request."
                    : "The packet example keeps its space while a section or the page content is replaced."}
            </p>
            {controls && (
                <div className="generic-state-controls">
                    <Button
                        className="generic-state-control"
                        onClick={() => transition({ state: "loading" })}
                    >
                        Load · 300ms delay
                    </Button>
                    <Button
                        className="generic-state-control"
                        onClick={() => transition({ state: "loading", delayMs: 700 })}
                    >
                        Load · 700ms delay
                    </Button>
                    <Button
                        className="generic-state-control"
                        onClick={() => transition({ state: "loading", delayMs: 0 })}
                    >
                        Load immediately
                    </Button>
                    <Button
                        className="generic-state-control"
                        onClick={() => transition({ state: "loading" }, 100)}
                    >
                        Quick load · 100ms
                    </Button>
                    <Button
                        className="generic-state-control"
                        onClick={() => transition({ state: "section-error" })}
                    >
                        Show section error
                    </Button>
                    <Button
                        className="generic-state-control"
                        onClick={() => transition({ state: "page-error" })}
                    >
                        Show page failure
                    </Button>
                    <Button className="generic-state-control" onClick={restore}>
                        Restore content
                    </Button>
                </div>
            )}
            <div className="generic-state-workspace">
                <div className="generic-state-shell" data-state-neighbour="above">
                    Example page header · stays in place
                </div>
                <StateRegion
                    state={state === "page-error" ? "error" : "ready"}
                    label="Example page content"
                    className="generic-state-page"
                    error={
                        <PageFailure
                            title="Example page couldn’t load"
                            description="Only this page content is replaced. The example header and footer stay available."
                            onRetry={restore}
                            retryLabel="Retry example page"
                        />
                    }
                >
                    <div className="generic-state-content">
                        <header>
                            <h2>Packet summary</h2>
                            <p>Local fixture · no live reception</p>
                        </header>
                        <StateRegion
                            state={
                                state === "section-error"
                                    ? "error"
                                    : state === "loading"
                                      ? "loading"
                                      : "ready"
                            }
                            delayMs={delayMs}
                            label="Loading example summary"
                            className="generic-state-section"
                            error={
                                <SectionError
                                    title="Summary couldn’t load"
                                    description="The page header, context, and footer are still available."
                                    onRetry={retrySection}
                                    retryLabel="Retry example section"
                                />
                            }
                        >
                            <div className="generic-state-summary">
                                <h3>Example reception</h3>
                                <p>
                                    The section’s real content sets its height. This longer
                                    description wraps naturally at narrow widths and with enlarged
                                    text.
                                </p>
                                <dl>
                                    <div>
                                        <dt>Region</dt>
                                        <dd>Kaunas</dd>
                                    </div>
                                    <div>
                                        <dt>Payload</dt>
                                        <dd>Advert</dd>
                                    </div>
                                </dl>
                                {controls && (
                                    <Button
                                        className="generic-state-control"
                                        onClick={retrySection}
                                    >
                                        Refresh example summary
                                    </Button>
                                )}
                            </div>
                        </StateRegion>
                        <p data-state-neighbour="context">
                            Adjacent context stays available during a section failure.
                        </p>
                    </div>
                </StateRegion>
                <div className="generic-state-shell" data-state-neighbour="below">
                    Example page footer · stays in place
                </div>
            </div>
        </main>
    );
}

function FirstLoadFixture({
    initiallyReady = false,
    controls = false,
}: {
    initiallyReady?: boolean;
    controls?: boolean;
}) {
    const [ready, setReady] = useState(initiallyReady);
    return (
        <main className="generic-state-story">
            <h1>{ready ? "Empty result" : "First load"}</h1>
            <p>
                Before any content exists, the host reserves space for loading and the eventual
                result.
            </p>
            {controls && (
                <div className="generic-state-controls">
                    <Button
                        className="generic-state-control"
                        onClick={() => setReady((current) => !current)}
                    >
                        {ready ? "Show initial loading" : "Show empty result"}
                    </Button>
                </div>
            )}
            <div className="generic-state-workspace">
                <div className="generic-state-shell" data-state-neighbour="above">
                    Example page header · stays in place
                </div>
                <div className="generic-state-first-load">
                    {ready ? (
                        <div className="generic-state-empty">
                            <h2>No receptions</h2>
                            <p>No packets match the example filters.</p>
                        </div>
                    ) : (
                        <LoadingState delayMs={0} label="Loading example receptions" />
                    )}
                </div>
                <div className="generic-state-shell" data-state-neighbour="below">
                    Example page footer · stays in place
                </div>
            </div>
        </main>
    );
}

function FailureWithoutRetry() {
    return (
        <main className="generic-state-story">
            <h1>Failure without retry</h1>
            <p>Only supply a retry callback when the caller can attempt the operation again.</p>
            <div className="generic-state-workspace">
                <div className="generic-state-shell">Example page header · stays in place</div>
                <div className="generic-state-first-load">
                    <PageFailure description="Navigation is still available." />
                </div>
                <div className="generic-state-shell">Example page footer · stays in place</div>
            </div>
        </main>
    );
}

const meta = {
    title: "Shared/Generic States",
    parameters: {
        layout: "padded",
        docs: {
            description: {
                component:
                    "Keep content supplied to StateRegion across transitions so hidden, inert children reserve their responsive footprint. Before content exists, give standalone LoadingState or PageFailure a definite-height host in the page or section layout. Loading defaults to a 300 ms delay; use delayMs={0} when immediate feedback is appropriate.",
            },
        },
    },
} satisfies Meta;
export default meta;
type Story = StoryObj<typeof meta>;

export const StateTransitions: Story = { tags: ["!dev"], render: () => <StateFixture controls /> };
export const Ready: Story = { render: () => <StateFixture /> };
export const ImmediateLoading: Story = {
    render: () => <StateFixture initial={{ state: "loading", delayMs: 0 }} />,
};
export const DelayedLoading: Story = {
    render: () => <StateFixture initial={{ state: "loading" }} />,
};
export const SectionFailure: Story = {
    render: () => <StateFixture initial={{ state: "section-error" }} />,
};
export const PageContentFailure: Story = {
    render: () => <StateFixture initial={{ state: "page-error" }} />,
};

export const FirstLoad: Story = { render: () => <FirstLoadFixture /> };

export const EmptyResult: Story = { render: () => <FirstLoadFixture initiallyReady /> };

export const WithoutRetry: Story = {
    render: () => <FailureWithoutRetry />,
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        await expect(canvas.getByRole("alert")).toHaveTextContent("This page couldn’t load");
        await expect(canvas.queryAllByRole("button")).toHaveLength(0);
    },
};

export const FirstLoadRecovery: Story = {
    tags: ["!dev"],
    render: () => <FirstLoadFixture controls />,
    play: async ({ canvasElement, userEvent }) => {
        const canvas = within(canvasElement);
        await expect(
            canvas.getByRole("progressbar", { name: "Loading example receptions" }),
        ).toBeVisible();
        const footer = canvas.getByText("Example page footer · stays in place");
        const before = footer.getBoundingClientRect().top + window.scrollY;
        await userEvent.click(canvas.getByRole("button", { name: "Show empty result" }));
        await expect(canvas.getByRole("heading", { name: "No receptions" })).toBeVisible();
        await expect(canvas.queryByRole("progressbar")).not.toBeInTheDocument();
        await expect(footer.getBoundingClientRect().top + window.scrollY).toBeCloseTo(before);
    },
};

export const RetryWithAgent: Story = {
    ...StateTransitions,
    tags: ["!dev"],
    play: async ({ canvasElement }) => {
        const canvas = within(canvasElement);
        const loads = [
            "Load · 300ms delay",
            "Load · 700ms delay",
            "Load immediately",
            "Quick load · 100ms",
        ];
        const refresh = "Refresh example summary";
        const controls = [
            ...loads,
            "Show section error",
            "Show page failure",
            "Restore content",
            refresh,
        ];
        await expect(
            agent
                .snapshot()
                .filter(({ offPage }) => !offPage)
                .map(({ label }) => label),
        ).toEqual(expect.arrayContaining(controls));

        async function press(ref: string) {
            const result = await agent.act({ steps: [{ ref, action: "press" }] });
            await expect(result.ok, result.error?.message).toBe(true);
        }

        await press(refresh);
        await waitFor(() => expect(canvas.getByRole("button", { name: refresh })).toBeVisible(), {
            timeout: 3000,
        });
        for (const name of loads) {
            await press(name);
            await press("Restore content");
        }
        await press("Show section error");
        await expect(await canvas.findByRole("alert")).toHaveTextContent("Summary couldn’t load");
        await press("Retry example section");
        await waitFor(() => expect(canvas.getByRole("button", { name: refresh })).toBeVisible(), {
            timeout: 3000,
        });
        await press("Show page failure");
        await expect(await canvas.findByRole("alert")).toHaveTextContent(
            "Example page couldn’t load",
        );
        const unavailable = await agent.act({ steps: [{ ref: refresh, action: "press" }] });
        await expect(unavailable.ok).toBe(false);
        await press("Retry example page");
        await expect(await canvas.findByRole("button", { name: refresh })).toBeVisible();
    },
};
