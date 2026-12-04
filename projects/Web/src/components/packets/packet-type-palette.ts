import type { PacketTypeCode } from "./packet-type-badge";
import "./packet-type-palette.css";

const appearances = {
    "0x00": ["teal", "request"],
    "0x01": ["teal", "response"],
    "0x02": ["green", "text"],
    "0x03": ["amber", "ack"],
    "0x04": ["blue", "advert"],
    "0x05": ["green", "group-text"],
    "0x06": ["magenta", "group-data"],
    "0x07": ["teal", "anonymous-request"],
    "0x08": ["violet", "path"],
    "0x09": ["violet", "trace"],
    "0x0A": ["neutral", "other"],
    "0x0B": ["blue", "control"],
    "0x0C": ["neutral", "unavailable"],
    "0x0D": ["neutral", "unavailable"],
    "0x0E": ["neutral", "unavailable"],
    "0x0F": ["neutral", "other"],
    unavailable: ["neutral", "unavailable"],
} as const satisfies Record<PacketTypeCode | "unavailable", readonly [string, string]>;

export function packetTypeAppearance(code: PacketTypeCode | "unavailable") {
    const [tone, token] = appearances[code];
    const color = `var(--ks-packet-type-${token})`;
    return {
        tone,
        color,
        histogramColor: `color-mix(in oklab, ${color} var(--ks-packet-histogram-color-weight), var(--ks-paper))`,
    };
}
