"use client";

import { Button } from "@ui-sdk/react/button";
import { useState } from "react";
import { receptionAgeLabel } from "../../components/packets/packet-table";
import { useObserverLabels } from "../../receptions/use-packet-filter-options";
import { ArrivalRange } from "../analytics/traffic-trends";
import { ObservationPeriod, type Period } from "../observation-period";
import { ListFilter } from "./list-filter";
import { NodeLink } from "./node-link";
import { History, reading } from "./node-telemetry-history";
import { useNodeTelemetry, type TelemetrySeries } from "./use-node-telemetry";
import "./page.css";
import "./node-telemetry.css";

const sources = {
    OBSERVER_STATUS: "Observer status",
    SIGNED_SENSOR_ADVERT: "Signed sensor advert",
    DIRECT_ADVERT: "Direct advert",
};

function metricName(metric: string) {
    if (metric === "RSSI" || metric === "SNR") return metric;
    if (metric === "UPTIME") return "Device uptime";
    return metric[0] + metric.slice(1).toLowerCase().replaceAll("_", " ");
}

function seriesKey({ metric, source, observerId }: TelemetrySeries) {
    return `${metric}/${source}/${observerId}`;
}

function intervalLabel(seconds: number) {
    return seconds < 3600 ? `${seconds / 60} min` : `${seconds / 3600} h`;
}

function Reporter({ nodeId, series }: { nodeId: string; series: TelemetrySeries }) {
    const reporter = series.latest.reporterNodeId;
    if (series.observerId) return null;
    return (
        <>
            {" · Reporter: "}
            {!reporter ? "Unknown" : reporter === nodeId ? "This node" : <NodeLink id={reporter} />}
        </>
    );
}

export function NodeTelemetry({ nodeId, now }: { nodeId: string; now: string }) {
    const [period, setPeriod] = useState<Period>("24h");
    const [source, setSource] = useState("all");
    const [metric, setMetric] = useState("");
    const [previous, setPrevious] = useState<readonly TelemetrySeries[]>([]);
    const query = useNodeTelemetry(nodeId, period);
    const series = query.data?.series ?? previous;
    const labels = useObserverLabels(series.some((item) => item.observerId));
    const sourceOptions = [
        { value: "all", label: "All sources" },
        ...Object.entries(sources)
            .filter(([value]) => series.some((item) => item.source === value))
            .map(([value, label]) => ({ value, label })),
    ];
    const selected = sourceOptions.some((option) => option.value === source) ? source : "all";
    const filtered = series.filter((item) => selected === "all" || item.source === selected);
    const metrics = Array.from(new Set(filtered.map((item) => item.metric)), (value) => ({
        value,
        label: metricName(value),
    })).sort((a, b) => a.label.localeCompare(b.label));
    const active = metrics.some((option) => option.value === metric) ? metric : metrics[0]?.value;
    const history = filtered.filter((item) => item.metric === active);
    const latest = filtered
        .filter((item) => selected !== "all" || item.preferred)
        .sort(
            (a, b) => a.metric.localeCompare(b.metric) || seriesKey(a).localeCompare(seriesKey(b)),
        );

    function sourceName({ source, observerId }: TelemetrySeries) {
        if (!observerId) return sources[source];
        const name = labels.get(observerId);
        const duplicate =
            name &&
            series.some(
                (other) =>
                    other.observerId &&
                    other.observerId !== observerId &&
                    labels.get(other.observerId) === name,
            );
        const receiver = duplicate ? `${name} (${observerId})` : (name ?? observerId);
        return `${sources[source]} · Received by ${receiver}`;
    }

    return (
        <section className="node-telemetry" aria-label="Telemetry">
            <div className="node-section-title">
                <h3>Telemetry</h3>
                {series.length > 0 && (
                    <ListFilter
                        label="Telemetry source"
                        items={sourceOptions}
                        value={selected}
                        onChange={setSource}
                    />
                )}
            </div>
            {series.length > 0 && (
                <>
                    <h4>Latest readings</h4>
                    <ul className="telemetry-latest" aria-label="Latest readings" tabIndex={0}>
                        {latest.map((item) => {
                            const { sampledAt, arrivedAt, value } = item.latest;
                            const time = sampledAt ?? arrivedAt;
                            return (
                                <li key={seriesKey(item)}>
                                    <div>
                                        <span>{metricName(item.metric)}</span>
                                        <strong>{reading(item, value)}</strong>
                                    </div>
                                    <div>
                                        <span>
                                            <bdi title={item.observerId ?? undefined}>
                                                {sourceName(item)}
                                            </bdi>
                                            <Reporter nodeId={nodeId} series={item} />
                                        </span>
                                        <time dateTime={time} title={time}>
                                            {receptionAgeLabel(time, now)}
                                        </time>
                                    </div>
                                </li>
                            );
                        })}
                    </ul>
                    <div className="telemetry-controls">
                        <ListFilter
                            label="History metric"
                            items={metrics}
                            value={active}
                            onChange={setMetric}
                        />
                        <ObservationPeriod
                            label="Telemetry period"
                            value={period}
                            onChange={(next) => {
                                setPrevious(series);
                                setPeriod(next);
                            }}
                        />
                    </div>
                </>
            )}
            {query.isPending && (
                <p role="status">{series.length ? "Loading history…" : "Loading telemetry…"}</p>
            )}
            {query.isError && (
                <div className="node-retry">
                    <span role="alert">
                        {series.length
                            ? "Couldn’t refresh telemetry. Readings may be out of date."
                            : "Couldn’t load telemetry."}
                    </span>
                    <Button className="node-action" onClick={() => void query.refetch()}>
                        Retry telemetry
                    </Button>
                </div>
            )}
            {query.data && !series.length && !query.isError && (
                <p role="status">No telemetry recorded.</p>
            )}
            {query.data && history.length > 0 && (
                <>
                    <p>
                        {history[0].observerId ? "Server arrival" : "Sample time"} ·{" "}
                        {intervalLabel(query.data.intervalSeconds)} intervals, clipped at the edges
                        <br />
                        <ArrivalRange {...query.data} />
                        <br />
                        Retention limits can shorten history. Gaps don’t mean zero.{" "}
                        {history[0].observerId ? (
                            "Signal history uses only retained receptions."
                        ) : (
                            <>
                                Period totals include older hourly summaries with all samples in the
                                period, even if they span chart intervals. Each interval includes
                                only summaries that fit entirely within it. Partial hours may be
                                unavailable.
                            </>
                        )}
                    </p>
                    {history[0].kind === "COUNTER" && (
                        <p>
                            Device counters don’t measure observed forwarding. Each change and its
                            full elapsed time count at the later sample, even if the interval began
                            before this period. Reboots, counter drops and impossible airtime are
                            excluded. Gaps don’t imply continuous coverage.
                        </p>
                    )}
                    {history.map((item) => (
                        <History
                            key={seriesKey(item)}
                            series={item}
                            label={`${metricName(active)} · ${sourceName(item)}`}
                        >
                            <Reporter nodeId={nodeId} series={item} />
                        </History>
                    ))}
                </>
            )}
        </section>
    );
}
