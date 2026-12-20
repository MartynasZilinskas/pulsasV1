import type { ReactNode } from "react";
import type { PacketGroup } from "../../receptions/packet-groups";
import { packetSummaryText, PacketSummaryContent } from "./packet-summary";
import type { PacketTableRow } from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { RouteBadge } from "./route-badge";
import "./packet-group-row.css";

const details = ["Summary", "Regions", "Obs", "Paths", "First heard"];
export const groupColumns = ["Code", "Type", "Transport", ...details];
export const stackedGroupColumns = ["Code", "Type / Transport", ...details];

const fittedColumns = [
    ["--transport-content", ".ks-route-badge"],
    ["--observer-content", ".packet-group-observers"],
    ["--paths-content", ".packet-group-paths"],
];

export function fitGroupColumns(table: HTMLTableElement) {
    const rem = parseFloat(getComputedStyle(document.documentElement).fontSize);
    const widths = fittedColumns.map(([, selector]) => {
        let width = 0;
        for (const element of table.querySelectorAll(selector)) {
            width = Math.max(width, element.getBoundingClientRect().width);
        }
        return Math.ceil(width) / rem;
    });
    // Keep the widest mounted values as virtualized rows scroll out of view.
    for (const [index, [property]] of fittedColumns.entries()) {
        const previous = parseFloat(table.style.getPropertyValue(property)) || 0;
        if (widths[index] > previous) table.style.setProperty(property, `${widths[index]}rem`);
    }
}

export function resetGroupColumns(table: HTMLTableElement) {
    for (const [property] of fittedColumns) table.style.removeProperty(property);
}

export function GroupColumnHeading({ title }: { title: string }) {
    const [primary, secondary] = title.split(" / ");
    return (
        <>
            {primary}
            {secondary && <span className="packet-group-secondary">{secondary}</span>}
        </>
    );
}

export function evidenceCount(value: number, full: number) {
    return value === full ? String(value) : `${value}/${full}`;
}

export function repeatLabel(count: number) {
    return `${count} possible repeat${count === 1 ? "" : "s"}`;
}

function GroupTransport({ row }: { row: PacketTableRow }) {
    if (!row.group) return <>—</>;
    if (row.group.routeTypes.length > 1) return <>Mixed</>;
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

export function GroupCells({ row, stacked }: { row: PacketTableRow; stacked: boolean }) {
    const { group } = row;
    const route = <GroupTransport row={row} />;
    const observers = observerCount(row);
    const paths = pathsLabel(group);
    return (
        <>
            <td>
                <code className="packet-reception-code" title={group?.displayAlias}>
                    {group?.displayAlias ?? "—"}
                </code>
            </td>
            <td className="packet-reception-type">
                {group ? <PacketTypeBadge code={row.packetType} passive /> : "—"}
                {stacked && <span className="packet-group-secondary">{route}</span>}
            </td>
            {!stacked && <td>{route}</td>}
            <td>
                <span className="packet-reception-summary" title={packetSummaryText(row.summary)}>
                    <PacketSummaryContent summary={row.summary} />
                </span>
            </td>
            <td>
                <span className="packet-reception-summary" title={row.region || "Unavailable"}>
                    {row.region || "Unavailable"}
                </span>
            </td>
            <td>
                <span className="packet-reception-summary" title={String(observers)}>
                    <span className="packet-group-observers">{observers}</span>
                </span>
            </td>
            <td aria-label={group ? undefined : "Paths unavailable"}>
                <span
                    className="packet-reception-summary"
                    title={group ? paths : "Paths unavailable"}
                >
                    <span className="packet-group-paths">{paths}</span>
                </span>
            </td>
        </>
    );
}

export function GroupCardContent({ row, age }: { row: PacketTableRow; age: ReactNode }) {
    const { group } = row;
    const observers = observerCount(row);
    return (
        <>
            <span className="packet-reception-card-top">
                <span className="ks-visually-hidden">
                    {group ? "View group overview" : "View standalone reception"}
                </span>
                <code className="packet-reception-code" title={group?.displayAlias}>
                    {group?.displayAlias ?? "—"}
                </code>
                {group && <PacketTypeBadge code={row.packetType} passive />}
            </span>
            <span className="packet-reception-card-summary">
                <PacketSummaryContent summary={row.summary} />
            </span>
            <span className="packet-reception-card-metadata">
                {group && <GroupTransport row={row} />}
                <span>{row.region || "Unavailable"}</span>
            </span>
            <span className="packet-reception-card-metadata">
                {observers} {observers === 1 ? "observer" : "observers"} ·{" "}
                {group
                    ? `${pathsLabel(group)} ${group.fullPathCount === 1 ? "path" : "paths"}`
                    : "Paths unavailable"}
            </span>
            <span className="packet-reception-card-metadata">First heard {age}</span>
        </>
    );
}
