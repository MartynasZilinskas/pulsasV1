"use client";

import { Button } from "@ui-sdk/react/button";
import type { Ref } from "react";
import "./channel-browser.css";

export function ChannelMessageRow({
    sender,
    text,
    arrival,
    referenceTime,
    receptionCount,
    scopeName,
    unresolvedScopeCode,
    variants,
    observers,
    selected,
    onSelect,
    evidenceId,
    opensDialog,
    ref,
}: {
    sender: string | null;
    text: string;
    arrival: string;
    referenceTime?: number;
    receptionCount?: number;
    scopeName?: string;
    unresolvedScopeCode?: string;
    variants?: number;
    observers?: number;
    selected: boolean;
    evidenceId?: string;
    opensDialog?: boolean;
    onSelect: (trigger: HTMLElement) => void;
    ref?: Ref<HTMLButtonElement>;
}) {
    const arrivedAt = new Date(arrival);
    const minutes = Math.round((arrivedAt.getTime() - (referenceTime ?? Date.now())) / 60_000);
    const [amount, unit] =
        Math.abs(minutes) < 60
            ? ([minutes, "minute"] as const)
            : Math.abs(minutes) < 1440
              ? ([Math.round(minutes / 60), "hour"] as const)
              : ([Math.round(minutes / 1440), "day"] as const);
    const receptionCountLabel =
        receptionCount === undefined
            ? undefined
            : `${receptionCount} ${receptionCount === 1 ? "reception" : "receptions"}`;
    const scope = scopeName?.trim();
    const description = [
        `First arrived ${arrivedAt.toISOString()}`,
        receptionCountLabel,
        scope
            ? `MeshCore scope: ${scope}`
            : unresolvedScopeCode
              ? `Unresolved MeshCore scope: ${unresolvedScopeCode}`
              : undefined,
    ]
        .filter(Boolean)
        .join(" · ");
    const hasCounts = variants !== undefined && observers !== undefined;
    return (
        <Button
            ref={ref}
            className="channel-message-row"
            aria-description={description}
            aria-expanded={evidenceId ? selected : undefined}
            aria-pressed={evidenceId ? undefined : selected}
            aria-controls={selected ? evidenceId : undefined}
            aria-haspopup={opensDialog ? "dialog" : undefined}
            onClick={(event) => onSelect(event.currentTarget)}
        >
            <span className="channel-message-top">
                <span className="channel-message-sender">
                    <span className="ks-visually-hidden">Inspect message from </span>
                    {sender ?? "Unknown sender"}
                </span>{" "}
                {receptionCountLabel && (
                    <span className="channel-message-reception-count" aria-hidden="true">
                        {receptionCountLabel}
                    </span>
                )}
                <ChannelScopeBadge name={scope} code={unresolvedScopeCode} decorative />
                {hasCounts && (
                    <>
                        <span className="channel-message-counts">
                            {variants} {variants === 1 ? "variant" : "variants"} · {observers}{" "}
                            {observers === 1 ? "observer" : "observers"}
                        </span>{" "}
                    </>
                )}
            </span>{" "}
            <time
                className="channel-message-age"
                dateTime={arrival}
                title={`First arrived ${arrivedAt.toUTCString()}`}
            >
                {new Intl.RelativeTimeFormat("en", { numeric: "auto", style: "narrow" }).format(
                    amount,
                    unit,
                )}
            </time>{" "}
            <span className="channel-message-text">{text}</span>
            <span className="channel-message-cue" aria-hidden="true">
                Show packet →
            </span>
        </Button>
    );
}

export function ChannelScopeBadge({
    name,
    code,
    decorative,
}: {
    name?: string | null;
    code?: string | null;
    decorative?: boolean;
}) {
    if (!name && !code) return null;
    return (
        <span
            className="channel-message-scope"
            data-tone={name ? "green" : "amber"}
            aria-hidden={decorative}
        >
            {!decorative && (
                <span className="ks-visually-hidden">
                    {name ? "MeshCore scope: " : "Unresolved MeshCore scope: "}
                </span>
            )}
            <code>{name ?? code}</code>
        </span>
    );
}
