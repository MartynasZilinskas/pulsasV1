import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { routeLabel } from "../../components/packets/route-badge";
import type {
    TrafficHistogramFragment,
    TrafficPathKind,
    TrafficScopeKind,
} from "../../generated/graphql";
import { packetTypes, routes } from "../../receptions/packet-data";
import { packetCount } from "../nodes/observer-values";
import type { Traffic } from "./mesh-traffic";

const scopeLabels = {
    PUBLIC: "Resolved public",
    UNSCOPED: "Unscoped",
    UNRESOLVED: "Unresolved",
    UNAVAILABLE: "Unavailable",
} satisfies Record<TrafficScopeKind, string>;
const pathLabels = {
    FLOOD_HISTORY: "Flood history",
    DIRECT_REMAINING_ROUTE: "Direct remaining route",
    TRACE_PROGRESS: "Trace progress",
    EMPTY: "Empty path",
    UNKNOWN: "Unknown path",
} satisfies Record<TrafficPathKind, string>;
const packetLabels = new Map(Object.values(packetTypes));

type Row = { label: string; count: unknown };

function Counts({
    title,
    rows,
    total,
    note,
}: {
    title: string;
    rows: Row[];
    total: number;
    note?: string;
}) {
    return (
        <div>
            <h4>{title}</h4>
            {note && <p>{note}</p>}
            {total ? (
                <dl className="traffic-counts" aria-label={title}>
                    {rows.map(({ label, count }) => (
                        <div key={label}>
                            <dt>{label}</dt>
                            <dd>
                                <span aria-hidden="true">
                                    <i style={{ width: `${(Number(count) / total) * 100}%` }} />
                                </span>
                                {packetCount(Number(count))}
                            </dd>
                        </div>
                    ))}
                </dl>
            ) : (
                <p>No samples</p>
            )}
        </div>
    );
}

function Histogram({
    title,
    histogram,
    source,
}: {
    title: string;
    histogram: TrafficHistogramFragment;
    source: string;
}) {
    const total = Number(histogram.sampleCount);
    const rows = histogram.buckets.map(({ lowerInclusive: low, upperExclusive: high, count }) => ({
        label: low === null ? `< ${high}` : high === null ? `≥ ${low}` : `${low} to < ${high}`,
        count,
    }));
    return (
        <Counts
            title={title}
            note={`${source} · n = ${packetCount(total)}`}
            total={total}
            rows={rows}
        />
    );
}

export function TrafficBreakdowns({
    summary,
    distributions,
}: Pick<Traffic, "summary" | "distributions">) {
    const { frameSizeBytes, snr, rssi, routing } = distributions;
    const total = Number(summary.receptionCount);
    return (
        <>
            <section aria-labelledby="mix-heading">
                <h3 id="mix-heading">Reception mix</h3>
                <div className="traffic-columns">
                    <Counts
                        title="Packet type"
                        total={total}
                        rows={summary.packetTypeCounts.map(({ packetType, count }) => ({
                            label: packetType ? packetLabels.get(packetType)! : "No linked packet",
                            count,
                        }))}
                    />
                    <Counts
                        title="Route type"
                        total={total}
                        rows={routing.routeCounts.map(({ routeType, count }) => ({
                            label: routeType ? routeLabel(routes[routeType]) : "No linked packet",
                            count,
                        }))}
                    />
                    <Counts
                        title="Scope"
                        total={total}
                        rows={routing.scopeCounts.map(({ kind, count }) => ({
                            label: scopeLabels[kind],
                            count,
                        }))}
                    />
                </div>
            </section>
            <RecordedPaths paths={routing.pathCounts} total={total} />
            <section aria-labelledby="histogram-heading">
                <h3 id="histogram-heading">Frame size and signal distributions</h3>
                <div className="traffic-columns">
                    <Histogram
                        title="Frame size (bytes)"
                        histogram={frameSizeBytes}
                        source="Distinct wire packets"
                    />
                    <Histogram title="SNR (dB)" histogram={snr} source="Reception readings" />
                    <Histogram title="RSSI (dBm)" histogram={rssi} source="Reception readings" />
                </div>
            </section>
        </>
    );
}

type Paths = Traffic["distributions"]["routing"]["pathCounts"];

function widths(bytes: number | null) {
    return bytes === null ? "Unknown" : `${bytes} ${bytes === 1 ? "byte" : "bytes"}`;
}

function RecordedPaths({ paths, total }: { paths: Paths; total: number }) {
    const kinds = new Map<TrafficPathKind, number>();
    const prefixes = new Map<number | null, number>();
    for (const { kind, widthBytes, count } of paths) {
        kinds.set(kind, (kinds.get(kind) ?? 0) + Number(count));
        prefixes.set(widthBytes, (prefixes.get(widthBytes) ?? 0) + Number(count));
    }
    return (
        <section aria-labelledby="paths-heading">
            <h3 id="paths-heading">Recorded paths</h3>
            <p>
                Each reception counts once. Direct lengths show the route still to travel, not
                completed hops. Traces record progress. Empty paths can still encode a prefix width.
            </p>
            <div className="traffic-columns">
                <Counts
                    title="Path kind"
                    total={total}
                    rows={Array.from(kinds, ([kind, count]) => ({
                        label: pathLabels[kind],
                        count,
                    }))}
                />
                <Counts
                    title="Prefix width"
                    total={total}
                    rows={Array.from(prefixes, ([bytes, count]) => ({
                        label: widths(bytes),
                        count,
                    }))}
                />
            </div>
            <Collapsible>
                <CollapsibleTrigger>Path lengths by kind and prefix width</CollapsibleTrigger>
                <CollapsiblePanel>
                    <table aria-label="Path lengths by kind and prefix width">
                        <thead>
                            <tr>
                                <th scope="col">Path kind</th>
                                <th scope="col">Length</th>
                                <th scope="col">Prefix</th>
                                <th scope="col">Receptions</th>
                            </tr>
                        </thead>
                        <tbody>
                            {paths.map(({ kind, length, widthBytes, count }) => (
                                <tr key={`${kind}/${length}/${widthBytes}`}>
                                    <th scope="row">{pathLabels[kind]}</th>
                                    <td>{length ?? "Unknown"}</td>
                                    <td>{widths(widthBytes)}</td>
                                    <td>{packetCount(Number(count))}</td>
                                </tr>
                            ))}
                        </tbody>
                    </table>
                </CollapsiblePanel>
            </Collapsible>
        </section>
    );
}
