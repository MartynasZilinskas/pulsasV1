import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { useState } from "react";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { NodeNeighboursDocument, type NodeNeighboursQuery } from "../../generated/graphql";
import { packetGraphQL } from "../../receptions/packet-data";
import { useObserverLabels } from "../../receptions/use-packet-filter-options";
import { ObservationPeriod, observationRange, type Period } from "../observation-period";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";
import { NodeBridge } from "./node-bridge";
import { NodeLink } from "./node-link";
import { packetCount } from "./observer-values";
import "./node-neighbours.css";

type Neighbour = NodeNeighboursQuery["meshNodeNeighbours"][number];
const timestamp = createTimestampFormatter(trafficTimeZone);
const average = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const evidence = {
    DIRECT_ADVERT: "Direct advert to listener",
    ADVERT_FIRST_HOP: "Advert to first hop",
    CONSECUTIVE_HOPS: "Inferred adjacent hops",
};

export function NodeNeighbours({ nodeId }: { nodeId: string }) {
    const [period, setPeriod] = useState<Period>("24h");
    const query = useQuery({
        queryKey: ["node-neighbours", nodeId, period],
        queryFn: async ({ signal }) => {
            const result = await packetGraphQL().request({
                document: NodeNeighboursDocument,
                variables: { nodeId, ...observationRange(period) },
                signal,
            });
            return result.meshNodeNeighbours;
        },
        gcTime: 0,
        retry: false,
    });
    const labels = useObserverLabels(!!query.data?.some((link) => link.listenerId));
    return (
        <section className="node-neighbours" aria-label="Neighbors">
            <div className="node-section-title">
                <h3>Neighbors</h3>
                <ObservationPeriod label="Neighbor period" value={period} onChange={setPeriod} />
            </div>
            <NodeBridge nodeId={nodeId} period={period} />
            {query.isPending ? (
                <p role="status">Loading neighbors…</p>
            ) : query.isError ? (
                <div className="node-retry">
                    <span role="alert">Couldn’t load neighbors.</span>
                    <Button className="node-action" onClick={() => void query.refetch()}>
                        Retry neighbors
                    </Button>
                </div>
            ) : !query.data.length ? (
                <p role="status">No neighbor links observed in this period.</p>
            ) : (
                <>
                    <p>
                        Direct adverts show listening, not forwarding. First hops use a unique
                        enabled prefix. Adjacent hops come from saved path assessments.
                    </p>
                    <p>
                        Reciprocal means evidence in both directions. Each UTC hour and day with
                        evidence counts once per row.
                    </p>
                    {(["Incoming", "Outgoing"] as const).map((direction) => {
                        const outgoing = direction === "Outgoing";
                        const links = query.data.filter(
                            (link) => (link.fromId === nodeId) === outgoing,
                        );
                        return (
                            <div key={direction}>
                                <h4>{direction}</h4>
                                {!links.length ? (
                                    <p>None observed.</p>
                                ) : (
                                    <ul aria-label={`${direction} links`}>
                                        {links.map((link) => (
                                            <NeighbourRow
                                                key={`${link.fromId}/${link.toId}/${link.listenerId}/${link.evidence}`}
                                                link={link}
                                                peer={outgoing ? link.toId : link.fromId}
                                                labels={labels}
                                            />
                                        ))}
                                    </ul>
                                )}
                            </div>
                        );
                    })}
                </>
            )}
        </section>
    );
}

function NeighbourRow({
    link,
    peer,
    labels,
}: {
    link: Neighbour;
    peer: string | null;
    labels: ReadonlyMap<string, string>;
}) {
    const { listenerId, averageSnr, snrCount, averageRssi, rssiCount } = link;
    const direct = link.evidence === "DIRECT_ADVERT";
    return (
        <li>
            <div className="neighbor-peer">
                {peer ? <NodeLink id={peer} /> : "No linked node"}
                {link.reciprocal && <strong>Reciprocal</strong>}
            </div>
            <div>{evidence[link.evidence]}</div>
            {direct && listenerId && (
                <div>
                    Listener:{" "}
                    <Link
                        to="/nodes"
                        search={{ view: "observers", observer: listenerId }}
                        title={listenerId}
                    >
                        <bdi>{labels.get(listenerId) ?? listenerId}</bdi>
                    </Link>
                </div>
            )}
            <dl className="node-facts">
                <dt>First observed</dt>
                <dd>
                    <time dateTime={link.firstAt}>
                        {timestamp.format(Date.parse(link.firstAt))}
                    </time>
                </dd>
                <dt>Last observed</dt>
                <dd>
                    <time dateTime={link.lastAt}>{timestamp.format(Date.parse(link.lastAt))}</time>
                </dd>
                <dt>Active hours</dt>
                <dd>{packetCount(Number(link.activeHours))}</dd>
                <dt>Active days</dt>
                <dd>{packetCount(Number(link.activeDays))}</dd>
                <dt>Receptions</dt>
                <dd>{packetCount(Number(link.receptionCount))}</dd>
                {direct && averageSnr !== null && Number(snrCount) > 0 && (
                    <>
                        <dt>Mean SNR</dt>
                        <dd>
                            {average.format(averageSnr)} dB · n = {packetCount(Number(snrCount))}
                        </dd>
                    </>
                )}
                {direct && averageRssi !== null && Number(rssiCount) > 0 && (
                    <>
                        <dt>Mean RSSI</dt>
                        <dd>
                            {average.format(averageRssi)} dBm · n = {packetCount(Number(rssiCount))}
                        </dd>
                    </>
                )}
            </dl>
        </li>
    );
}
