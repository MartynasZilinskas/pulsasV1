"use client";

import { Button } from "@ui-sdk/react/button";
import { useMemo, useState, type ComponentProps, type ReactNode } from "react";
import { ReceptionAge } from "../../components/packets/packet-table";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import type { ObserverRecord } from "../../nodes/use-node-observers";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";
import { ListColumns, type ListSort } from "./list-parts";
import { DeviceUptime, observerName, packetCount, statusLabels } from "./observer-values";

export const observerColumns = [
    ["status", "Status"],
    ["name", "Name"],
    ["regionCode", "Region"],
    ["packetsLastHour", "Packets/hour"],
    ["totalPackets", "Total packets"],
    ["deviceUptimeSeconds", "Uptime"],
    ["lastStatusAt", "Last status"],
    ["lastPacketAt", "Last packet"],
] as const;

type ObserverSort = ListSort<(typeof observerColumns)[number][0]>;
const byText = new Intl.Collator("en", { numeric: true, sensitivity: "base" });
const timestamp = createTimestampFormatter(trafficTimeZone);

export function searchObservers(observers: readonly ObserverRecord[], query: string) {
    const text = query.trim().toLowerCase();
    if (!text) return observers;
    return observers.filter(({ name, status, regionCode, publicKey, id }) =>
        [name, status, regionCode, publicKey, id].some((value) =>
            value?.toLowerCase().includes(text),
        ),
    );
}

function sortedObservers(
    observers: readonly ObserverRecord[],
    { column, direction }: ObserverSort,
) {
    const order = direction === "ascending" ? 1 : -1;
    return [...observers].sort((a, b) => {
        const left = a[column];
        const right = b[column];
        if (left === null && right !== null) return 1;
        if (right === null && left !== null) return -1;
        let comparison = 0;
        if (typeof left === "number" && typeof right === "number") comparison = left - right;
        if (typeof left === "string" && typeof right === "string")
            comparison =
                column === "lastStatusAt" || column === "lastPacketAt"
                    ? Date.parse(left) - Date.parse(right)
                    : byText.compare(left, right);
        return comparison * order || a.id.localeCompare(b.id);
    });
}

export function ObserverTable({
    observers,
    now,
    rowProps,
    children,
}: {
    observers: readonly ObserverRecord[];
    now: number;
    rowProps: (nodeId: string | null, observerId: string) => ComponentProps<"tr">;
    children: ReactNode;
}) {
    const [sort, setSort] = useState<ObserverSort>({
        column: "packetsLastHour",
        direction: "descending",
    });
    const rows = useMemo(() => sortedObservers(observers, sort), [observers, sort]);
    const peak = rows.reduce((max, row) => Math.max(max, row.packetsLastHour ?? 0), 1);

    const referenceTime = new Date(now).toISOString();
    function age(value: string | null) {
        return value ? (
            <ReceptionAge
                arrivedAt={value}
                referenceTime={referenceTime}
                arrivalLabel={timestamp.format(Date.parse(value))}
            />
        ) : (
            "—"
        );
    }

    return (
        <table className="ks-data-table nodes-table observers-table" aria-label="Observers">
            <ListColumns columns={observerColumns} sort={sort} onSort={setSort} />
            <tbody>
                {children}
                {rows.map((observer) => {
                    const { id, nodeId, status, packetsLastHour, totalPackets, publicKey } =
                        observer;
                    const name = observerName(observer.name, publicKey);
                    return (
                        <tr key={id} data-status={status} {...rowProps(nodeId, id)}>
                            <td className="observer-status">{statusLabels[status]}</td>
                            <td className="nodes-name" title={publicKey}>
                                {nodeId ? (
                                    <Button
                                        className="node-row-action"
                                        tabIndex={-1}
                                        aria-label={`View node details for ${name}`}
                                    >
                                        {name}
                                    </Button>
                                ) : (
                                    name
                                )}
                            </td>
                            <td>{observer.regionCode ?? "—"}</td>
                            <td
                                className="observer-rate"
                                style={{
                                    backgroundSize: `${(100 * (packetsLastHour ?? 0)) / peak}% 100%`,
                                }}
                            >
                                {packetCount(packetsLastHour)}
                            </td>
                            <td className="observer-total">{packetCount(totalPackets)}</td>
                            <td className="observer-uptime">
                                <DeviceUptime seconds={observer.deviceUptimeSeconds} />
                            </td>
                            <td>{age(observer.lastStatusAt)}</td>
                            <td>{age(observer.lastPacketAt)}</td>
                        </tr>
                    );
                })}
            </tbody>
        </table>
    );
}
