import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState, type ReactNode } from "react";
import { expect, within } from "storybook/test";
import type { NodeNeighboursQuery, PathQualityQuery } from "../../src/generated/graphql";
import AnalyticsPage from "../../src/routes/analytics/page";
import { NodeNeighbours } from "../../src/routes/nodes/node-neighbours";
import "../../src/routes/nodes/node-overview.css";
import "../../src/components/layout/app-shell.css";
import { InspectorEnvironment } from "./inspector-environment";

const agent = createAgent();
const listenerId = "706d69b6-fba0-4d4a-8d55-f92bac784777";
const firstHop = {
    fromId: "north",
    toId: "river",
    evidence: "ADVERT_FIRST_HOP",
    listenerId: null,
    firstAt: "2026-11-18T12:23:00Z",
    lastAt: "2026-11-20T08:13:00Z",
    payloadCount: 6,
    observerCount: 2,
    receptionCount: 7,
    reciprocal: true,
    averageSnr: null,
    snrCount: 0,
    averageRssi: null,
    rssiCount: 0,
} as const;
const neighbors = [
    firstHop,
    { ...firstHop, fromId: "river", toId: "north", evidence: "CONSECUTIVE_HOPS" },
    {
        ...firstHop,
        toId: null,
        listenerId,
        evidence: "DIRECT_ADVERT",
        reciprocal: false,
        averageSnr: 0,
        snrCount: 3,
        observerCount: 1,
    },
] satisfies NodeNeighboursQuery["meshNodeNeighbours"];

const quality = {
    minimumHopPrefixBytes: 2,
    regions: ["KUN"],
    observers: [listenerId],
    widths: [
        {
            width: 1,
            resolved: 0,
            ambiguous: 0,
            unresolved: 0,
            unknown: 0,
            pending: 0,
            excluded: 13,
            rejected: 0,
            unsupported: 0,
        },
        {
            width: 2,
            resolved: 543,
            ambiguous: 8,
            unresolved: 16,
            unknown: 6,
            pending: 7,
            excluded: 2,
            rejected: 1,
            unsupported: 0,
        },
    ],
    collisions: [
        {
            width: 2,
            prefix: "B400",
            ambiguous: 8,
            candidateIds: ["river", "north"],
            catalogueIds: ["river", "north"],
        },
    ],
} satisfies PathQualityQuery["meshPathQuality"];

function fixtureClient() {
    return new QueryClient({
        defaultOptions: {
            queries: {
                retry: false,
                persister: (_, { queryKey }) => {
                    const [query, period, region, observer] = queryKey;
                    if (query === "packet-reception-filter-options")
                        return {
                            observers: [{ value: listenerId, label: "Hilltop" }],
                            regions: [],
                        };
                    if (query === "node-neighbours") return queryKey[2] === "24h" ? [] : neighbors;
                    if (query === "node-bridge") {
                        const month = queryKey[2] === "30d";
                        const day = queryKey[2] === "24h";
                        const from = month ? "2026-10-21" : day ? "2026-11-19" : "2026-11-13";
                        return {
                            from: `${from}T14:00:00Z`,
                            to: "2026-11-20T14:00:00Z",
                            calculatedAt: "2026-11-20T14:00:02Z",
                            nodeCount: 9,
                            edgeCount: month ? 42 : 15,
                            impact: day
                                ? null
                                : month
                                  ? { score: 0, lostPairs: 0, detourPairs: 0 }
                                  : { score: 0.125, lostPairs: 5, detourPairs: 2 },
                        };
                    }
                    if (query === "path-quality") {
                        if (period === "24h" || region || observer)
                            return {
                                ...quality,
                                widths: [],
                                collisions: [
                                    { ...quality.collisions[0], ambiguous: 0, candidateIds: [] },
                                ],
                            };
                        return quality;
                    }
                    throw new Error("Missing path quality fixture");
                },
            },
        },
    });
}

function Fixture({ children }: { children: ReactNode }) {
    const [client] = useState(fixtureClient);
    return (
        <InspectorEnvironment>
            <QueryClientProvider client={client}>{children}</QueryClientProvider>
        </InspectorEnvironment>
    );
}

export default { title: "Shared/Inspectors/Path evidence" } satisfies Meta;

export const NeighborEvidence: StoryObj = {
    render: () => (
        <Fixture>
            <main className="nodes-overview" style={{ maxWidth: "22rem" }}>
                <div className="nodes-overview-body">
                    <h1 className="ks-visually-hidden">Node details</h1>
                    <h2>North relay</h2>
                    <NodeNeighbours nodeId="north" />
                </div>
            </main>
        </Fixture>
    ),
    play: async ({ canvas, userEvent }) => {
        await canvas.findByText("No neighbor links observed in this period.");
        const region = canvas.getByRole("region", { name: "Bridge impact" });
        const bridge = within(region);
        await expect(await bridge.findByText(/Bridge impact unavailable/)).toBeVisible();
        await expect(bridge.queryByText("0%")).not.toBeInTheDocument();
        canvas.getByRole("radio", { name: "24h" }).focus();
        await userEvent.keyboard("{ArrowRight}");
        const incoming = within(await canvas.findByRole("list", { name: "Incoming links" }));
        await expect(incoming.getByText("Inferred adjacent hops")).toBeVisible();
        await expect(incoming.queryByText("Mean SNR")).not.toBeInTheDocument();
        const outgoing = within(canvas.getByRole("list", { name: "Outgoing links" }));
        await expect(outgoing.getByText("Advert to first hop")).toBeVisible();
        await expect(outgoing.getByText("Direct advert to listener")).toBeVisible();
        await expect(await outgoing.findByRole("link", { name: "Hilltop" })).toBeVisible();
        await expect(outgoing.getByText("0 dB · n = 3")).toBeVisible();
        await expect(canvas.queryByText("Mean RSSI")).not.toBeInTheDocument();
        await expect(canvas.getAllByText("Reciprocal")).toHaveLength(2);
        await expect(await bridge.findByText("12.5%")).toBeVisible();
        await expect(bridge.getByText("Experimental")).toBeVisible();
        await expect(bridge.getByText(/Nodes: 9 · Directed links: 15/)).toBeVisible();
        await expect(bridge.getAllByRole("definition").map((item) => item.textContent)).toEqual([
            "12.5%",
            "5",
            "2",
        ]);
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        const period = entries.find((entry) => entry.label === "Neighbor period");
        const month = period?.items?.find((item) => item.label === "30d");
        if (!month) throw new Error("Missing 30d neighbor option");
        const explain = await agent.act({
            steps: [{ ref: "How bridge impact works", action: "setOpen", args: [true] }],
        });
        await expect(explain.ok, explain.error?.message).toBe(true);
        await expect(await bridge.findByText(/Only repeaters can relay paths/)).toBeVisible();
        await expect(bridge.getByText(/For each ordered pair/)).toHaveTextContent("(n − 1)(n − 2)");
        await expect(region.scrollWidth).toBeLessThanOrEqual(region.clientWidth);
        const change = await agent.act({
            steps: [{ ref: "Neighbor period", action: "setValue", args: [month.value] }],
        });
        await expect(change.ok, change.error?.message).toBe(true);
        await expect(await bridge.findByText("0%")).toBeVisible();
        await expect(bridge.getAllByText("0", { selector: "dd" })).toHaveLength(2);
    },
};

export const FloodHopQuality: StoryObj = {
    render: () => (
        <Fixture>
            <main>
                <AnalyticsPage />
            </main>
        </Fixture>
    ),
    play: async ({ canvas, userEvent }) => {
        await canvas.findByText("No flood hops observed for this selection.");
        await expect(canvas.getByText(/History coverage is unknown/)).toBeVisible();
        const possible = within(
            canvas.getByRole("region", { name: "Possible catalogue collisions" }),
        );
        await expect(possible.getByText("Current repeaters: 2")).toBeVisible();
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        const change = await agent.act({
            steps: [{ ref: "Quality period", action: "setValue", args: ["7d"] }],
        });
        await expect(change.ok, change.error?.message).toBe(true);
        const table = within(await canvas.findByRole("table", { name: "Hops by prefix width" }));
        await expect(canvas.getByText(/Retained observations.*may have gaps/)).toBeVisible();
        await expect(table.getByRole("row", { name: /Policy excluded/ })).toHaveTextContent("13");
        await expect(canvas.getByText("Ambiguous hops: 8")).toBeVisible();
        await userEvent.click(canvas.getByRole("combobox", { name: /Observer/ }));
        await userEvent.click(await canvas.findByRole("option", { name: "Hilltop" }));
        await expect(await canvas.findByText("No ambiguous prefixes observed.")).toBeVisible();
        await expect(canvas.getByText("Current repeaters: 2")).toBeVisible();
    },
};
