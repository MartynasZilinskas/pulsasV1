import { useLayoutEffect, useRef, type ReactNode } from "react";
import type { PacketGroup } from "../../receptions/packet-groups";
import { packetSummaryText, PacketSummaryContent } from "./packet-summary";
import type { PacketTableRow } from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { RouteBadge } from "./route-badge";
import "./packet-group-row.css";

const details = ["Summary", "Regions", "Obs", "Paths", "First heard"];
export const groupColumns = ["Code", "Type", "Transport", ...details];
export const stackedGroupColumns = ["Code", "Type / Transport", ...details];

export function GroupColumnHeading({ title }: { title: string }) {
    const [primary, secondary] = title.split(" / ");
    return (
        <>
            {primary}
            {secondary && <span className="packet-group-secondary">{secondary}</span>}
        </>
    );
}

export function evidenceCount(value: number, full: number, prefix = "") {
    return value === full ? `${prefix}${value}` : `${prefix}${value}/${prefix}${full}`;
}

export function repeatLabel(count: number) {
    return `${count} possible repeat${count === 1 ? "" : "s"}`;
}

export function GroupCode({ group }: { group?: PacketGroup }) {
    if (group?.provisional && !group.displayAlias) {
        return (
            <span
                className="packet-reception-code"
                title="Open the group overview for the group code and full counts"
            >
                Live group
            </span>
        );
    }
    return (
        <code className="packet-reception-code" title={group?.displayAlias}>
            {group?.displayAlias ?? "—"}
        </code>
    );
}

function GroupTransport({ row }: { row: PacketTableRow }) {
    if (!row.group) return <>—</>;
    if (row.group.routeTypes.length > 1) return <span className="packet-group-mixed">Mixed</span>;
    return (
        <RouteBadge
            route={row.route}
            scope={row.scope}
            unresolvedScopeCode={row.unresolvedScopeCode}
            passive
        />
    );
}

function pathsLabel(group?: PacketGroup) {
    return group ? evidenceCount(group.pathCount, group.fullPathCount) : "—";
}

function observerCount(row: PacketTableRow) {
    return row.group?.observerCount ?? (row.observerId ? 1 : 0);
}

const pulseDuration = 900;
const fadeDuration = pulseDuration / 4;

function pulse(target: Element, id: string, highlight: Keyframe, base?: Keyframe) {
    const active = target.getAnimations().find((animation) => animation.id === id);
    if (active) {
        const elapsed = Number(active.currentTime);
        // Keep the rise uninterrupted. During the fade, mirror its progress onto
        // the symmetric rise so another update never flashes back to neutral.
        if (elapsed > fadeDuration)
            active.currentTime = Math.min(fadeDuration, pulseDuration - elapsed);
        return;
    }
    const rest = base ?? { backgroundColor: getComputedStyle(target).backgroundColor };
    target.animate(
        [
            { ...rest, easing: "ease-in-out" },
            { ...highlight, offset: fadeDuration / pulseDuration },
            { ...highlight, offset: 1 - fadeDuration / pulseDuration, easing: "ease-in-out" },
            rest,
        ],
        { id, duration: pulseDuration },
    );
}

function useGroupPulse(row: PacketTableRow) {
    const summary = useRef<HTMLSpanElement>(null);
    const previous = useRef(row);
    // Both lists key entries by row ID. Let their finite pulses expire on detached
    // nodes: querying animations mid-removal forces layout before spacers settle.
    useLayoutEffect(() => {
        const before = previous.current;
        previous.current = row;
        if (before === row || !before.group || !row.group || before.id !== row.id) return;

        const changed: string[] = [];
        if (before.group.displayAlias !== row.group.displayAlias)
            changed.push(".packet-reception-code");
        if (before.packetType !== row.packetType) changed.push(".ks-type-badge");
        const wasMixed = before.group.routeTypes.length > 1;
        const mixed = row.group.routeTypes.length > 1;
        if (
            mixed !== wasMixed ||
            (!mixed &&
                (before.route !== row.route ||
                    before.scope !== row.scope ||
                    (!row.scope && before.unresolvedScopeCode !== row.unresolvedScopeCode)))
        )
            changed.push(mixed ? ".packet-group-mixed" : ".ks-route-badge");
        if (packetSummaryText(before.summary) !== packetSummaryText(row.summary))
            changed.push(".packet-group-summary");
        if (before.region !== row.region) changed.push(".packet-group-regions");
        if (before.group.observerCount !== row.group.observerCount)
            changed.push(".packet-group-observers");
        if (pathsLabel(before.group) !== pathsLabel(row.group)) changed.push(".packet-group-paths");
        if (before.arrivedAt !== row.arrivedAt) changed.push(".packet-reception-age");
        if (
            !changed.length ||
            !matchMedia("(prefers-reduced-motion: no-preference) and (forced-colors: none)").matches
        )
            return;

        const entry = summary.current?.closest("[data-reception-id]");
        if (!entry) return;
        // Cards use outline for keyboard focus; table rows use cell borders instead.
        if (entry.matches("tr")) {
            const outline = { outlineStyle: "solid", outlineWidth: "2px", outlineOffset: "-4px" };
            pulse(
                entry,
                "packet-group-border",
                { ...outline, outlineColor: "var(--ks-accent)" },
                { ...outline, outlineColor: "transparent" },
            );
        } else {
            pulse(
                entry,
                "packet-group-border",
                { boxShadow: "inset 0 0 0 3px var(--ks-accent)" },
                { boxShadow: "none" },
            );
        }
        for (const value of entry.querySelectorAll(changed.join(","))) {
            pulse(value, "packet-group-value", {
                backgroundColor: "color-mix(in srgb, var(--ks-accent) 24%, transparent)",
            });
        }
    }, [row]);
    return summary;
}

export function GroupCells({ row, stacked }: { row: PacketTableRow; stacked: boolean }) {
    const { group } = row;
    const summary = useGroupPulse(row);
    const route = <GroupTransport row={row} />;
    const observers = observerCount(row);
    const paths = pathsLabel(group);
    const observerLabel = group?.provisional ? `${observers} observed live` : undefined;
    const pathLabel = group?.provisional ? `${paths} observed live` : undefined;
    return (
        <>
            <td>
                <GroupCode group={group} />
            </td>
            <td className="packet-reception-type">
                {group ? <PacketTypeBadge code={row.packetType} passive /> : "—"}
                {stacked && <span className="packet-group-secondary">{route}</span>}
            </td>
            {!stacked && <td>{route}</td>}
            <td>
                <span
                    ref={summary}
                    className="packet-reception-summary packet-group-summary"
                    title={packetSummaryText(row.summary)}
                >
                    <PacketSummaryContent summary={row.summary} />
                </span>
            </td>
            <td>
                <span
                    className="packet-reception-summary packet-group-regions"
                    title={row.region || "Unavailable"}
                >
                    {row.region || "Unavailable"}
                </span>
            </td>
            <td aria-label={observerLabel}>
                <span
                    className="packet-reception-summary"
                    title={observerLabel ?? String(observers)}
                >
                    <span className="packet-group-observers">
                        {group?.provisional && "≥"}
                        {observers}
                    </span>
                </span>
            </td>
            <td aria-label={group ? pathLabel : "Paths unavailable"}>
                <span
                    className="packet-reception-summary"
                    title={group ? (pathLabel ?? paths) : "Paths unavailable"}
                >
                    <span className="packet-group-paths">
                        {group?.provisional
                            ? evidenceCount(group.pathCount, group.fullPathCount, "≥")
                            : paths}
                    </span>
                </span>
            </td>
        </>
    );
}

export function GroupCardContent({ row, age }: { row: PacketTableRow; age: ReactNode }) {
    const { group } = row;
    const summary = useGroupPulse(row);
    const observers = observerCount(row);
    return (
        <>
            <span className="packet-reception-card-top">
                <span className="ks-visually-hidden">
                    {group ? "View group overview" : "View standalone reception"}
                </span>
                <GroupCode group={group} />
                {group && <PacketTypeBadge code={row.packetType} passive />}
            </span>
            <span ref={summary} className="packet-reception-card-summary packet-group-summary">
                <PacketSummaryContent summary={row.summary} />
            </span>
            <span className="packet-reception-card-metadata">
                {group && <GroupTransport row={row} />}
                <span className="packet-group-regions">{row.region || "Unavailable"}</span>
            </span>
            <span className="packet-reception-card-metadata">
                <span>
                    {group?.provisional && "Observed: "}
                    <span className="packet-group-observers">{observers}</span>{" "}
                    {observers === 1 ? "observer" : "observers"} ·{" "}
                    {group ? (
                        <>
                            <span className="packet-group-paths">{pathsLabel(group)}</span>{" "}
                            {group.fullPathCount === 1 ? "path" : "paths"}
                        </>
                    ) : (
                        "Paths unavailable"
                    )}
                </span>
            </span>
            <span className="packet-reception-card-metadata">
                {group?.provisional ? "First seen live" : "First heard"} {age}
            </span>
        </>
    );
}
