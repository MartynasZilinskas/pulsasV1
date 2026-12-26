"use client";

import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { Toolbar, ToolbarButton } from "@ui-sdk/react/toolbar";
import { Tooltip, TooltipContent, TooltipTrigger } from "@ui-sdk/react/tooltip";
import type { ReactNode } from "react";
import { PacketTypeBadge, type PacketTypeCode } from "../../components/packets/packet-type-badge";
import { packetTypeAppearance } from "../../components/packets/packet-type-palette";
import { RouteBadge } from "../../components/packets/route-badge";
import "../../components/ui/badge.css";
import type {
    TrafficHistogramFragment,
    TrafficPathKind,
    TrafficScopeKind,
} from "../../generated/graphql";
import { packetTypes, routes } from "../../receptions/packet-data";
import { packetCount } from "../nodes/observer-values";
import type { Traffic } from "./mesh-traffic";
import "./traffic-breakdowns.css";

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
const packetCodes = new Map(
    Object.entries(packetTypes).map(([code, [name]]) => [name, code as PacketTypeCode]),
);
const percentage = new Intl.NumberFormat(undefined, { style: "percent", maximumFractionDigits: 1 });

type Row = { label: string; count: number };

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
                                    <i style={{ width: `${(count / total) * 100}%` }} />
                                </span>
                                {packetCount(count)}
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

function bins(histogram: TrafficHistogramFragment) {
    return histogram.buckets.map(({ lowerInclusive: low, upperExclusive: high, count }) => ({
        label: low === null ? `< ${high}` : high === null ? `≥ ${low}` : `${low} to < ${high}`,
        tick: low === null ? `<${high}` : high === null ? `≥${low}` : low,
        count: Number(count),
    }));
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
    return (
        <Counts
            title={title}
            note={`${source} · n = ${packetCount(total)}`}
            total={total}
            rows={bins(histogram)}
        />
    );
}

export function TrafficBreakdowns({
    summary,
    distributions,
}: Pick<Traffic, "summary" | "distributions">) {
    const { frameSizeBytes, routing } = distributions;
    const payloadRows = summary.packetTypeCounts.map(({ packetType, count }) => {
        const code = packetType ? packetCodes.get(packetType) : undefined;
        const { color, histogramColor } = packetTypeAppearance(code ?? "unavailable");
        return {
            key: packetType ?? "unlinked",
            count: Number(count),
            label: code ? (
                <PacketTypeBadge
                    code={code}
                    fullLabel={code === "0x05" || code === "0x06"}
                    passive
                />
            ) : (
                "No linked packet"
            ),
            color: `light-dark(oklch(from ${color} 62% calc(c * 1.12) h), ${histogramColor})`,
        };
    });
    const routeRows = routing.routeCounts.map(({ routeType, count }) => ({
        key: routeType ?? "unlinked",
        count: Number(count),
        label: routeType ? <RouteBadge route={routes[routeType]} passive /> : "No linked packet",
    }));
    return (
        <div className="mesh-mix">
            <div>
                <Ranking title="Payload types" rows={payloadRows} />
                <Scope slices={routing.scopeCounts} />
                <PacketSize histogram={frameSizeBytes} />
            </div>
            <div>
                <Ranking title="Route types" rows={routeRows} />
                <FloodHops paths={routing.pathCounts} />
            </div>
        </div>
    );
}

type Rank = { key: string; label: ReactNode; count: number; color?: string };

function Ranking({ title, rows }: { title: string; rows: readonly Rank[] }) {
    const sorted = [...rows].sort((a, b) => b.count - a.count);
    const total = rows.reduce((sum, row) => sum + row.count, 0);
    return (
        <section className="mesh-card mesh-ranking" aria-label={title}>
            <div className="mesh-heading">
                <h2>{title}</h2>
                <small>Receptions</small>
            </div>
            {total ? (
                <dl>
                    {sorted.map(({ key, label, count, color }) => (
                        <div key={key}>
                            <dt>{label}</dt>
                            <dd>
                                <span aria-hidden="true">
                                    {count > 0 && (
                                        <i
                                            style={{
                                                width: `${(100 * count) / sorted[0].count}%`,
                                                background: color,
                                            }}
                                        />
                                    )}
                                </span>
                                <b>{packetCount(count)}</b>
                                <small>{percentage.format(count / total)}</small>
                            </dd>
                        </div>
                    ))}
                </dl>
            ) : (
                <p>No samples</p>
            )}
        </section>
    );
}

function HistogramBars({
    rows,
    label,
    empty,
    orientation = "horizontal",
}: {
    rows: (Row & { tick: number | string })[];
    label: string;
    empty: string;
    orientation?: "horizontal" | "vertical";
}) {
    const peak = Math.max(0, ...rows.map((row) => row.count));
    if (!peak) return <p>{empty}</p>;
    const vertical = orientation === "vertical";
    return (
        <Toolbar className="mesh-bars" aria-label={label} orientation={orientation}>
            {rows.map(({ label, tick, count }) => {
                const value = packetCount(count);
                const detail = `${label} · ${value}`;
                const length = `${(100 * count) / peak}%`;
                return (
                    <Tooltip key={label} type="label" toggleable delay={0}>
                        <ToolbarButton render={<TooltipTrigger />} aria-label={detail}>
                            <span className="mesh-tick">{tick}</span>
                            <span
                                className="mesh-bar"
                                style={
                                    vertical
                                        ? { width: length, minWidth: count ? 2 : 0 }
                                        : { height: length }
                                }
                            >
                                {!vertical && <span>{value}</span>}
                            </span>
                            {vertical && <span className="mesh-count">{value}</span>}
                        </ToolbarButton>
                        <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                            {detail}
                        </TooltipContent>
                    </Tooltip>
                );
            })}
        </Toolbar>
    );
}

function FloodHops({ paths }: { paths: Paths }) {
    const counts = new Map<number, number>();
    for (const { kind, length, count } of paths) {
        if (kind === "FLOOD_HISTORY" && length !== null)
            counts.set(length, (counts.get(length) ?? 0) + Number(count));
    }
    const hops = [...counts].sort(([a], [b]) => a - b);
    return (
        <section className="mesh-card mesh-hops" aria-label="Flood hops">
            <div className="mesh-heading">
                <h2>Flood hops</h2>
                <small>Receptions</small>
            </div>
            <HistogramBars
                orientation="vertical"
                label="Receptions by flood hop count"
                empty="No recorded flood hops."
                rows={hops.map(([length, count]) => ({
                    tick: length,
                    label: `${length} ${length === 1 ? "hop" : "hops"}`,
                    count,
                }))}
            />
        </section>
    );
}

function Scope({ slices }: { slices: Traffic["distributions"]["routing"]["scopeCounts"] }) {
    const total = slices.reduce((sum, slice) => sum + Number(slice.count), 0);
    let start = 0;
    return (
        <section className="mesh-card mesh-scope" aria-label="Scope">
            <div className="mesh-heading">
                <h2>Scope</h2>
                <small>Receptions</small>
            </div>
            {total ? (
                <div className="mesh-slices">
                    <div className="mesh-dial" aria-hidden="true">
                        <svg viewBox="0 0 120 120" fill="none">
                            <circle
                                cx="60"
                                cy="60"
                                r="58"
                                pathLength="120"
                                stroke="var(--ks-control-edge)"
                                strokeDasharray=".27 .73"
                                strokeWidth="3"
                            />
                            {slices.map(({ kind, count }) => {
                                const offset = start;
                                const share = (100 * Number(count)) / total;
                                start += share;
                                return (
                                    <circle
                                        key={kind}
                                        data-scope={kind}
                                        cx="60"
                                        cy="60"
                                        r="47"
                                        pathLength="100"
                                        stroke="currentColor"
                                        strokeWidth="12"
                                        strokeDasharray={`${share - Math.min(0.8, share / 10)} 100`}
                                        strokeDashoffset={-offset}
                                    />
                                );
                            })}
                        </svg>
                        <b>{packetCount(total)}</b>
                    </div>
                    <dl>
                        {slices.map(({ kind, count }) => (
                            <div key={kind}>
                                <dt>
                                    <i data-scope={kind} />
                                    {scopeLabels[kind]}
                                </dt>
                                <dd>
                                    <b>{packetCount(Number(count))}</b>
                                    <small>{percentage.format(Number(count) / total)}</small>
                                </dd>
                            </div>
                        ))}
                    </dl>
                </div>
            ) : (
                <p>No samples</p>
            )}
        </section>
    );
}

function PacketSize({ histogram }: { histogram: TrafficHistogramFragment }) {
    return (
        <section className="mesh-card mesh-size" aria-label="Packet size in bytes">
            <div className="mesh-heading">
                <h2>
                    Packet size <small>bytes</small>
                </h2>
                <small>{packetCount(Number(histogram.sampleCount))} distinct packets</small>
            </div>
            <HistogramBars
                label="Distinct packets by size in bytes"
                empty="No samples"
                rows={bins(histogram).map((row) => ({ ...row, label: `${row.label} bytes` }))}
            />
        </section>
    );
}

export function TrafficDetails({
    summary,
    distributions,
}: Pick<Traffic, "summary" | "distributions">) {
    const { snr, rssi, routing } = distributions;
    return (
        <>
            <RecordedPaths paths={routing.pathCounts} total={Number(summary.receptionCount)} />
            <section aria-labelledby="histogram-heading">
                <h3 id="histogram-heading">Signal distributions</h3>
                <div className="traffic-columns">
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
