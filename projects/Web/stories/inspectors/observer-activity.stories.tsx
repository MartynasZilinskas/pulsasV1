import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, within } from "storybook/test";
import "../../src/components/layout/app-shell.css";
import type { ObserverChoice } from "../../src/routes/analytics/observer-activity";
import type { Comparison } from "../../src/routes/analytics/observer-report";
import AnalyticsPage from "../../src/routes/analytics/page";
import { InspectorEnvironment } from "./inspector-environment";

const agent = createAgent();
const hill = "706d69b6-fba0-4d4a-8d55-f92bac784777";
const river = "22773009-2e47-4e15-95bb-f57d79725dff";
const observers: ObserverChoice[] = [
    {
        id: hill,
        name: "Hilltop",
        publicKey: "AA".repeat(32),
        status: "ONLINE",
        deviceUptimeSeconds: 950,
        uptimeSeconds: 120,
    },
    {
        id: river,
        name: "Riverside",
        publicKey: "BB".repeat(32),
        status: "OFFLINE",
        deviceUptimeSeconds: 60,
        uptimeSeconds: null,
    },
];
const start = Date.parse("2026-10-25T00:00:00Z");
const instant = (index: number) => new Date(start + index * 900000).toISOString();
const range = { from: instant(0), to: instant(96), historyCoverage: "UNKNOWN" } as const;
const missing = { average: null, sampleCount: 0 };

function activity(id: string): Comparison["first"] {
    const count = id === hill ? 24 : 12;
    const active = {
        receptionCount: count / 2,
        wirePacketCount: 4,
        sharedPayloadCount: 3,
        snr: { sampleCount: 3, average: id === hill ? 0 : -2 },
        rssi: id === hill ? { sampleCount: 2, average: -85 } : missing,
    };
    return {
        ...range,
        __typename: "MeshObserverActivitySummary",
        intervalSeconds: 900,
        receptionCount: count,
        wirePacketCount: 7,
        sharedPayloadCount: id === hill ? 5 : 4,
        firstArrivedAt: instant(0),
        lastArrivedAt: instant(72),
        directHearings: { receptionCount: 2, advertiserCount: 1, lastArrivedAt: instant(72) },
        snr: { ...active.snr, sampleCount: 6 },
        rssi: { ...active.rssi, sampleCount: active.rssi.sampleCount * 2 },
        packetTypeCounts: [
            { packetType: "ADVERT", count: 2 },
            { packetType: "GROUP_TEXT", count: count - 2 },
        ],
        buckets: Array.from({ length: 96 }, (_, index) => ({
            from: instant(index),
            to: instant(index + 1),
            ...(index === 0 || index === 72
                ? active
                : {
                      receptionCount: 0,
                      wirePacketCount: 0,
                      sharedPayloadCount: 0,
                      snr: missing,
                      rssi: missing,
                  }),
        })),
    };
}

function fixtureClient() {
    return new QueryClient({
        defaultOptions: {
            queries: {
                persister: (_, { queryKey: [query, period, filter, a, b, mode] }) => {
                    if (query === "path-quality")
                        return {
                            observers: [],
                            regions: [],
                            widths: [],
                            collisions: [],
                            minimumHopPrefixBytes: 2,
                        };
                    if (query === "observer-choices") return observers;
                    if (query === "packet-reception-filter-options")
                        return { regions: [{ value: "KUN", label: "KUN" }], observers: [] };
                    if (
                        query !== "observer-comparison" ||
                        typeof a !== "string" ||
                        typeof b !== "string" ||
                        (mode !== "SHARED_PAYLOAD" && mode !== "WIRE_PACKET")
                    )
                        throw new Error("Missing observer fixture");
                    const filtered = period !== "24h" || JSON.stringify(filter) !== "{}";
                    const from = instant(
                        period === "7d" ? -6 * 96 : period === "30d" ? -29 * 96 : 0,
                    );
                    function summary(id: string) {
                        if (!filtered) return activity(id);
                        return {
                            ...activity(id),
                            from,
                            receptionCount: 0,
                            wirePacketCount: 0,
                            sharedPayloadCount: 0,
                            firstArrivedAt: null,
                            lastArrivedAt: null,
                            directHearings: {
                                receptionCount: 0,
                                advertiserCount: 0,
                                lastArrivedAt: null,
                            },
                            packetTypeCounts: [],
                            snr: missing,
                            rssi: missing,
                            buckets: [],
                        };
                    }
                    const counts = filtered
                        ? {
                              onlyACount: 0,
                              bothCount: 0,
                              onlyBCount: 0,
                              unionCount: 0,
                              overlapFraction: null,
                          }
                        : mode === "SHARED_PAYLOAD"
                          ? {
                                onlyACount: a === hill ? 2 : 1,
                                bothCount: 3,
                                onlyBCount: b === hill ? 2 : 1,
                                unionCount: 6,
                                overlapFraction: 0.5,
                            }
                          : {
                                onlyACount: 3,
                                bothCount: 2,
                                onlyBCount: 3,
                                unionCount: 8,
                                overlapFraction: 0.25,
                            };
                    return {
                        from,
                        to: range.to,
                        first: summary(a),
                        second: b ? summary(b) : undefined,
                        overlap: b
                            ? {
                                  ...range,
                                  from,
                                  __typename: "MeshObserverFloodOverlap",
                                  observerAId: a,
                                  observerBId: b,
                                  mode,
                                  ...counts,
                              }
                            : undefined,
                    } satisfies Comparison;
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

async function choose(ref: string, label: string) {
    const entries = await agent.query({ within: ref });
    if ("error" in entries) throw new Error(entries.error);
    const option = entries[0]?.items?.find((item) => item.label === label);
    if (!option) throw new Error(`${ref} is missing ${label}`);
    const result = await agent.act({ steps: [{ ref, action: "setValue", args: [option.value] }] });
    await expect(result.ok, result.error?.message).toBe(true);
}

export default {
    title: "Shared/Inspectors/Observer activity",
    render: () => <Preview />,
} satisfies Meta;

export const CompareObservers: StoryObj = {
    play: async ({ canvas }) => {
        await canvas.findByRole("tab", { name: "Observers" });
        await choose("Analytics view", "Observers");
        await canvas.findByRole("combobox", { name: /Observer A/ });
        await choose("Observer A", "Hilltop");
        await canvas.findByRole("row", { name: "Receptions / hour 1" });
        await expect(
            canvas.queryByRole("heading", { name: "Flood overlap" }),
        ).not.toBeInTheDocument();
        await choose("Observer B (optional)", "Riverside");
        await canvas.findByText("25%");
        const table = within(canvas.getByRole("table", { name: "Recorded activity" }));
        for (const name of [
            "Receptions / hour 1 0.5",
            "Unique payloads 5 4",
            "Direct hearings 2 2",
            "Distinct advertisers 1 1",
            "Group text 22 10",
            "Device uptime (s) 950 60",
            "Connection uptime (s) 120 —",
        ]) {
            await expect(table.getByRole("row", { name })).toBeVisible();
        }
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        const labels = entries.map((entry) => entry.label);
        for (const name of [
            "Analytics view",
            "Observer A",
            "Observer B (optional)",
            "Swap observers",
            "Activity period",
            "Receiving region",
            "Packet type",
            "Flood comparison",
        ])
            await expect(labels).toContain(name);
        const a = within(
            canvas.getByRole("region", { name: "Traffic and signal trends · A · Hilltop" }),
        );
        const b = within(
            canvas.getByRole("region", { name: "Traffic and signal trends · B · Riverside" }),
        );
        await expect(a.getByText("0 dB")).toBeVisible();
        await expect(b.getByText("No samples")).toBeVisible();
        for (const observer of ["A · Hilltop", "B · Riverside"]) {
            const ref = `Bucket details · ${observer}`;
            await expect(labels).toContain(ref);
            const details = await agent.act({ steps: [{ ref, action: "setOpen", args: [true] }] });
            await expect(details.ok, details.error?.message).toBe(true);
            const buckets = await canvas.findByRole("list", {
                name: `Arrivals by bucket · ${observer}`,
            });
            await expect(within(buckets).getAllByRole("listitem")).toHaveLength(96);
        }
        await choose("Flood comparison", "Shared flood payloads");
        await canvas.findByText("50%");
        const swap = await agent.act({ steps: [{ ref: "Swap observers", action: "press" }] });
        await expect(swap.ok, swap.error?.message).toBe(true);
        await canvas.findByRole("row", { name: "Receptions / hour 0.5 1" });
        await choose("Observer B (optional)", "No comparison");
        await canvas.findByRole("row", { name: "Receptions / hour 0.5" });
        await choose("Activity period", "7d");
        await choose("Receiving region", "KUN");
        await choose("Packet type", "Group text");
        await expect(canvas.getByRole("radio", { name: "7d" })).toBeChecked();
        await expect(canvas.getByRole("combobox", { name: /Receiving region/ })).toHaveTextContent(
            "KUN",
        );
        await expect(canvas.getByRole("combobox", { name: /Packet type/ })).toHaveTextContent(
            "Group text",
        );
        await canvas.findByText(/Riverside: No stored receptions/);
        await choose("Receiving region", "All regions");
        await choose("Packet type", "All types");
        await choose("Activity period", "24h");
        await choose("Observer B (optional)", "Hilltop");
        await canvas.findByText("50%");
    },
};
