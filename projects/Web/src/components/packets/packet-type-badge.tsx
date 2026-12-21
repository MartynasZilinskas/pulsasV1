import { ExplainedBadge } from "../ui/explained-badge";
import { LucideGlyph, type LucideGlyphName } from "../ui/lucide-glyph";
import { packetTypeAppearance } from "./packet-type-palette";
import "./packet-type-badge.css";

type PacketType = {
    label: string;
    fullLabel?: string;
    glyph: LucideGlyphName;
    token: string;
    name: string;
    note?: string;
};

const packetTypes = {
    "0x00": { label: "Request", glyph: "arrow-up-right", token: "REQ", name: "Request" },
    "0x01": {
        label: "Response",
        glyph: "arrow-down-left",
        token: "RESPONSE",
        name: "Response to REQ or ANON_REQ",
    },
    "0x02": {
        label: "Text",
        fullLabel: "Text message",
        glyph: "message-square",
        token: "TXT_MSG",
        name: "Text message",
        note: "May also carry CLI commands or replies",
    },
    "0x03": {
        label: "Ack",
        fullLabel: "Acknowledgement",
        glyph: "check",
        token: "ACK",
        name: "Acknowledgement",
        note: "A packet acknowledgement, not a local delivery or read status",
    },
    "0x04": {
        label: "Advert",
        fullLabel: "Node advert",
        glyph: "radio",
        token: "ADVERT",
        name: "Node advertisement",
    },
    "0x05": {
        label: "Text",
        fullLabel: "Group text",
        glyph: "users",
        token: "GRP_TXT",
        name: "Group text message",
    },
    "0x06": {
        label: "Data",
        fullLabel: "Group data",
        glyph: "users",
        token: "GRP_DATA",
        name: "Group datagram",
    },
    "0x07": {
        label: "Anon req",
        fullLabel: "Anonymous request",
        glyph: "arrow-up-right",
        token: "ANON_REQ",
        name: "Anonymous request",
    },
    "0x08": {
        label: "Path",
        fullLabel: "Returned path",
        glyph: "route",
        token: "PATH",
        name: "Returned path",
    },
    "0x09": {
        label: "Trace",
        glyph: "waypoints",
        token: "TRACE",
        name: "Trace collecting per-hop SNR",
    },
    "0x0A": {
        label: "Multipart",
        glyph: "layers",
        token: "MULTIPART",
        name: "Part of a packet sequence",
    },
    "0x0B": {
        label: "Control",
        glyph: "settings-2",
        token: "CONTROL",
        name: "Control/discovery data",
    },
    "0x0C": {
        label: "Rsv 0xC",
        fullLabel: "Reserved 0x0C",
        glyph: "circle-dashed",
        token: "Reserved 0x0C",
        name: "Reserved payload type",
    },
    "0x0D": {
        label: "Rsv 0xD",
        fullLabel: "Reserved 0x0D",
        glyph: "circle-dashed",
        token: "Reserved 0x0D",
        name: "Reserved payload type",
    },
    "0x0E": {
        label: "Rsv 0xE",
        fullLabel: "Reserved 0x0E",
        glyph: "circle-dashed",
        token: "Reserved 0x0E",
        name: "Reserved payload type",
    },
    "0x0F": {
        label: "Custom",
        fullLabel: "Raw custom",
        glyph: "braces",
        token: "RAW_CUSTOM",
        name: "Custom payload; no standard format",
    },
} satisfies Record<string, PacketType>;

export type PacketTypeCode = keyof typeof packetTypes;

export function PacketTypeBadge({
    code,
    icons = true,
    passive = false,
    fullLabel = false,
}: {
    code?: PacketTypeCode;
    icons?: boolean;
    passive?: boolean;
    fullLabel?: boolean;
}) {
    const packet: PacketType | undefined = code ? packetTypes[code] : undefined;
    const label = fullLabel && packet?.fullLabel ? packet.fullLabel : packet?.label;
    const type = code && packet ? code : "unavailable";
    const { tone, color } = packetTypeAppearance(type);
    const glyph = icons && <LucideGlyph name={packet?.glyph ?? "circle-question-mark"} />;
    if (passive)
        return (
            <span
                className="ks-badge ks-type-badge"
                data-packet-type={code ?? "unavailable"}
                data-tone={tone}
                style={{ color }}
            >
                {glyph}
                <span>{label ?? "Unavailable"}</span>
            </span>
        );
    return (
        <ExplainedBadge
            className="ks-type-badge"
            data-packet-type={code ?? "unavailable"}
            data-tone={tone}
            style={{ color }}
            aria-label={packet ? undefined : "??? (unavailable)"}
            explanation={
                packet
                    ? `${packet.token} · ${packet.name} (${code})${packet.note ? `. ${packet.note}` : ""}`
                    : "Type unavailable"
            }
        >
            {glyph}
            <span>{label ?? "???"}</span>
        </ExplainedBadge>
    );
}
