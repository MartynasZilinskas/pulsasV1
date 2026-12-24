import type { Meta, StoryObj } from "@storybook/react-vite";
import { createAgent } from "@ui-sdk/react/agent";
import { expect, within } from "storybook/test";
import { InspectorExample } from "./inspector-example";

export default {
    title: "Shared/Inspectors/Packet group overview",
    parameters: { layout: "fullscreen" },
    render: () => <InspectorExample initial="group" />,
} satisfies Meta;

export const AllReceptions: StoryObj = {
    name: "All receptions",
    play: async ({ canvas, userEvent }) => {
        const heading = await canvas.findByRole("heading", { name: "Regions", level: 4 });
        await expect(heading).toBeVisible();
        const title = canvas.getByRole("heading", { name: "Packet group overview" });
        const copy = canvas.getByRole("button", { name: "Copy link" });
        await expect(title.closest("header")).toContainElement(copy);
        await expect(title.closest(".panel")!.querySelector(".panel-action-bar")).toBeNull();
        await userEvent.click(copy);
        await expect(canvas.getByText("Simulated: Copy link")).toBeVisible();
        const code = canvas.getByText("AC78F2").getBoundingClientRect();
        const badge = canvas
            .getByText("Node advert")
            .closest("[data-packet-type]")!
            .getBoundingClientRect();
        await expect(Math.abs(code.height - badge.height)).toBeLessThan(1);
        await expect(Math.abs(code.top - badge.top)).toBeLessThan(1);
        const summary = canvas.getByRole("region", { name: "Summary" });
        const byRegion = canvas.getByRole("region", { name: "Regions" });
        const observations = canvas.getByRole("region", { name: "Observations" });
        const gap = byRegion.getBoundingClientRect().top - summary.getBoundingClientRect().bottom;
        await expect(gap).toBeGreaterThan(0);
        await expect(
            observations.getBoundingClientRect().top - byRegion.getBoundingClientRect().bottom,
        ).toBeCloseTo(gap);
        const map = within(observations).getByRole("button", { name: "View on map" });
        const mapLabel = document.createRange();
        mapLabel.selectNodeContents(map.firstChild!);
        await expect(mapLabel.getClientRects()).toHaveLength(1);
        await userEvent.click(map);
        await expect(canvas.getByText("Simulated: View packet group on map")).toBeVisible();
        await expect(
            canvas.queryByRole("radiogroup", { name: "Group evidence" }),
        ).not.toBeInTheDocument();
        await expect(canvas.queryByText("Show all receptions")).not.toBeInTheDocument();
        const table = within(
            within(byRegion).getByRole("table", { name: "First receptions by region" }),
        );
        await expect(table.getByRole("columnheader", { name: "Regions" })).toContainElement(
            heading,
        );
        for (const name of ["Receptions", "First arrival"]) {
            await expect(table.getByRole("columnheader", { name })).toBeVisible();
        }
        const rowsByRegion = table.getAllByRole("row").slice(1);
        await expect(rowsByRegion).toHaveLength(3);
        const regions = [
            ["KUN", "2", "2m ago"],
            ["KLP", "1", "+1.2s"],
            ["VNO", "1", "+7s"],
        ];
        for (const [index, [code, count, time]] of regions.entries()) {
            const row = within(rowsByRegion[index]);
            await expect(row.getByRole("cell", { name: count })).toBeVisible();
            const arrival = row.getByRole("button", {
                name: `${code} first arrival: ${time}${index ? " since the group was first heard" : ""}`,
            });
            await expect(arrival).toHaveTextContent(time);
            await expect(row.getByText("›").getBoundingClientRect().right).toBeLessThanOrEqual(
                row.getByRole("rowheader").getBoundingClientRect().right,
            );
            await expect(arrival.getBoundingClientRect().right).toBeCloseTo(
                byRegion.getBoundingClientRect().right,
            );
        }
        const path = canvas.getByRole("button", { name: /^2H B4 2C/ });
        await expect(path).toHaveAccessibleName(/1 possible repeat.*2 Rx/);
        await expect(canvas.getAllByText("1 possible repeat")).toHaveLength(1);
        await userEvent.click(path);
        const rows = await canvas.findAllByRole("button", { name: /^Open reception by/ });
        await expect(rows).toHaveLength(2);
        await expect(canvas.getAllByText("1 possible repeat")).toHaveLength(1);
        await expect(rows[1]).toHaveTextContent("Possible repeat");
        await userEvent.click(rows[1]);
        await expect(canvas.getByText("2 of 2 on this path")).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: "Back to group overview" }));
        await expect(rows[1]).toHaveFocus();
        await expect(path).toHaveAttribute("aria-expanded", "true");
        await userEvent.click(path);
        await expect(path).toHaveAttribute("aria-expanded", "false");
    },
};

export const RegionNavigation: StoryObj = {
    name: "Region navigation",
    play: async ({ canvasElement, mount, userEvent }) => {
        const agent = createAgent();
        await mount();
        const page = within(canvasElement);
        const table = within(
            await page.findByRole("table", { name: "First receptions by region" }),
        );
        const kun = table.getByRole("button", {
            name: "Open first reception in KUN, 2 receptions",
        });
        const klp = table.getByRole("button", { name: "Open first reception in KLP, 1 reception" });
        const vno = table.getByRole("button", { name: "Open first reception in VNO, 1 reception" });
        const back = () =>
            userEvent.click(page.getByRole("button", { name: "Back to group overview" }));
        const advert = () => page.getByRole("link", { name: /Market square/ });
        await expect(advert()).toHaveAttribute("href", "/nodes/market-square");
        kun.focus();
        await userEvent.keyboard("{Enter}");
        await expect(page.getByText("1 of 2 on this path")).toBeVisible();
        await expect(page.getByText("Heard by observer")).toBeVisible();
        await back();
        await expect(kun).toHaveFocus();
        klp.focus();
        await userEvent.tab();
        const time = table.getByRole("button", { name: /^KLP first arrival/ });
        await expect(time).toHaveFocus();
        await expect(await table.findByRole("tooltip")).toHaveTextContent(/16:32:06/);
        await userEvent.keyboard("{Escape}");
        await expect(time).toHaveFocus();
        await userEvent.click(within(klp).getByText("›"));
        await expect(advert()).toHaveAttribute("href", "/nodes/market-square");
        await expect(page.getByText("Outside current filters or search")).toBeVisible();
        await expect(
            page.queryByRole("group", { name: "Browse receptions" }),
        ).not.toBeInTheDocument();
        await back();
        await expect(klp).toHaveFocus();
        const result = await agent.act({
            steps: [{ ref: "Open first reception in VNO", action: "press" }],
        });
        await expect(result.ok, result.error?.message).toBe(true);
        await expect(page.getByText("Outside current filters or search")).toBeVisible();
        await expect(page.getByRole("button", { name: /^Inspect hop 1\b/ })).toHaveAccessibleName(
            /Ambiguous/,
        );
        await back();
        await expect(vno).toHaveFocus();
    },
};
