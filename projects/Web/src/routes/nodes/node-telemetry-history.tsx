import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import type { ReactNode } from "react";
import { Arrival, ArrivalRange } from "../analytics/traffic-trends";
import { packetCount } from "./observer-values";
import type { TelemetrySeries, TelemetryStats } from "./use-node-telemetry";
import "../analytics/mesh-traffic.css";

const decimal = new Intl.NumberFormat(undefined, { maximumFractionDigits: 3 });

function amount(value: number | null, unit: string) {
    if (value === null) return "Unavailable";
    const formatted =
        value !== 0 && Math.abs(value) < 0.001 ? value.toPrecision(2) : decimal.format(value);
    return `${formatted} ${unit}`;
}

export function reading({ unit }: TelemetrySeries, value: number | null) {
    if (unit === "boolean" && value !== null) return value ? "Yes" : "No";
    return amount(value, unit);
}

function Stats({ series, stats }: { series: TelemetrySeries; stats: TelemetryStats }) {
    if (!stats.sampleCount) return <p>No samples</p>;
    const values = new Map([["Samples", packetCount(stats.sampleCount)]]);
    if (series.kind === "GAUGE") {
        values.set("Minimum", reading(series, stats.minimum));
        values.set("Average", reading(series, stats.average));
        values.set("Maximum", reading(series, stats.maximum));
    } else if (series.kind === "COUNTER") {
        values.set("Change", reading(series, stats.change));
        values.set("Covered time", amount(stats.coveredSeconds, "s"));
        if (series.metric === "TRANSMIT_AIRTIME" || series.metric === "RECEIVE_AIRTIME") {
            values.set("Utilization over covered time", amount(stats.utilizationPercent, "%"));
        }
    } else {
        values.set("Last value", reading(series, stats.lastValue));
        if (series.kind === "DURATION")
            values.set("Resets", stats.resets === null ? "Unavailable" : packetCount(stats.resets));
        if (series.kind === "STATE")
            values.set(
                "State changes",
                stats.stateChanges === null ? "Unavailable" : packetCount(stats.stateChanges),
            );
    }
    return (
        <dl className="telemetry-stats">
            {Array.from(values, ([label, value]) => (
                <div key={label}>
                    <dt>{label}</dt>
                    <dd>{value}</dd>
                </div>
            ))}
        </dl>
    );
}

function Trend({ series }: { series: TelemetrySeries }) {
    const field =
        series.kind === "GAUGE" ? "average" : series.kind === "COUNTER" ? "change" : "lastValue";
    const values = series.buckets.flatMap((bucket) => bucket[field] ?? []);
    if (!values.length) return <p>No valid intervals.</p>;
    const low = Math.min(...values);
    const high = Math.max(...values);
    const label = { average: "Average", change: "Change", lastValue: "Last value" }[field];
    return (
        <figure>
            <figcaption>{label} per interval · Gaps indicate unavailable readings.</figcaption>
            <div className="traffic-plot" aria-hidden="true">
                <div>
                    {series.buckets.map((bucket) => {
                        const value = bucket[field];
                        const position =
                            high === low ? 50 : ((Number(value) - low) / (high - low)) * 100;
                        return (
                            <span key={bucket.from}>
                                {value !== null && (
                                    <i
                                        className="traffic-point"
                                        style={{ bottom: `${position}%` }}
                                    />
                                )}
                            </span>
                        );
                    })}
                </div>
                {high === low ? (
                    <span className="traffic-constant">{reading(series, high)}</span>
                ) : (
                    <>
                        <span>{reading(series, high)}</span>
                        <span>{reading(series, low)}</span>
                    </>
                )}
            </div>
        </figure>
    );
}

export function History({
    series,
    label,
    children,
}: {
    series: TelemetrySeries;
    label: string;
    children: ReactNode;
}) {
    const { latest, summary, buckets } = series;
    return (
        <div className="telemetry-history">
            <h4>{label}</h4>
            <p>
                Latest: <strong>{reading(series, latest.value)}</strong>
                {children}
                {latest.sampledAt && (
                    <>
                        {" · Sampled "}
                        <Arrival value={latest.sampledAt} />
                    </>
                )}
                {" · Server arrival "}
                <Arrival value={latest.arrivedAt} />
            </p>
            {!summary.sampleCount ? (
                <p>No samples in this period.</p>
            ) : (
                <>
                    <Stats series={series} stats={summary} />
                    <Trend series={series} />
                    <Collapsible>
                        <CollapsibleTrigger
                            className="node-action"
                            aria-label={`Bucket details · ${label}`}
                        >
                            Bucket details
                        </CollapsibleTrigger>
                        <CollapsiblePanel>
                            <ol aria-label={`Intervals · ${label}`} tabIndex={0}>
                                {buckets.map((bucket) => (
                                    <li key={bucket.from}>
                                        <ArrivalRange {...bucket} />
                                        <Stats series={series} stats={bucket} />
                                    </li>
                                ))}
                            </ol>
                        </CollapsiblePanel>
                    </Collapsible>
                </>
            )}
        </div>
    );
}
