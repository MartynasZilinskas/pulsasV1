"use client";

import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { TabsPanel } from "@ui-sdk/react/tabs";
import { useState, type ReactNode } from "react";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import type { MeshPacketType } from "../../generated/graphql";
import { packetTypes } from "../../receptions/packet-data";
import { usePacketFilterOptions } from "../../receptions/use-packet-filter-options";
import { ListFilter } from "../nodes/list-filter";
import { ObservationPeriod, type Period } from "../observation-period";
import { trafficTimeZoneLabel } from "../packets/packet-traffic-receptions";
import { MeshOverview } from "./mesh-overview";
import { TrafficBreakdowns, TrafficDetails } from "./traffic-breakdowns";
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

export function MeshTraffic({ active, children }: { active: boolean; children: ReactNode }) {
    const [period, setPeriod] = useState<Period>("7d");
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
    const extraFilters = Number(!!observer) + Number(!!type);
    return (
        <>
            <Collapsible className="analytics-nav">
                {children}
                {active && (
                    <>
                        <span className="mesh-update" role="status">
                            {query.isPlaceholderData && "Updating mesh traffic…"}
                        </span>
                        <div
                            className="mesh-filters"
                            role="group"
                            aria-label="Mesh traffic filters"
                        >
                            <ListFilter
                                label="Receiving region"
                                items={filterChoices("All regions", options.data?.regions, region)}
                                value={region}
                                onChange={setRegion}
                            />
                            <ObservationPeriod
                                label="Traffic period"
                                value={period}
                                onChange={setPeriod}
                            />
                            <CollapsibleTrigger
                                aria-label="More filters"
                                title="Observer and packet type"
                                data-filtered={extraFilters || undefined}
                            >
                                <LucideGlyph name="settings-2" size={17} />
                                {extraFilters > 0 && <span>{extraFilters}</span>}
                            </CollapsibleTrigger>
                        </div>
                        <CollapsiblePanel className="analytics-filters mesh-extra-filters">
                            <ListFilter
                                label="Observer"
                                items={filterChoices(
                                    "All observers",
                                    options.data?.observers,
                                    observer,
                                )}
                                value={observer}
                                onChange={setObserver}
                            />
                            <ListFilter<MeshPacketType | "">
                                label="Packet type"
                                items={packetTypeChoices}
                                value={type}
                                onChange={setType}
                            />
                        </CollapsiblePanel>
                    </>
                )}
            </Collapsible>
            <TabsPanel
                value="traffic"
                className="mesh-traffic"
                aria-busy={query.isPlaceholderData || undefined}
                keepMounted
            >
                {active && (
                    <>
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
                            <TrafficReport {...query.data}>
                                <Button
                                    render={
                                        <Link
                                            to="/packets"
                                            search={{
                                                ...query.data.filter,
                                                from: query.data.from,
                                                to: query.data.to,
                                                packetMode: "receptions",
                                            }}
                                        />
                                    }
                                >
                                    View receptions
                                </Button>
                            </TrafficReport>
                        )}
                    </>
                )}
            </TabsPanel>
        </>
    );
}

export type Traffic = NonNullable<ReturnType<typeof useMeshTraffic>["data"]>;

function TrafficReport({
    from,
    to,
    summary,
    trend,
    distributions,
    children,
}: Traffic & { children: ReactNode }) {
    const empty = Number(summary.receptionCount) === 0;
    return (
        <>
            {empty ? (
                <p role="status">No stored receptions match this selection.</p>
            ) : (
                <>
                    <MeshOverview summary={summary} trend={trend} />
                    <TrafficBreakdowns summary={summary} distributions={distributions} />
                </>
            )}
            <footer className="mesh-notes">
                <div>
                    <p>
                        Server arrivals · {trafficTimeZoneLabel} time ·{" "}
                        <ArrivalRange from={from} to={to} />
                    </p>
                    {[summary, trend, distributions].some(
                        (part) => part.historyCoverage === "UNKNOWN",
                    ) && (
                        <p>
                            History coverage is unknown. Gaps don’t necessarily mean the mesh was
                            quiet.
                        </p>
                    )}
                </div>
                {children}
            </footer>
            {!empty && (
                <Collapsible>
                    <CollapsibleTrigger>Traffic, signal and path details</CollapsibleTrigger>
                    <CollapsiblePanel>
                        <TrafficTrends summary={summary} trend={trend} />
                        <TrafficDetails summary={summary} distributions={distributions} />
                    </CollapsiblePanel>
                </Collapsible>
            )}
        </>
    );
}
