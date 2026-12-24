import type { Meta, StoryObj } from "@storybook/react-vite";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createAgent } from "@ui-sdk/react/agent";
import { useState } from "react";
import { expect, waitFor } from "storybook/test";
import type { RepeaterTrafficSliceFragment } from "../../src/generated/graphql";
import { RepeaterTraffic } from "../../src/routes/nodes/repeater-traffic";
import "../../src/routes/nodes/node-overview.css";
import "../../src/routes/packets/packet-traffic-workspace.css";
import { InspectorEnvironment } from "./inspector-environment";

const agent = createAgent();
const nodeId = "2c63ad42-b656-42ef-aa8d-92fa53bececa";
const empty: RepeaterTrafficSliceFragment = {
    key: "network",
    lastForwardedAt: null,
    payloadCount: 0,
    wirePacketCount: 0,
    receptionCount: 0,
    advertPayloadCount: 0,
    advertWirePacketCount: 0,
    advertReceptionCount: 0,
    firstHopCount: 0,
    intermediateHopCount: 0,
    lastHopCount: 0,
    observerCount: 0,
    attributedPayloadCount: 0,
    totalPayloadCount: 0,
    coveredPayloadCount: 0,
};
const network = {
    key: "network",
    lastForwardedAt: "2026-11-18T12:23:00Z",
    payloadCount: 14,
    wirePacketCount: 17,
    receptionCount: 25,
    advertPayloadCount: 2,
    advertWirePacketCount: 3,
    advertReceptionCount: 4,
    firstHopCount: 10,
    intermediateHopCount: 6,
    lastHopCount: 11,
    observerCount: 3,
    attributedPayloadCount: 12,
    totalPayloadCount: 60,
    coveredPayloadCount: 45,
} satisfies RepeaterTrafficSliceFragment;

function trafficClient() {
    const client = new QueryClient({
        defaultOptions: {
            queries: {
                staleTime: Infinity,
                gcTime: Infinity,
                persister: () => {
                    throw new Error("Missing traffic fixture");
                },
            },
        },
    });
    for (const [period, from] of [
        ["24h", "2026-11-19"],
        ["7d", "2026-11-13"],
        ["30d", "2026-10-21"],
    ]) {
        const range = { nodeId, from: `${from}T14:00:00Z`, to: "2026-11-20T14:00:00Z" };
        const slice = period === "30d" ? { ...network, totalPayloadCount: 80 } : network;
        const traffic =
            period === "24h"
                ? { network: empty, regions: [], scopes: [] }
                : {
                      network: slice,
                      regions: [{ ...slice, key: "KUN" }],
                      scopes: [{ ...slice, key: "#Kaunas" }],
                  };
        client.setQueryData(["repeater-traffic", nodeId, period], { range, traffic });
    }
    return client;
}

function Preview() {
    const [client] = useState(trafficClient);
    return (
        <InspectorEnvironment>
            <QueryClientProvider client={client}>
                <main className="nodes-overview">
                    <div className="nodes-overview-body">
                        <h1 className="ks-visually-hidden">Node details</h1>
                        <h2>North relay</h2>
                        <RepeaterTraffic nodeId={nodeId} />
                    </div>
                </main>
            </QueryClientProvider>
        </InspectorEnvironment>
    );
}

export default {
    title: "Shared/Inspectors/Repeater traffic",
    render: () => <Preview />,
} satisfies Meta;

export const Participation: StoryObj = {
    play: async ({ canvas, userEvent }) => {
        const day = await canvas.findByRole("radio", { name: "24h", checked: true });
        await expect(canvas.getByText(/History coverage is unknown/)).toBeVisible();
        await expect(canvas.getAllByText("Unavailable")).toHaveLength(2);
        await expect(canvas.queryByRole("link")).not.toBeInTheDocument();
        day.focus();
        await userEvent.keyboard("{ArrowRight}");
        await expect(canvas.getByRole("radio", { name: "7d" })).toBeChecked();
        await expect(canvas.getByText(/Retained observations.*may have gaps/)).toBeVisible();
        await expect(canvas.getAllByText("Attribution coverage")).toHaveLength(3);
        await expect(canvas.getAllByText("20%")).toHaveLength(3);
        await expect(canvas.getAllByText(/75% · 45 of 60/)).toHaveLength(3);
        const entries = agent
            .snapshot()
            .filter((entry) => !entry.offPage && entry.component !== "more");
        for (const entry of entries) await expect(entry.label).toBeTruthy();
        const period = entries.find((entry) => entry.label === "Forwarding period");
        const month = period?.items?.find((item) => item.label === "30d");
        if (!month) throw new Error("Missing 30d forwarding option");
        const change = await agent.act({
            steps: [{ ref: "Forwarding period", action: "setValue", args: [month.value] }],
        });
        await expect(change.ok, change.error?.message).toBe(true);
        await waitFor(() => expect(canvas.getAllByText("15%")).toHaveLength(3));
        const links = [
            ["All traffic · Shared payloads", "groups", "ALL"],
            ["Forwarded adverts · Supporting receptions", "receptions", "ADVERT"],
            ["Region KUN · Receptions", "receptions", "ALL"],
            ["Scope #Kaunas · Non-advert payloads", "groups", "NON_ADVERT"],
        ];
        for (const [label, mode, kind] of links) {
            const link = canvas.getByRole("link", { name: new RegExp(label) });
            const params = new URL(link.getAttribute("href")!, document.baseURI).searchParams;
            await expect(params.get("packetMode")).toBe(mode);
            await expect(JSON.parse(params.get("forwarding")!)).toEqual({
                nodeId,
                kind,
                ...(label.startsWith("Scope") && { scopeKey: "#Kaunas" }),
            });
            await expect(params.get("regionCodes")).toBe(
                label.startsWith("Region") ? '["KUN"]' : null,
            );
            await expect(Date.parse(params.get("to")!) - Date.parse(params.get("from")!)).toBe(
                30 * 86400000,
            );
        }
    },
};
