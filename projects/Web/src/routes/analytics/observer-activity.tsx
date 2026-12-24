"use client";

import { Button } from "@ui-sdk/react/button";
import { useState } from "react";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import type { FloodOverlapMode, MeshPacketType } from "../../generated/graphql";
import { usePacketFilterOptions } from "../../receptions/use-packet-filter-options";
import { ListFilter } from "../nodes/list-filter";
import { observerName } from "../nodes/observer-values";
import { ObservationPeriod, type Period } from "../observation-period";
import { filterChoices, packetTypeChoices } from "./mesh-traffic";
import { ObserverReport } from "./observer-report";
import { useObserverChoices, useObserverComparison } from "./use-observer-comparison";
import "./observer-activity.css";

export type ObserverChoice = NonNullable<ReturnType<typeof useObserverChoices>["data"]>[number];

function observerOptions(observers: ObserverChoice[]) {
    const names = new Map<string, number>();
    const choices = observers.map((observer) => {
        const name = observerName(observer.name, observer.publicKey);
        names.set(name, (names.get(name) ?? 0) + 1);
        return { name, observer };
    });
    return choices
        .map(({ name, observer }) => {
            const label = names.get(name) === 1 ? name : `${name} · ${observer.publicKey}`;
            return { value: observer.id, label, observer };
        })
        .sort((left, right) => left.label.localeCompare(right.label));
}

export function ObserverActivity({ active }: { active: boolean }) {
    const [period, setPeriod] = useState<Period>("24h");
    const [region, setRegion] = useState("");
    const [type, setType] = useState<MeshPacketType | "">("");
    const [a, setA] = useState("");
    const [b, setB] = useState("");
    const [mode, setMode] = useState<FloodOverlapMode>("WIRE_PACKET");
    const choices = useObserverChoices(active);
    const options = usePacketFilterOptions(active);
    const filter = {
        regionCodes: region ? [region] : undefined,
        packetTypes: type ? [type] : undefined,
    };
    const query = useObserverComparison(period, filter, a, b, mode, active);
    if (!active) return null;
    const items = observerOptions(choices.data ?? []);
    const first = items.filter(({ value }) => value !== b);
    const second = items.filter(({ value }) => value !== a);
    return (
        <>
            <h2>Observer activity</h2>
            <p>
                Choose an observer to inspect its receptions. Add a second to compare flood traffic.
            </p>
            {choices.isPending && <LoadingState label="Loading observers" />}
            {choices.isError && (
                <SectionError
                    title="Couldn’t load observers"
                    description="Observer choices and current reports may be out of date."
                    retryLabel="Retry observers"
                    onRetry={() => void choices.refetch()}
                />
            )}
            {choices.isSuccess && !items.length && <p role="status">No observers available.</p>}
            {(items.length > 0 || a) && (
                <div
                    className="analytics-filters observer-pair"
                    role="group"
                    aria-label="Observers"
                >
                    <ListFilter
                        label="Observer A"
                        items={filterChoices("Choose an observer", first, a)}
                        value={a}
                        onChange={(id) => {
                            setA(id);
                            if (!id) setB("");
                        }}
                    />
                    {a && (
                        <ListFilter
                            label="Observer B (optional)"
                            items={filterChoices("No comparison", second, b)}
                            value={b}
                            onChange={setB}
                        />
                    )}
                    {b && (
                        <Button
                            className="observer-swap"
                            onClick={() => {
                                setA(b);
                                setB(a);
                            }}
                        >
                            Swap observers
                        </Button>
                    )}
                </div>
            )}
            {a && (
                <>
                    <div className="analytics-filters" role="group" aria-label="Activity filters">
                        <div>
                            <span>Period</span>
                            <ObservationPeriod
                                label="Activity period"
                                value={period}
                                onChange={setPeriod}
                            />
                        </div>
                        <ListFilter
                            label="Receiving region"
                            items={filterChoices("All regions", options.data?.regions, region)}
                            value={region}
                            onChange={setRegion}
                        />
                        <ListFilter<MeshPacketType | "">
                            label="Packet type"
                            items={packetTypeChoices}
                            value={type}
                            onChange={setType}
                        />
                    </div>
                    {options.isPending && <p role="status">Loading regions…</p>}
                    {options.isError && (
                        <SectionError
                            title="Couldn’t load regions"
                            description="Activity still reflects the selected filters."
                            retryLabel="Retry regions"
                            onRetry={() => void options.refetch()}
                        />
                    )}
                    {b && (
                        <div className="analytics-filters observer-mode">
                            <ListFilter<FloodOverlapMode>
                                label="Flood comparison"
                                items={[
                                    { value: "WIRE_PACKET", label: "Exact flood packets" },
                                    { value: "SHARED_PAYLOAD", label: "Shared flood payloads" },
                                ]}
                                value={mode}
                                onChange={setMode}
                            />
                            <p>
                                {mode === "WIRE_PACKET"
                                    ? "Each distinct wire packet counts once per observer. Alternate paths count separately."
                                    : "Each distinct payload counts once per observer, even across alternate paths."}{" "}
                                Both modes include one-byte hop prefixes.
                            </p>
                        </div>
                    )}
                    {query.isPending ? (
                        <LoadingState label="Loading observer activity" />
                    ) : query.isError ? (
                        <SectionError
                            title="Couldn’t load observer activity"
                            description="Try again or change the selection."
                            retryLabel="Retry activity"
                            onRetry={() => void query.refetch()}
                        />
                    ) : (
                        <ObserverReport
                            data={query.data}
                            selected={[a, b].map(
                                (id) =>
                                    items.find((item) => item.value === id) ?? {
                                        value: id,
                                        label: id,
                                    },
                            )}
                        />
                    )}
                </>
            )}
        </>
    );
}
