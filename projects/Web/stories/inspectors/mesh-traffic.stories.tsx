import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, within } from "storybook/test";
import "../../src/components/layout/app-shell.css";
import type { Traffic } from "../../src/routes/analytics/mesh-traffic";
import AnalyticsPage from "../../src/routes/analytics/page";
import { InspectorEnvironment } from "./inspector-environment";

const agent = createAgent();
const observerId = "706d69b6-fba0-4d4a-8d55-f92bac784777";
const start = Date.parse("2026-10-25T00:00:00Z");
const instant = (index: number) => new Date(start + index * 900000).toISOString();
const range = { from: instant(0), to: instant(96), historyCoverage: "UNKNOWN" } as const;
const missing = { average: null, sampleCount: 0 };
const rssi = { average: -81, sampleCount: 2 };
const sample = { receptionCount: 4, wirePacketCount: 3, sharedPayloadCount: 2, rssi };
const quiet = { receptionCount: 0, wirePacketCount: 0, sharedPayloadCount: 0, rssi: missing };
const data = {
    ...range,
    summary: {
        ...range,
        receptionCount: 8,
        wirePacketCount: 5,
        sharedPayloadCount: 3,
        activeObserverCount: 2,
        activeRegionCount: 2,
        packetTypeCounts: [
            { packetType: "TRACE", count: 1 },
            { packetType: "TEXT", count: 6 },
            { packetType: null, count: 1 },
        ],
        snr: { average: 0, sampleCount: 6 },
        rssi: { average: -81, sampleCount: 4 },
    },
    trend: {
        ...range,
        intervalSeconds: 900,
        buckets: Array.from({ length: 96 }, (_, index) => {
            const active = index === 0 || index === 4;
            return {
                from: instant(index),
                to: instant(index + 1),
                ...(active ? sample : quiet),
                snr: active ? { average: index === 0 ? 2 : -2, sampleCount: 3 } : missing,
            };
        }),
    },
    distributions: {
        ...range,
        frameSizeBytes: {
            sampleCount: 5,
            buckets: [{ lowerInclusive: 32, upperExclusive: 64, count: 5 }],
        },
        snr: {
            sampleCount: 6,
            buckets: [
                { lowerInclusive: null, upperExclusive: 0, count: 3 },
                { lowerInclusive: 0, upperExclusive: null, count: 3 },
            ],
        },
        rssi: { sampleCount: 4, buckets: [{ lowerInclusive: -90, upperExclusive: -80, count: 4 }] },
        routing: {
            routeCounts: [
                { routeType: "FLOOD", count: 4 },
                { routeType: "DIRECT", count: 3 },
                { routeType: null, count: 1 },
            ],
            scopeCounts: [
                { kind: "PUBLIC", count: 2 },
                { kind: "UNRESOLVED", count: 1 },
                { kind: "UNSCOPED", count: 4 },
                { kind: "UNAVAILABLE", count: 1 },
            ],
            pathCounts: [
                { kind: "FLOOD_HISTORY", widthBytes: 1, length: 1, count: 2 },
                { kind: "FLOOD_HISTORY", widthBytes: 2, length: 3, count: 1 },
                { kind: "DIRECT_REMAINING_ROUTE", widthBytes: 2, length: 2, count: 2 },
                { kind: "TRACE_PROGRESS", widthBytes: 1, length: 0, count: 1 },
                { kind: "EMPTY", widthBytes: 1, length: 0, count: 1 },
                { kind: "UNKNOWN", widthBytes: null, length: null, count: 1 },
            ],
        },
    },
} satisfies Traffic;

function fixtureClient() {
    return new QueryClient({
        defaultOptions: {
            queries: {
                persister: (_, { queryKey: [query, period] }) => {
                    if (query === "path-quality")
                        return {
                            observers: [],
                            regions: [],
                            widths: [],
                            collisions: [],
                            minimumHopPrefixBytes: 2,
                        };
                    if (query === "packet-reception-filter-options")
                        return {
                            regions: [{ value: "KUN", label: "KUN" }],
                            observers: [{ value: observerId, label: "Hilltop" }],
                        };
                    if (query === "mesh-traffic") {
                        if (period === "24h") return data;
                        const from = instant(period === "7d" ? -6 * 96 : -29 * 96);
                        return {
                            ...data,
                            from,
                            summary: { ...data.summary, from, receptionCount: 0 },
                        };
                    }
                    throw new Error("Missing traffic fixture");
                },
            },
        },
    });
}

function Preview() {
    const [client] = useState(fixtureClient);
    return (
        <InspectorEnvironment>
            <QueryClientProvider client={client}>
                <main>
                    <AnalyticsPage />
                </main>
            </QueryClientProvider>
        </InspectorEnvironment>
    );
}

export default {
    title: "Shared/Inspectors/Mesh traffic",
    render: () => <Preview />,
} satisfies Meta;

export const FilterAndInspect: StoryObj = {
    play: async ({ canvas, userEvent }) => {
        await canvas.findByRole("tab", { name: "Mesh traffic" });
        const open = await agent.act({
            steps: [{ ref: "Analytics view", action: "setValue", args: ["Mesh traffic"] }],
        });
        await expect(open.ok, open.error?.message).toBe(true);
        const totals = within(
            await canvas.findByRole("region", { name: "Traffic and signal trends" }),
        );
        await expect(totals.getByText("5")).toBeVisible();
        await expect(totals.getByText("0 dB")).toBeVisible();
        await expect(totals.getByText("0.33 / hour")).toBeVisible();
        await expect(canvas.getByText("Distinct wire packets · n = 5")).toBeVisible();
        await expect(canvas.getByText("Resolved public")).toBeVisible();
        await expect(canvas.getByText("Unresolved")).toBeVisible();
        await expect(canvas.getByText("Unscoped")).toBeVisible();
        await userEvent.click(canvas.getByRole("button", { name: "Bucket details" }));
        const buckets = within(await canvas.findByRole("list", { name: "Arrivals by bucket" }));
        await expect(buckets.getAllByRole("listitem")).toHaveLength(96);
        const [first, , , , repeated] = buckets.getAllByRole("listitem");
        await expect(first).toHaveTextContent(/03:00:00 GMT\+3/);
        await expect(repeated).toHaveTextContent(/03:00:00 GMT\+2/);
        await expect(buckets.getByText("2 dB · n = 3")).toBeVisible();
        await expect(buckets.getAllByText(/No samples · n = 0/)).toHaveLength(188);
        await userEvent.click(canvas.getByRole("button", { name: /Path lengths/ }));
        const paths = within(await canvas.findByRole("table", { name: /Path lengths/ }));
        for (const name of [
            "Flood history 1 1 byte 2",
            "Direct remaining route 2 2 bytes 2",
            "Trace progress 0 1 byte 1",
            "Empty path 0 1 byte 1",
            "Unknown path Unknown Unknown 1",
        ]) {
            await expect(paths.getByRole("row", { name })).toBeVisible();
        }
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        const result = await agent.act({
            steps: [
                { ref: "Traffic period", action: "setValue", args: ["7d"] },
                { ref: "Receiving region", action: "setValue", args: ["KUN"] },
                { ref: "Observer", action: "setValue", args: ["Hilltop"] },
                { ref: "Packet type", action: "setValue", args: ["Group text"] },
            ],
        });
        await expect(result.ok, result.error?.message).toBe(true);
        await canvas.findByText("No stored receptions match this selection.");
        const link = await canvas.findByRole("link", { name: "View receptions" });
        const search = new URL(link.getAttribute("href")!, document.baseURI).searchParams;
        await expect(search.get("observerIds")).toBe(JSON.stringify([observerId]));
        await expect(search.get("regionCodes")).toBe('["KUN"]');
        await expect(search.get("packetTypes")).toBe('["GROUP_TEXT"]');
    },
};
