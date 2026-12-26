import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { packetCount } from "../nodes/observer-values";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";
import type { Traffic } from "./mesh-traffic";

const timestamp = createTimestampFormatter(trafficTimeZone);
const axis = new Intl.DateTimeFormat(undefined, {
    timeZone: trafficTimeZone,
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    hourCycle: "h23",
});
const decimal = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
const volumes = [
    ["receptionCount", "Receptions"],
    ["wirePacketCount", "Wire packets"],
    ["sharedPayloadCount", "Shared payloads"],
] as const;
const signals = [
    ["snr", "SNR", "dB"],
    ["rssi", "RSSI", "dBm"],
] as const;

export function ArrivalRange({ from, to }: Pick<Traffic, "from" | "to">) {
    return (
        <>
            <Arrival value={from} /> – <Arrival value={to} />
        </>
    );
}

export function Arrival({ value }: { value: string | null }) {
    return value ? <time dateTime={value}>{timestamp.format(Date.parse(value))}</time> : "—";
}

function mean({ sampleCount, average }: Traffic["summary"]["snr"], unit: string) {
    return average === null || !Number(sampleCount)
        ? "No samples"
        : `${decimal.format(average)} ${unit}`;
}

export function rate(total: number, hours: number) {
    const hourly = total / hours;
    return hourly > 0 && hourly < 0.01 ? "<0.01" : decimal.format(hourly);
}

export function trafficInterval(seconds: number) {
    return seconds < 3600 ? `${seconds / 60} min` : `${seconds / 3600} h`;
}

export function TrafficTrends({ summary, trend }: Pick<Traffic, "summary" | "trend">) {
    return (
        <section aria-labelledby="trend-heading">
            <h3 id="trend-heading">Traffic and signal trends</h3>
            <p>
                Active observers:{" "}
                <strong>{packetCount(Number(summary.activeObserverCount))}</strong>
                {" · "}Active regions:{" "}
                <strong>{packetCount(Number(summary.activeRegionCount))}</strong>
            </p>
            <TrendSeries summary={summary} trend={trend} />
        </section>
    );
}

export function TrendSeries({
    summary,
    trend,
    observer,
}: {
    summary: Pick<
        Traffic["summary"],
        "receptionCount" | "wirePacketCount" | "sharedPayloadCount" | "snr" | "rssi"
    >;
    trend: Traffic["trend"];
    observer?: string;
}) {
    const { intervalSeconds, buckets, from, to } = trend;
    const hours = (Date.parse(to) - Date.parse(from)) / 3_600_000;
    const interval = trafficInterval(intervalSeconds);
    const peak = Math.max(0, ...buckets.map((bucket) => Number(bucket.receptionCount)));
    return (
        <>
            <p>
                Totals and hourly rates cover the full period. A wire packet or shared payload can
                appear in several buckets but counts only once in the total.
            </p>
            <dl className="traffic-trends">
                {volumes.map(([key, label]) => (
                    <div key={key}>
                        <dt>{label}</dt>
                        <dd>
                            <strong>{packetCount(Number(summary[key]))}</strong>
                            <span>{rate(Number(summary[key]), hours)} / hour</span>
                        </dd>
                        <dd>
                            <Plot buckets={buckets} metric={key} peak={peak} />
                        </dd>
                    </div>
                ))}
                {signals.map(([key, label, unit]) => (
                    <div key={key}>
                        <dt>Mean {label}</dt>
                        <dd>
                            <strong>{mean(summary[key], unit)}</strong>
                            <span>n = {packetCount(Number(summary[key].sampleCount))}</span>
                        </dd>
                        <dd>
                            <Plot buckets={buckets} metric={key} />
                        </dd>
                    </div>
                ))}
            </dl>
            <div className="traffic-axis" aria-hidden="true">
                <span>{axis.format(Date.parse(from))}</span>
                <span>{axis.format(Date.parse(to))}</span>
            </div>
            <p>
                UTC buckets · {interval} each, clipped at the edges. Dots show mean readings; gaps
                have no samples.
            </p>
            <Collapsible>
                <CollapsibleTrigger>
                    Bucket details{observer && ` · ${observer}`}
                </CollapsibleTrigger>
                <CollapsiblePanel>
                    <ol
                        className="traffic-details"
                        aria-label={
                            observer ? `Arrivals by bucket · ${observer}` : "Arrivals by bucket"
                        }
                    >
                        {buckets.map((bucket) => (
                            <li key={bucket.from}>
                                <ArrivalRange {...bucket} />
                                <dl>
                                    {volumes.map(([key, label]) => (
                                        <div key={key}>
                                            <dt>{label}</dt>
                                            <dd>{packetCount(Number(bucket[key]))}</dd>
                                        </div>
                                    ))}
                                    {signals.map(([key, label, unit]) => (
                                        <div key={key}>
                                            <dt>Mean {label}</dt>
                                            <dd>
                                                {mean(bucket[key], unit)} · n ={" "}
                                                {packetCount(Number(bucket[key].sampleCount))}
                                            </dd>
                                        </div>
                                    ))}
                                </dl>
                            </li>
                        ))}
                    </ol>
                </CollapsiblePanel>
            </Collapsible>
        </>
    );
}

function Plot({
    buckets,
    metric,
    peak,
}: {
    buckets: Traffic["trend"]["buckets"];
    metric: (typeof volumes)[number][0] | (typeof signals)[number][0];
    peak?: number;
}) {
    const values = buckets.map((bucket) => ({
        from: bucket.from,
        value:
            metric === "rssi" || metric === "snr" ? bucket[metric].average : Number(bucket[metric]),
    }));
    const samples = values.flatMap(({ value }) => (value === null ? [] : [value]));
    if (!samples.length) return null;
    const low = peak === undefined ? Math.min(...samples) : 0;
    const high = peak ?? Math.max(...samples);
    return (
        <div className="traffic-plot" aria-hidden="true">
            <div>
                {values.map(({ from, value }) => {
                    const position =
                        high === low ? 50 : ((Number(value) - low) / (high - low)) * 100;
                    return (
                        <span key={from}>
                            {value !== null &&
                                (peak === undefined ? (
                                    <i
                                        className="traffic-point"
                                        style={{ bottom: `${position}%` }}
                                    />
                                ) : (
                                    <i style={{ height: `${position}%` }} />
                                ))}
                        </span>
                    );
                })}
            </div>
            {high === low ? (
                <span className="traffic-constant">{decimal.format(high)}</span>
            ) : (
                <>
                    <span>{decimal.format(high)}</span>
                    <span>{decimal.format(low)}</span>
                </>
            )}
        </div>
    );
}
