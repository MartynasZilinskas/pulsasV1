import type { ChannelKind } from "../../src/components/channels/channel-kind-icon";

export const kinds = [
    {
        kind: "public",
        label: "Public channel",
        glyph: "radio",
        description: "The standard Public channel.",
    },
    {
        kind: "hashtag",
        label: "Hashtag channel",
        glyph: "hash",
        description: "Uses a shared key derived from the exact hashtag.",
    },
    {
        kind: "shared-key",
        label: "Shared-key channel",
        glyph: "lock",
        description: "Uses an explicitly supplied shared key.",
    },
    {
        kind: "unknown",
        label: "Unknown channel kind",
        glyph: "circle-question-mark",
        description: "The key origin is not identified.",
    },
] as const;

export const iconSizes = [16, 20, 24] as const;
export const referenceTime = Date.parse("2026-11-20T14:00:00Z");

export type Message = {
    sender: string | null;
    text: string;
    arrival: string;
    packetObservers?: readonly (readonly string[])[];
};

export const longMessage: Message = {
    sender: "Kaunas / portable field station with a long claimed sender name",
    text: `Synthetic diagnostic token: ${"0123456789ABCDEF".repeat(8)}\nEnd of diagnostic.`,
    arrival: "2026-11-20T13:56:00.000Z",
    packetObservers: [["Hill station", "River station"]],
};

type Channel = { name: string; kind: ChannelKind; messages: readonly Message[] };

export const channels = [
    {
        name: "Public",
        kind: "public",
        messages: [
            {
                sender: "Ieva",
                text: "Labas rytas! Anyone receiving from Kaunas?",
                arrival: "2026-11-20T12:58:00.000Z",
                packetObservers: [["Hill station"], ["Hill station"]],
            },
        ],
    },
    {
        name: "#baltics",
        kind: "hashtag",
        messages: [
            {
                sender: "Rūta",
                text: "Klaipėda received. Thanks for the reports!",
                arrival: "2026-11-20T13:00:00.000Z",
                packetObservers: [
                    ["Hill station", "River station"],
                    ["River station", "Harbour station"],
                ],
            },
        ],
    },
    {
        name: "Field test",
        kind: "shared-key",
        messages: [
            {
                sender: "Jonas",
                text: "Antenna adjusted; the link looks much better now.",
                arrival: "2026-11-20T13:52:00.123Z",
                packetObservers: [["Hill station"]],
            },
            {
                sender: null,
                text: "Packet text stays text: <b>diagnostic</b>",
                arrival: "2026-11-20T13:54:00.000Z",
            },
        ],
    },
    { name: "#off-grid", kind: "hashtag", messages: [] },
    { name: "Unidentified channel", kind: "unknown", messages: [] },
] satisfies readonly Channel[];
