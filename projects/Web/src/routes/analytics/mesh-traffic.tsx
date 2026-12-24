"use client";

import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { useState } from "react";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import type { MeshPacketType } from "../../generated/graphql";
import { packetTypes } from "../../receptions/packet-data";
import { usePacketFilterOptions } from "../../receptions/use-packet-filter-options";
import { ListFilter } from "../nodes/list-filter";
import { ObservationPeriod, type Period } from "../observation-period";
import { trafficTimeZoneLabel } from "../packets/packet-traffic-receptions";
import { TrafficBreakdowns } from "./traffic-breakdowns";
import { ArrivalRange, TrafficTrends } from "./traffic-trends";
import { useMeshTraffic } from "./use-mesh-traffic";
import "./mesh-traffic.css";

export const packetTypeChoices = [
    { value: "" as const, label: "All types" },
    ...Object.values(packetTypes).map(([value, label]) => ({ value, label })),
];

export function filterChoices(
    all: string,
    options: { value: string; label: string }[] = [],
    selected: string,
) {
    const choices = [{ value: "", label: all }, ...options];
    if (!choices.some(({ value }) => value === selected))
        choices.push({ value: selected, label: selected });
    return choices;
}

export function MeshTraffic({ active }: { active: boolean }) {
    const [period, setPeriod] = useState<Period>("24h");
    const [region, setRegion] = useState("");
    const [observer, setObserver] = useState("");
    const [type, setType] = useState<MeshPacketType | "">("");
    const options = usePacketFilterOptions(active);
    const filter = {
        regionCodes: region ? [region] : undefined,
        observerIds: observer ? [observer] : undefined,
        packetTypes: type ? [type] : undefined,
    };
    const query = useMeshTraffic(period, filter, active);
    if (!active) return null;
    const result = query.isSuccess ? query.data : undefined;
    return (
        <>
            <div className="traffic-heading">
                <h2>Traffic and signal</h2>
                {result ? (
                    <Button
                        render={
                            <Link
                                to="/packets"
                                search={{
                                    ...filter,
                                    from: result.from,
                                    to: result.to,
                                    packetMode: "receptions",
                                }}
                            />
                        }
                    >
                        View receptions
                    </Button>
                ) : (
                    <span aria-hidden="true">View receptions</span>
                )}
            </div>
            <div className="analytics-filters" role="group" aria-label="Mesh traffic filters">
                <div>
                    <span>Period</span>
                    <ObservationPeriod label="Traffic period" value={period} onChange={setPeriod} />
                </div>
                <ListFilter
                    label="Receiving region"
                    items={filterChoices("All regions", options.data?.regions, region)}
                    value={region}
                    onChange={setRegion}
                />
                <ListFilter
                    label="Observer"
                    items={filterChoices("All observers", options.data?.observers, observer)}
                    value={observer}
                    onChange={setObserver}
                />
                <ListFilter<MeshPacketType | "">
                    label="Packet type"
                    items={packetTypeChoices}
                    value={type}
                    onChange={setType}
                />
            </div>
            {options.isPending && <p role="status">Loading regions and observers…</p>}
            {options.isError && (
                <SectionError
                    title="Couldn’t load regions and observers"
                    description="Traffic still reflects the selected filters."
                    retryLabel="Retry filter options"
                    onRetry={() => void options.refetch()}
                />
            )}
            {query.isPending ? (
                <LoadingState label="Loading mesh traffic" />
            ) : query.isError ? (
                <SectionError
                    title="Couldn’t load mesh traffic"
                    description="Try again or change the filters."
                    onRetry={() => void query.refetch()}
                />
            ) : (
                <TrafficReport {...query.data} />
            )}
        </>
    );
}

export type Traffic = NonNullable<ReturnType<typeof useMeshTraffic>["data"]>;

function TrafficReport({ from, to, summary, trend, distributions }: Traffic) {
    return (
        <>
            <p>
                Server arrivals · {trafficTimeZoneLabel} time · <ArrivalRange from={from} to={to} />
            </p>
            {[summary, trend, distributions].some((part) => part.historyCoverage === "UNKNOWN") && (
                <p>History coverage is unknown. Gaps don’t necessarily mean the mesh was quiet.</p>
            )}
            {Number(summary.receptionCount) === 0 ? (
                <p role="status">No stored receptions match this selection.</p>
            ) : (
                <>
                    <TrafficTrends summary={summary} trend={trend} />
                    <TrafficBreakdowns summary={summary} distributions={distributions} />
                </>
            )}
        </>
    );
}
