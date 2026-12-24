import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { Button } from "@ui-sdk/react/button";
import { useState } from "react";
import { expect, within } from "storybook/test";
import { Panel, PanelBody, PanelHeader, PanelSection } from "../src/components/ui/panel";
import "./panel.css";

export default {
    title: "Shared/Panel section",
    component: PanelSection,
    parameters: { layout: "padded" },
} satisfies Meta<typeof PanelSection>;

export const ContentSections: StoryObj = {
    render: () => (
        <Panel aria-label="Field note" className="panel-story-sections">
            <PanelHeader title={<h2>Waterline after the rain</h2>} />
            <PanelBody>
                <PanelSection aria-label="Location and date" className="panel-story-meta">
                    South bank · 24 May
                </PanelSection>
                <PanelSection aria-label="Summary" title={<h3>Summary</h3>}>
                    <div>
                        The river reached the lower step overnight. By late morning the water had
                        fallen below the landing.
                    </div>
                </PanelSection>
                <PanelSection aria-label="Water levels">
                    <table aria-label="Water levels at the landing">
                        <thead>
                            <tr>
                                <th scope="col">Time</th>
                                <th scope="col">Water level</th>
                            </tr>
                        </thead>
                        <tbody>
                            <tr>
                                <td>07:30</td>
                                <td>1.2 m</td>
                            </tr>
                            <tr>
                                <td>11:00</td>
                                <td>0.8 m</td>
                            </tr>
                        </tbody>
                    </table>
                </PanelSection>
            </PanelBody>
        </Panel>
    ),
    play: async ({ canvas }) => {
        const first = canvas.getByRole("region", { name: "Location and date" });
        const summary = canvas.getByRole("region", { name: "Summary" });
        const levels = canvas.getByRole("region", { name: "Water levels" });
        await expect(first).toHaveClass("panel-story-meta");
        await expect(first).toHaveStyle({
            borderTopWidth: "0px",
            paddingTop: "0px",
            marginTop: "0px",
        });
        for (const section of [summary, levels]) {
            await expect(section).toHaveStyle({
                borderTopWidth: "1px",
                paddingTop: "8px",
                marginTop: "8px",
            });
        }
        const heading = within(summary).getByRole("heading", { name: "Summary", level: 3 });
        const content = within(summary).getByText(/^The river reached/);
        await expect(
            content.getBoundingClientRect().top - heading.getBoundingClientRect().bottom,
        ).toBe(4);
        await expect(within(levels).queryByRole("heading")).not.toBeInTheDocument();
        await expect(within(levels).getByRole("table")).toBeVisible();
    },
};

const notes = ["Waterline after the rain", "Reeds at the inlet"];

function NoteHistory() {
    const [reversed, setReversed] = useState(false);
    return (
        <Panel aria-label="Field notes" className="panel-story-sections">
            <PanelHeader title={<h2>South bank</h2>} />
            <PanelBody>
                <PanelSection title={<h3>Location</h3>}>Landing by the footbridge</PanelSection>
                <PanelSection
                    title={<h3>Field notes</h3>}
                    trailing={
                        <Button
                            className="panel-story-disclosure panel-section-action"
                            onClick={() => setReversed(!reversed)}
                        >
                            Reverse order
                        </Button>
                    }
                >
                    <div className="panel-story-meta" role="status">
                        {reversed ? "Oldest first" : "Newest first"}
                    </div>
                    <ol>
                        {(reversed ? [...notes].reverse() : notes).map((note) => (
                            <li key={note}>{note}</li>
                        ))}
                    </ol>
                </PanelSection>
            </PanelBody>
        </Panel>
    );
}

export const TrailingAction: StoryObj = {
    render: () => <NoteHistory />,
    play: async ({ canvasElement, mount, userEvent }) => {
        const agent = createAgent();
        await mount();
        const page = within(canvasElement);
        const action = page.getByRole("button", { name: "Reverse order" });
        await userEvent.tab();
        await expect(action).toHaveFocus();
        await userEvent.keyboard("{Enter}");
        await expect(page.getByRole("status")).toHaveTextContent("Oldest first");
        await expect(page.getAllByRole("listitem")[0]).toHaveTextContent("Reeds at the inlet");
        const result = await agent.act({ steps: [{ ref: "Reverse order", action: "press" }] });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(page.getByRole("status")).toHaveTextContent("Newest first");
        await expect(page.getAllByRole("listitem")[0]).toHaveTextContent(
            "Waterline after the rain",
        );
    },
};
