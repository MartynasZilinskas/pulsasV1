import type { ReactNode } from "react";
import { packetTypes } from "../../receptions/packet-data";
import { packetCount, statusLabels } from "../nodes/observer-values";
import { trafficTimeZoneLabel } from "../packets/packet-traffic-receptions";
import type { ObserverChoice } from "./observer-activity";
import { Arrival, ArrivalRange, rate, TrendSeries } from "./traffic-trends";
import type { useObserverComparison } from "./use-observer-comparison";

export type Comparison = NonNullable<ReturnType<typeof useObserverComparison>["data"]>;
const packetLabels = new Map(Object.values(packetTypes));
const percentage = new Intl.NumberFormat(undefined, { style: "percent", maximumFractionDigits: 2 });

function overlapPercent(fraction: number | null) {
    if (fraction === null) return "—";
    if (fraction > 0 && fraction < 0.0001) return `<${percentage.format(0.0001)}`;
    if (fraction < 1 && fraction > 0.9999) return `>${percentage.format(0.9999)}`;
    return percentage.format(fraction);
}

function FloodOverlap({ overlap }: { overlap: NonNullable<Comparison["overlap"]> }) {
    const { onlyACount, onlyBCount, bothCount, unionCount, overlapFraction } = overlap;
    return (
        <section aria-labelledby="overlap-heading">
            <h3 id="overlap-heading">Flood overlap</h3>
            <dl className="observer-overlap">
                <div>
                    <dt>Only A</dt>
                    <dd>{packetCount(Number(onlyACount))}</dd>
                </div>
                <div>
                    <dt>Both</dt>
                    <dd>{packetCount(Number(bothCount))}</dd>
                </div>
                <div>
                    <dt>Only B</dt>
                    <dd>{packetCount(Number(onlyBCount))}</dd>
                </div>
                <div>
                    <dt>Union</dt>
                    <dd>{packetCount(Number(unionCount))}</dd>
                </div>
                <div>
                    <dt>Both / union</dt>
                    <dd>{overlapPercent(overlapFraction)}</dd>
                </div>
            </dl>
            {Number(unionCount) === 0 && (
                <p role="status">No matching floods at either observer. Overlap is undefined.</p>
            )}
        </section>
    );
}

export function ObserverReport({
    data,
    selected,
}: {
    data: Comparison;
    selected: { value: string; label: string; observer?: ObserverChoice }[];
}) {
    const { from, to, first, second, overlap } = data;
    const hours = (Date.parse(to) - Date.parse(from)) / 3_600_000;
    const columns = (second ? [first, second] : [first]).map((activity, index) => {
        const { value: id, label: name, observer } = selected[index];
        const label = `${index === 0 ? "A" : "B"} · ${name}`;
        const mix = new Map(
            activity.packetTypeCounts.map(({ packetType, count }) => [packetType, Number(count)]),
        );
        return { id, label, observer, activity, mix };
    });
    const types = new Set(columns.flatMap(({ mix }) => [...mix.keys()]));

    function row(label: string, value: (column: (typeof columns)[number]) => ReactNode) {
        return (
            <tr key={label}>
                <th scope="row">{label}</th>
                {columns.map((column) => (
                    <td key={column.id}>{value(column)}</td>
                ))}
            </tr>
        );
    }

    return (
        <>
            <p>
                Server arrivals · {trafficTimeZoneLabel} time · <ArrivalRange from={from} to={to} />
            </p>
            {[first, second, overlap].some((item) => item?.historyCoverage === "UNKNOWN") && (
                <p>History coverage is unknown. Gaps don’t establish packet loss or downtime.</p>
            )}
            {overlap && <FloodOverlap overlap={overlap} />}
            <section aria-labelledby="activity-heading">
                <h3 id="activity-heading">Recorded activity</h3>
                <p>
                    Rates cover the entire period. Direct hearings count accepted zero-hop adverts
                    from other nodes.
                </p>
                {columns.map(
                    ({ id, label, activity }) =>
                        Number(activity.receptionCount) === 0 && (
                            <p key={id} role="status">
                                {label}: No stored receptions match this selection.
                            </p>
                        ),
                )}
                <table aria-labelledby="activity-heading">
                    <thead>
                        <tr>
                            <th scope="col">Observer</th>
                            {columns.map(({ id, label }) => (
                                <th key={id} scope="col">
                                    <bdi>{label}</bdi>
                                </th>
                            ))}
                        </tr>
                    </thead>
                    <tbody>
                        {row("Receptions", ({ activity }) =>
                            packetCount(Number(activity.receptionCount)),
                        )}
                        {row("Receptions / hour", ({ activity }) =>
                            rate(Number(activity.receptionCount), hours),
                        )}
                        {row("Distinct wire packets", ({ activity }) =>
                            packetCount(Number(activity.wirePacketCount)),
                        )}
                        {row("Unique payloads", ({ activity }) =>
                            packetCount(Number(activity.sharedPayloadCount)),
                        )}
                        {row("First arrival", ({ activity }) => (
                            <Arrival value={activity.firstArrivedAt} />
                        ))}
                        {row("Last arrival", ({ activity }) => (
                            <Arrival value={activity.lastArrivedAt} />
                        ))}
                        {row("Direct hearings", ({ activity }) =>
                            packetCount(Number(activity.directHearings.receptionCount)),
                        )}
                        {row("Distinct advertisers", ({ activity }) =>
                            packetCount(Number(activity.directHearings.advertiserCount)),
                        )}
                        {row("Last direct arrival", ({ activity }) => (
                            <Arrival value={activity.directHearings.lastArrivedAt} />
                        ))}
                    </tbody>
                    {types.size > 0 && (
                        <tbody>
                            <tr>
                                <th scope="rowgroup" colSpan={columns.length + 1}>
                                    Receptions by packet type
                                </th>
                            </tr>
                            {[...types].map((type) =>
                                row(
                                    type ? packetLabels.get(type)! : "No linked packet",
                                    ({ mix }) => packetCount(mix.get(type) ?? 0),
                                ),
                            )}
                        </tbody>
                    )}
                    <tbody>
                        <tr>
                            <th scope="rowgroup" colSpan={columns.length + 1}>
                                Current reports · outside the period filters
                            </th>
                        </tr>
                        {row("Status", ({ observer }) =>
                            observer ? statusLabels[observer.status] : "—",
                        )}
                        {row("Device uptime (s)", ({ observer }) =>
                            packetCount(observer?.deviceUptimeSeconds),
                        )}
                        {row("Connection uptime (s)", ({ observer }) =>
                            packetCount(observer?.uptimeSeconds),
                        )}
                    </tbody>
                </table>
                <p>
                    Device uptime is time since boot at the last report. Connection uptime covers
                    consecutive online reports. A dash means no reading.
                </p>
            </section>
            {columns.map(
                ({ id, label, activity }) =>
                    Number(activity.receptionCount) > 0 && (
                        <section key={id} aria-label={`Traffic and signal trends · ${label}`}>
                            <h3>
                                Traffic and signal trends · <bdi>{label}</bdi>
                            </h3>
                            <TrendSeries summary={activity} trend={activity} observer={label} />
                        </section>
                    ),
            )}
        </>
    );
}
