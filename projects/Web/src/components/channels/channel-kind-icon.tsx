import { LucideGlyph } from "../ui/lucide-glyph";
import "./channel-kind-icon.css";

const glyphs = {
    public: "radio",
    hashtag: "hash",
    "shared-key": "lock",
    unknown: "circle-question-mark",
} as const;
export type ChannelKind = keyof typeof glyphs;

export function ChannelKindIcon({ kind, size = 16 }: { kind: ChannelKind; size?: number }) {
    return (
        <span className="ks-channel-icon">
            <LucideGlyph name={glyphs[kind]} size={size} />
        </span>
    );
}
