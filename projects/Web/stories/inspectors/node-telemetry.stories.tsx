import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, within } from "storybook/test";
import { NodeTelemetry } from "../../src/routes/nodes/node-telemetry";
import type { TelemetrySeries, TelemetryStats } from "../../src/routes/nodes/use-node-telemetry";
import "../../src/routes/nodes/node-overview.css";
import { InspectorEnvironment } from "./inspector-environment";

const agent = createAgent();
const now = "2026-11-20T16:00:00Z";
const empty: TelemetryStats = {
    sampleCount: 0,
    lastValue: null,
    minimum: null,
    maximum: null,
    average: null,
    change: null,
    coveredSeconds: null,
    utilizationPercent: null,
    resets: null,
    stateChanges: null,
};

function telemetry(hours: number, intervalSeconds: number) {
    const start = Date.parse(now) - hours * 3600000;
    const at = (index: number) => new Date(start + index * intervalSeconds * 1000).toISOString();
    const count = (hours * 3600) / intervalSeconds;
    const sampledAt = "2026-11-20T15:50:00Z";
    const arrivedAt = "2026-11-20T15:51:00Z";
    function series(
        metric: string,
        kind: TelemetrySeries["kind"],
        unit: string,
        value: number,
        stats: Partial<TelemetryStats>,
    ): TelemetrySeries {
        const summary = { ...empty, sampleCount: 2, lastValue: value, ...stats };
        return {
            metric,
            kind,
            unit,
            source: "OBSERVER_STATUS",
            observerId: null,
            preferred: true,
            latest: { value, sampledAt, arrivedAt, reporterNodeId: "north" },
            summary,
            buckets: Array.from({ length: count }, (_, index) => ({
                ...(index === count - 1 ? summary : empty),
                from: at(index),
                to: at(index + 1),
            })),
        };
    }
    const battery = series("BATTERY_VOLTAGE", "GAUGE", "V", 3.8, {
        minimum: 3.6,
        maximum: 3.8,
        average: 3.7,
    });
    const older = series("TEMPERATURE", "GAUGE", "°C", 8, {
        minimum: 8,
        maximum: 8,
        average: 8,
        sampleCount: 1,
    });
    const earlier = "2026-11-18T16:00:00Z";
    function signal(observerId: string, value: number): TelemetrySeries {
        return {
            ...series("SNR", "GAUGE", "dB", value, {
                minimum: value,
                maximum: value,
                average: value,
                sampleCount: 1,
            }),
            source: "DIRECT_ADVERT",
            latest: { value, sampledAt: null, arrivedAt, reporterNodeId: null },
            observerId,
        };
    }
    return {
        from: at(0),
        to: now,
        intervalSeconds,
        series: [
            {
                ...series("BATTERY_VOLTAGE", "GAUGE", "V", 3.5, {
                    minimum: 3.5,
                    maximum: 3.5,
                    average: 3.5,
                    sampleCount: 1,
                }),
                preferred: false,
            },
            {
                ...battery,
                source: "SIGNED_SENSOR_ADVERT",
                latest: { ...battery.latest, reporterNodeId: "river" },
            },
            series("TRANSMIT_AIRTIME", "COUNTER", "s", 40, {
                change: 6,
                coveredSeconds: 60,
                utilizationPercent: 10,
            }),
            series("PACKETS_SENT", "COUNTER", "packets", 7, {
                change: 0,
                coveredSeconds: 60,
            }),
            series("UPTIME", "DURATION", "s", 30, { resets: 1 }),
            series("CHARGING", "STATE", "boolean", 0, { stateChanges: 1 }),
            {
                ...older,
                latest: { ...older.latest, sampledAt: earlier, arrivedAt: earlier },
                summary: hours === 24 ? empty : older.summary,
                buckets: older.buckets.map(({ from, to }) => ({
                    ...(Date.parse(from) === Date.parse(earlier) ? older.summary : empty),
                    from,
                    to,
                })),
            },
            signal("hill", 0),
            signal("west", -3),
        ] satisfies TelemetrySeries[],
    };
}

function fixture(fail: boolean) {
    return new QueryClient({
        defaultOptions: {
            queries: {
                retry: false,
                persister: (_, { queryKey }) => {
                    if (queryKey[0] === "packet-reception-filter-options")
                        return {
                            observers: [
                                { value: "hill", label: "Hilltop" },
                                { value: "west", label: "Riverside" },
                            ],
                            regions: [],
                        };
                    if (queryKey[0] !== "node-telemetry") throw new Error("Missing fixture");
                    if (fail) {
                        fail = false;
                        throw new Error("Telemetry unavailable");
                    }
                    if (queryKey[2] === "24h") return telemetry(24, 900);
                    if (queryKey[2] === "7d") return telemetry(168, 7200);
                    if (queryKey[2] === "30d") return telemetry(720, 28800);
                    throw new Error("Unexpected period");
                },
            },
        },
    });
}

function Preview({ fail = false }: { fail?: boolean }) {
    const [client] = useState(() => fixture(fail));
    return (
        <InspectorEnvironment>
            <QueryClientProvider client={client}>
                <main className="nodes-overview" style={{ maxWidth: fail ? "20rem" : "52rem" }}>
                    <div className="nodes-overview-body">
                        <h1 className="ks-visually-hidden">Node details</h1>
                        <h2>North relay</h2>
                        <NodeTelemetry nodeId="north" now={now} />
                    </div>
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
    title: "Shared/Inspectors/Node telemetry",
    render: () => <Preview />,
} satisfies Meta;

export const ReadingsAndHistory: StoryObj = {
    play: async ({ canvas, userEvent }) => {
        const latest = within(await canvas.findByRole("list", { name: "Latest readings" }));
        await expect(latest.getByText("3.8 V")).toBeVisible();
        await expect(latest.queryByText("3.5 V")).not.toBeInTheDocument();
        await expect(latest.getByText("Signed sensor advert")).toBeVisible();
        await expect(latest.getByRole("link")).toHaveAttribute("href", "/nodes/river");
        await expect(await latest.findByText(/Received by Hilltop/)).toBeVisible();
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        const labels = entries.map((entry) => entry.label);
        for (const label of [
            "History metric",
            "Telemetry period",
            "Telemetry source",
            "Bucket details · Battery voltage · Observer status",
            "Bucket details · Battery voltage · Signed sensor advert",
        ])
            await expect(labels).toContain(label);
        await expect(canvas.getByText("3.7 V", { selector: "dd" })).toBeVisible();
        await choose("Telemetry source", "Observer status");
        await expect(latest.getByText("3.5 V")).toBeVisible();
        await expect(canvas.queryByText("3.8 V")).not.toBeInTheDocument();
        await choose("History metric", "Temperature");
        await expect(canvas.getByText("No samples in this period.")).toBeVisible();
        const coverage = canvas.getByText(/Period totals include older hourly summaries/);
        await expect(coverage).toBeVisible();
        await expect(coverage).toHaveTextContent(
            "with all samples in the period, even if they span chart intervals",
        );
        await expect(coverage).toHaveTextContent(
            "Each interval includes only summaries that fit entirely within it",
        );
        await expect(coverage).toHaveTextContent("Partial hours may be unavailable");
        await expect(latest.getByText("8 °C")).toBeVisible();
        canvas.getByRole("radio", { name: "24h" }).focus();
        await userEvent.keyboard("{ArrowRight}");
        await canvas.findByText(/2 h intervals/);
        await expect(latest.getByText("8 °C")).toBeVisible();
        await choose("Telemetry period", "30d");
        await canvas.findByText(/8 h intervals/);
        await choose("History metric", "Transmit airtime");
        await expect(canvas.getByText("10 %")).toBeVisible();
        await expect(canvas.getByText("60 s")).toBeVisible();
        await choose("History metric", "Packets sent");
        await expect(canvas.getByText("0 packets", { selector: "dd" })).toBeVisible();
        await choose("History metric", "Device uptime");
        await expect(canvas.getByText("Resets")).toBeVisible();
        await choose("History metric", "Charging");
        await expect(canvas.getByText("State changes")).toBeVisible();
        await choose("Telemetry source", "Direct advert");
        await expect(canvas.getByText(/only retained receptions/)).toBeVisible();
        await expect(canvas.getByText(/Gaps don’t mean zero/)).toBeVisible();
        await expect(canvas.getByRole("heading", { name: /Received by Riverside/ })).toBeVisible();
        const name = "SNR · Direct advert · Received by Hilltop";
        const result = await agent.act({
            steps: [{ ref: `Bucket details · ${name}`, action: "setOpen", args: [true] }],
        });
        await expect(result.ok, result.error?.message).toBe(true);
        const list = within(await canvas.findByRole("list", { name: `Intervals · ${name}` }));
        await expect(list.getAllByRole("listitem")).toHaveLength(90);
        await expect(list.getAllByText("No samples")).toHaveLength(89);
        await expect(list.getAllByText("0 dB")).toHaveLength(3);
    },
};

export const RetryOnNarrowScreen: StoryObj = {
    render: () => <Preview fail />,
    play: async ({ canvas }) => {
        await expect(await canvas.findByRole("alert")).toHaveTextContent(
            "Couldn’t load telemetry.",
        );
        const retry = await agent.act({ steps: [{ ref: "Retry telemetry", action: "press" }] });
        await expect(retry.ok, retry.error?.message).toBe(true);
        const telemetry = await canvas.findByRole("region", { name: "Telemetry" });
        await within(telemetry).findByRole("list", { name: "Latest readings" });
        await expect(telemetry.scrollWidth).toBeLessThanOrEqual(telemetry.clientWidth);
    },
};
