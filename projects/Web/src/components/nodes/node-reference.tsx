import { Avatar, AvatarFallback } from "@ui-sdk/react/avatar";
import type { ReactNode } from "react";
import { PublicKey } from "../public-key";
import { LucideGlyph } from "../ui/lucide-glyph";
import type { NodeIdentity } from "./node-role";
import { NodeRoleBadge } from "./node-role-badge";
import "./node-reference.css";

const graphemes = new Intl.Segmenter(undefined, { granularity: "grapheme" });
const avatarTones = ["blue", "green", "amber", "violet"];

export function NodeNameAvatar({ name, publicKey }: { name: string; publicKey?: string }) {
    const parts = Array.from(graphemes.segment(name), ({ segment }) => segment);
    const emoji = parts.find((part) =>
        /\p{Extended_Pictographic}|\p{Regional_Indicator}|\u20e3/u.test(part),
    );
    const initials = name
        .replace(/^LT-\S{2}\s+/iu, "")
        .match(/[\p{L}\p{N}][\p{L}\p{M}\p{N}]*/gu)
        ?.slice(0, 2)
        .map((word) => graphemes.segment(word).containing(0)?.segment.toUpperCase())
        .join("");
    let tone = 0;
    for (const char of publicKey ?? "")
        tone = (tone * 31 + char.charCodeAt(0)) % avatarTones.length;
    return (
        <Avatar aria-hidden="true" className="node-overview-avatar" data-tone={avatarTones[tone]}>
            <AvatarFallback>{emoji || initials || parts[0]}</AvatarFallback>
        </Avatar>
    );
}

export function NodeReference({
    name,
    publicKey,
    role,
    observer,
    avatar,
    topRight,
    linked,
}: Pick<NodeIdentity, "role" | "observer"> & {
    name: string;
    publicKey?: string;
    avatar?: boolean;
    topRight?: ReactNode;
    linked: boolean;
}) {
    return (
        <span className="node-reference">
            {avatar && <NodeNameAvatar name={name} publicKey={publicKey} />}
            <span className="node-reference-body">
                <span className="node-reference-heading">
                    <strong>
                        <bdi>{name}</bdi>
                    </strong>
                    {topRight}
                </span>
                <span className="node-identity-subtitle">
                    <NodeRoleBadge role={role} observer={observer} />
                    {publicKey && <PublicKey value={publicKey} />}
                </span>
            </span>
            <span className="node-reference-arrow" aria-hidden="true">
                {linked && <LucideGlyph name="arrow-up-right" />}
            </span>
        </span>
    );
}
