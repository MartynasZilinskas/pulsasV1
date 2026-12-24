"use client";

import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { useState } from "react";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import {
    RepeaterTrafficDocument,
    type MeshForwardingKind,
    type RepeaterTrafficQuery,
    type RepeaterTrafficSliceFragment as Slice,
} from "../../generated/graphql";
import { packetGraphQL } from "../../receptions/packet-data";
import { ObservationPeriod, observationRange, type Period } from "../observation-period";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";
import { packetCount } from "./observer-values";
import "./repeater-traffic.css";

const timestamp = createTimestampFormatter(trafficTimeZone);
const percent = new Intl.NumberFormat(undefined, { style: "percent", maximumFractionDigits: 1 });
type Window = { nodeId: string; from: string; to: string };
type Traffic = NonNullable<RepeaterTrafficQuery["meshRepeaterTraffic"]>;

export function RepeaterTraffic({ nodeId }: { nodeId: string }) {
    const [period, setPeriod] = useState<Period>("24h");
    const query = useQuery({
        queryKey: ["repeater-traffic", nodeId, period],
        queryFn: async ({ signal }) => {
            const range = { nodeId, ...observationRange(period) };
            const { meshRepeaterTraffic } = await packetGraphQL().request({
                document: RepeaterTrafficDocument,
                variables: range,
                signal,
            });
            return { range, traffic: meshRepeaterTraffic };
        },
        gcTime: 0,
        retry: false,
    });
    return (
        <section className="repeater-traffic" aria-label="Repeater traffic">
            <div className="node-section-title">
                <h3>Repeater traffic</h3>
                <ObservationPeriod label="Forwarding period" value={period} onChange={setPeriod} />
            </div>
            {query.isPending ? (
                <p role="status">Loading repeater traffic…</p>
            ) : query.isError ? (
                <div className="node-retry">
                    <span role="alert">Couldn’t load repeater traffic.</span>
                    <Button className="node-action" onClick={() => void query.refetch()}>
                        Retry repeater traffic
                    </Button>
                </div>
            ) : !query.data.traffic ? (
                <p role="status">This node is no longer in the registry.</p>
            ) : (
                <TrafficSummary traffic={query.data.traffic} range={query.data.range} />
            )}
        </section>
    );
}

function CountLink({
    range: { nodeId, from, to },
    count,
    label,
    kind,
    region,
    scopeKey,
    mode,
}: {
    range: Window;
    count: unknown;
    label: string;
    kind: MeshForwardingKind;
    region?: string;
    scopeKey?: string;
    mode: "groups" | "receptions";
}) {
    const value = packetCount(Number(count));
    if (!Number(count)) return value;
    return (
        <Button
            aria-label={`${label}: ${value} · View ${mode === "groups" ? "packet groups" : "receptions"}`}
            render={
                <Link
                    to="/packets"
                    search={{
                        packetMode: mode,
                        from,
                        to,
                        forwarding: { nodeId, kind, scopeKey },
                        regionCodes: region ? [region] : undefined,
                    }}
                />
            }
        >
            {value}
        </Button>
    );
}

function TrafficSummary({ traffic, range }: { traffic: Traffic; range: Window }) {
    const { network, regions, scopes } = traffic;
    const { lastForwardedAt } = network;
    return (
        <>
            <p role="status">
                {lastForwardedAt ? (
                    <>
                        Last observed forwarding:{" "}
                        <time dateTime={lastForwardedAt}>
                            {timestamp.format(Date.parse(lastForwardedAt))}
                        </time>
                    </>
                ) : (
                    "No forwarding observed in this period."
                )}
                {" · "}Observers: {packetCount(Number(network.observerCount))}
            </p>
            <p>History coverage is unknown. Retained observations for this period may have gaps.</p>
            <table aria-label="Forwarded traffic">
                <thead>
                    <tr>
                        <th scope="col">Network</th>
                        <th scope="col">Shared payloads</th>
                        <th scope="col">Wire packets</th>
                        <th scope="col">Receptions</th>
                    </tr>
                </thead>
                <tbody>
                    {(["ALL", "ADVERT"] as const).map((kind) => {
                        const adverts = kind === "ADVERT";
                        const label = adverts ? "Forwarded adverts" : "All traffic";
                        return (
                            <tr key={kind}>
                                <th scope="row">{label}</th>
                                <td>
                                    <CountLink
                                        range={range}
                                        kind={kind}
                                        label={`${label} · Shared payloads`}
                                        count={
                                            adverts
                                                ? network.advertPayloadCount
                                                : network.payloadCount
                                        }
                                        mode="groups"
                                    />
                                </td>
                                <td>
                                    <CountLink
                                        range={range}
                                        kind={kind}
                                        label={`${label} · Wire packets`}
                                        count={
                                            adverts
                                                ? network.advertWirePacketCount
                                                : network.wirePacketCount
                                        }
                                        mode="receptions"
                                    />
                                </td>
                                <td>
                                    <CountLink
                                        range={range}
                                        kind={kind}
                                        label={`${label} · Supporting receptions`}
                                        count={
                                            adverts
                                                ? network.advertReceptionCount
                                                : network.receptionCount
                                        }
                                        mode="receptions"
                                    />
                                </td>
                            </tr>
                        );
                    })}
                </tbody>
            </table>
            <div className="repeater-hops">
                <strong>Hop appearances</strong>
                <span>First: {packetCount(Number(network.firstHopCount))}</span>
                <span>Intermediate: {packetCount(Number(network.intermediateHopCount))}</span>
                <span>Last: {packetCount(Number(network.lastHopCount))}</span>
            </div>
            <p>
                A single hop counts as both first and last. Totals include adverts. Select a
                distinct payload count to view packet groups, or a wire packet or reception count to
                inspect supporting receptions.
            </p>
            <h4>Share of flood traffic</h4>
            <p>
                Both percentages use each row’s distinct non-advert flood payloads over the whole
                period, including unattributed payloads. Share counts those credited to this
                repeater. Attribution coverage counts those credited to any repeater.
            </p>
            <p>
                These counts show observed participation, not transmissions, airtime or delivery.
                Several repeaters or regions can share a payload, so don’t add the shares together.
            </p>
            <div className="repeater-breakdown">
                <ShareRow range={range} slice={network} />
                <h4>Receiving regions</h4>
                {!regions.length && <p>No receiving regions recorded.</p>}
                {regions.map((slice) => (
                    <ShareRow key={slice.key} range={range} slice={slice} region={slice.key} />
                ))}
                <h4>Scopes</h4>
                {!scopes.length && <p>No scopes recorded.</p>}
                {scopes.map((slice) => (
                    <ShareRow key={slice.key} range={range} slice={slice} scopeKey={slice.key} />
                ))}
            </div>
        </>
    );
}

function ShareRow({
    slice,
    range,
    region,
    scopeKey,
}: {
    slice: Slice;
    range: Window;
    region?: string;
    scopeKey?: string;
}) {
    const total = Number(slice.totalPayloadCount);
    const credited = Number(slice.attributedPayloadCount);
    const covered = Number(slice.coveredPayloadCount);
    const label = region ? `Region ${region}` : scopeKey ? `Scope ${scopeKey}` : "Network";
    const filter = { range, region, scopeKey };
    return (
        <dl aria-label={label}>
            <div>
                <dt>
                    <bdi>{region ?? scopeKey ?? "Network"}</bdi>
                </dt>
                <dd>
                    <CountLink
                        {...filter}
                        kind="ALL"
                        mode="groups"
                        count={slice.payloadCount}
                        label={`${label} · Shared payloads`}
                    />{" "}
                    payloads ·{" "}
                    <CountLink
                        {...filter}
                        kind="ALL"
                        mode="receptions"
                        count={slice.receptionCount}
                        label={`${label} · Receptions`}
                    />{" "}
                    Rx
                </dd>
            </div>
            <div>
                <dt>Share</dt>
                <dd>
                    {total ? (
                        <>
                            <strong>{percent.format(credited / total)}</strong>
                            {" · "}
                            <CountLink
                                {...filter}
                                kind="NON_ADVERT"
                                mode="groups"
                                count={credited}
                                label={`${label} · Non-advert payloads`}
                            />{" "}
                            of {packetCount(total)}
                        </>
                    ) : (
                        "Unavailable"
                    )}
                </dd>
            </div>
            <div>
                <dt>Attribution coverage</dt>
                <dd>
                    {total
                        ? `${percent.format(covered / total)} · ${packetCount(covered)} of ${packetCount(total)}`
                        : "Unavailable"}
                </dd>
            </div>
        </dl>
    );
}
