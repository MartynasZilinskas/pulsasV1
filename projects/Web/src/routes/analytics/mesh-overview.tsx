"use client";

import { Slider, SliderControl, SliderThumb, SliderTrack } from "@ui-sdk/react/slider";
import { useId, useState } from "react";
import { NavigationIcon } from "../../components/layout/navigation-icon";
import { NodeModifierIcon } from "../../components/nodes/node-role";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { packetCount } from "../nodes/observer-values";
import { trafficTimeZone, trafficTimeZoneLabel } from "../packets/packet-traffic-receptions";
import type { Traffic } from "./mesh-traffic";
import { rate, trafficInterval } from "./traffic-trends";
import "./mesh-overview.css";

const day = new Intl.DateTimeFormat("en-GB", {
    timeZone: trafficTimeZone,
    day: "numeric",
    month: "short",
});
const time = new Intl.DateTimeFormat("en-GB", {
    timeZone: trafficTimeZone,
    hour: "2-digit",
    minute: "2-digit",
});
const axisCount = new Intl.NumberFormat(undefined, {
    notation: "compact",
    maximumFractionDigits: 1,
});
const metrics = [
    {
        key: "receptionCount",
        label: "Receptions",
        tone: "blue",
        icon: <LucideGlyph name="radio" />,
    },
    {
        key: "wirePacketCount",
        label: "Packets",
        tone: "green",
        icon: <NavigationIcon name="packets" />,
        detail: "Distinct wire packets",
    },
    {
        key: "sharedPayloadCount",
        label: "Payloads",
        tone: "amber",
        icon: <LucideGlyph name="layers" />,
        detail: "Distinct shared payloads",
    },
    {
        key: "activeObserverCount",
        label: "Observers",
        tone: "violet",
        icon: <NodeModifierIcon modifier="observer" />,
        detail: "Active observers",
    },
] as const;

export function MeshOverview({ summary, trend }: Pick<Traffic, "summary" | "trend">) {
    const hours = (Date.parse(summary.to) - Date.parse(summary.from)) / 3_600_000;
    const regions = Number(summary.activeRegionCount);
    return (
        <>
            <dl className="mesh-summary" aria-label="Mesh traffic totals">
                {metrics.map((metric) => {
                    const { key, label, tone, icon } = metric;
                    const count = Number(summary[key]);
                    return (
                        <div
                            key={key}
                            className="mesh-card"
                            data-tone={tone}
                            title={"detail" in metric ? metric.detail : undefined}
                        >
                            <dt>
                                {icon}
                                {label}
                            </dt>
                            <dd>
                                <strong>{packetCount(count)}</strong>
                                {key === "activeObserverCount" ? (
                                    <small>
                                        {packetCount(regions)}{" "}
                                        {regions === 1 ? "region" : "regions"}
                                    </small>
                                ) : (
                                    <>
                                        <small>{rate(count, hours)}/h</small>
                                        <Sparkline
                                            values={trend.buckets.map((bucket) =>
                                                Number(bucket[key]),
                                            )}
                                        />
                                    </>
                                )}
                            </dd>
                        </div>
                    );
                })}
            </dl>
            {trend.buckets.length > 0 ? (
                <Timeline trend={trend} />
            ) : (
                <p role="status">No traffic intervals available.</p>
            )}
        </>
    );
}

function trace(heights: number[]) {
    const step = 1000 / heights.length;
    // Limit tangents at each peak so smoothing never suggests a higher or lower count.
    const slopes = heights.map((value, i) => {
        const a = value - heights[i - 1];
        const b = heights[i + 1] - value;
        return a * b > 0 ? (2 * a * b) / (a + b) : 0;
    });
    if (heights.length === 1) return `M0 ${heights[0]} H1000`;
    return heights
        .map((value, i) => {
            const x = step * (i + 0.5);
            return i === 0
                ? `M${x} ${value}`
                : `C${x - (2 * step) / 3} ${heights[i - 1] + slopes[i - 1] / 3},${x - step / 3} ${value - slopes[i] / 3},${x} ${value}`;
        })
        .join(" ");
}

function FilledTrace({ heights, mini = false }: { heights: number[]; mini?: boolean }) {
    const id = useId();
    const path = trace(heights);
    const area = `${path} V100 H${heights.length === 1 ? 0 : 500 / heights.length} Z`;
    return (
        <>
            <defs>
                <linearGradient id={id} x1="0" y1="0" x2="0" y2="1">
                    <stop offset="0" stopColor="currentColor" stopOpacity={mini ? 0.27 : 0.45} />
                    <stop offset="1" stopColor="currentColor" stopOpacity="0" />
                </linearGradient>
                {!mini && (
                    <pattern id={`${id}-etch`} width="7" height="5" patternUnits="userSpaceOnUse">
                        <path
                            d="M-1 6 L8 -1"
                            stroke="currentColor"
                            opacity=".21"
                            vectorEffect="non-scaling-stroke"
                        />
                    </pattern>
                )}
            </defs>
            <path d={area} fill={`url(#${id})`} />
            {!mini && <path d={area} fill={`url(#${id}-etch)`} />}
            <path
                d={path}
                fill="none"
                stroke="currentColor"
                strokeWidth={mini ? 1.5 : 2}
                vectorEffect="non-scaling-stroke"
                strokeLinecap="round"
            />
        </>
    );
}

function Sparkline({ values }: { values: number[] }) {
    if (!values.length) return null;
    const min = Math.min(...values);
    const span = Math.max(...values) - min;
    return (
        <svg viewBox="0 0 1000 100" preserveAspectRatio="none" aria-hidden="true">
            <FilledTrace
                mini
                heights={values.map((v) => (span ? 82 - (74 * (v - min)) / span : 50))}
            />
        </svg>
    );
}

type Bucket = Traffic["trend"]["buckets"][number];

function intervalLabel(bucket: Bucket) {
    const from = Date.parse(bucket.from);
    const to = Date.parse(bucket.to);
    const endDay = day.format(from) === day.format(to) ? "" : `${day.format(to)}, `;
    return `${day.format(from)}, ${time.format(from)}–${endDay}${time.format(to)}`;
}

function Timeline({ trend }: Pick<Traffic, "trend">) {
    const { buckets, intervalSeconds } = trend;
    const start = Date.parse(trend.from);
    const end = Date.parse(trend.to);
    const short = intervalSeconds < 3600;
    const peak = Math.max(1, ...buckets.map((b) => Number(b.receptionCount)));
    const scale = 10 ** Math.max(0, Math.floor(Math.log10(peak / 4)));
    const max = 4 * Math.ceil(peak / (4 * scale)) * scale;
    const height = (count: number) => 100 * (1 - count / max);
    const ticks = intervalSeconds === 7200 ? 7 : 6;
    const receptions = buckets.map((b) => height(Number(b.receptionCount)));
    const payloads = buckets.map((b) => height(Number(b.sharedPayloadCount)));
    return (
        <section className="mesh-card mesh-timeline" aria-label="Receptions and payloads">
            <div className="mesh-heading">
                <h2>
                    <span>Receptions</span> <span className="mesh-payload">Payloads</span>{" "}
                    <small>/ {trafficInterval(intervalSeconds)}</small>
                </h2>
                <small>
                    {day.format(start)} – {day.format(end)} · {trafficTimeZoneLabel} time
                </small>
            </div>
            <div className="mesh-chart">
                <div className="mesh-ticks" aria-hidden="true">
                    {Array.from({ length: ticks + 1 }, (_, k) => {
                        const instant = start + ((end - start) * k) / ticks;
                        return (
                            <span key={instant} style={{ left: `${(100 * k) / ticks}%` }}>
                                <span>{(short ? time : day).format(instant)}</span>
                            </span>
                        );
                    })}
                </div>
                {[0, 1, 2, 3, 4].map((t) => (
                    <div
                        key={t}
                        aria-hidden="true"
                        className="mesh-guide"
                        style={{ bottom: `${25 * t}%` }}
                    >
                        <span>{axisCount.format((max * t) / 4)}</span>
                    </div>
                ))}
                <svg viewBox="0 0 1000 100" preserveAspectRatio="none" aria-hidden="true">
                    <FilledTrace heights={receptions} />
                    <path
                        d={trace(payloads)}
                        fill="none"
                        stroke="var(--mesh-amber)"
                        strokeWidth="2.3"
                        strokeDasharray="0.25 5"
                        vectorEffect="non-scaling-stroke"
                        strokeLinecap="round"
                    />
                </svg>
                <IntervalCursor buckets={buckets} receptions={receptions} payloads={payloads} />
            </div>
        </section>
    );
}

function IntervalCursor({
    buckets,
    receptions,
    payloads,
}: {
    buckets: readonly Bucket[];
    receptions: number[];
    payloads: number[];
}) {
    const [selected, select] = useState<number | null>(null);
    const index = Math.min(selected ?? 0, buckets.length - 1);
    const current = buckets[index];
    const x = (100 * (index + 0.5)) / buckets.length;
    const label = `Receptions and payloads by interval, ${trafficTimeZoneLabel} time`;
    return (
        <Slider<number>
            aria-label={label}
            min={0}
            max={buckets.length - 1}
            value={index}
            onValueChange={select}
            format={(i) => {
                const bucket = buckets[i];
                return `${intervalLabel(bucket)}, Receptions: ${packetCount(Number(bucket.receptionCount))}, Payloads: ${packetCount(Number(bucket.sharedPayloadCount))}`;
            }}
            onFocus={() => select((previous) => previous ?? 0)}
            onBlur={() => select(null)}
            onKeyDown={(e) => {
                if (e.key === "Escape") select(null);
            }}
        >
            <SliderControl
                onPointerMove={(e) => {
                    if (e.pointerType !== "mouse" || e.buttons) return;
                    const box = e.currentTarget.getBoundingClientRect();
                    const hovered = Math.floor(
                        ((e.clientX - box.left) / box.width) * buckets.length,
                    );
                    select(Math.max(0, Math.min(buckets.length - 1, hovered)));
                }}
                onPointerLeave={(e) => {
                    if (
                        e.pointerType === "mouse" &&
                        !e.currentTarget.querySelector(":focus-visible")
                    )
                        select(null);
                }}
            >
                <SliderTrack style={{ marginInline: `${50 / buckets.length}%` }}>
                    <SliderThumb aria-label={label} />
                </SliderTrack>
                {selected !== null && (
                    <div className="mesh-cursor" style={{ left: `${x}%` }} aria-hidden="true">
                        <i style={{ top: `${receptions[index]}%` }} />
                        <i className="mesh-payload" style={{ top: `${payloads[index]}%` }} />
                        <div
                            className="mesh-interval"
                            data-side={x > 50 ? "left" : "right"}
                            style={{ top: `${Math.max(3, Math.min(34, receptions[index] - 23))}%` }}
                        >
                            <time dateTime={current.from}>{intervalLabel(current)}</time>
                            <div>
                                Receptions<b>{packetCount(Number(current.receptionCount))}</b>
                            </div>
                            <div className="mesh-payload">
                                Payloads<b>{packetCount(Number(current.sharedPayloadCount))}</b>
                            </div>
                        </div>
                    </div>
                )}
            </SliderControl>
        </Slider>
    );
}
