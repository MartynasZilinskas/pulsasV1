import { Button } from "@ui-sdk/react/button";
import { Fragment, useLayoutEffect, useRef, useState } from "react";
import { ArrivalHint, GroupSummary, PacketRouting } from "../../routes/packets/group-overview";
import type { PacketOverviewData, ReceptionPreview } from "../../routes/packets/packet-overview";
import { trafficTimeZone } from "../../routes/packets/packet-traffic-receptions";
import { createTimestampFormatter } from "../ui/timestamp-format";
import { ObserverNodeFact } from "./observer-node-fact";
import { receptionAgeLabel, type PacketTableRow } from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { ReceptionObserver, receptionSignal } from "./reception-observer";
import "./reception-facts.css";

const timestamp = createTimestampFormatter(trafficTimeZone);

export function EvidenceTime({ value, now }: { value: string | null; now?: string }) {
    if (!value) return <>Unknown</>;
    return (
        <time className="packet-evidence-time" dateTime={value}>
            <span>{timestamp.format(Date.parse(value))}</span>
            {now && <span>{receptionAgeLabel(value, now)}</span>}
        </time>
    );
}

type Reception = PacketOverviewData["reception"];
type Packet = NonNullable<PacketOverviewData["packet"]>;

export function ReceptionObserverFacts({
    reception: { observer, matchingNode },
    grouped = false,
}: {
    reception: Reception;
    grouped?: boolean;
}) {
    const Fact = grouped ? "div" : Fragment;
    return (
        <>
            <Fact>
                <dt>Observer</dt>
                <dd>
                    <span>{observer}</span>
                    {matchingNode && matchingNode.publicKey !== observer && (
                        <code className="reception-packet-public-key">
                            {matchingNode.publicKey}
                        </code>
                    )}
                </dd>
            </Fact>
            {matchingNode !== undefined && (
                <ObserverNodeFact node={matchingNode} grouped={grouped} />
            )}
        </>
    );
}

function ReceptionSummary({ row, packet }: { row: PacketTableRow; packet?: Packet | null }) {
    const message = useRef<HTMLSpanElement>(null);
    const [expanded, setExpanded] = useState(false);
    const [clipped, setClipped] = useState(false);
    const text = packet?.summary?.message?.text;
    useLayoutEffect(() => {
        const element = message.current;
        if (!element || expanded) return;
        const measure = () => setClipped(element.scrollHeight > element.clientHeight);
        measure();
        const resize = new ResizeObserver(measure);
        resize.observe(element);
        return () => resize.disconnect();
    }, [expanded, text]);
    const facts = packet?.facts;
    const showSummary = !facts?.length || typeof row.summary !== "string";
    return (
        <section
            className="reception-packet-section"
            aria-label="Summary"
            data-message-preview={!expanded ? "" : undefined}
        >
            <h4>Summary</h4>
            {showSummary && <GroupSummary row={row} {...packet?.summary} messageRef={message} />}
            {text && clipped && (
                <Button
                    className="ks-reception-step packets-view-overview"
                    aria-expanded={expanded}
                    onClick={() => setExpanded(!expanded)}
                >
                    {expanded ? "Show less" : "Show full message"}
                </Button>
            )}
            {!!facts?.length && (
                <dl className="packet-facts-grid reception-payload">
                    {facts.map(({ label, value }) => (
                        <Fragment key={label}>
                            <dt>{label}</dt>
                            <dd>{value}</dd>
                        </Fragment>
                    ))}
                </dl>
            )}
        </section>
    );
}

export function ReceptionFacts({
    row: source,
    reception,
    now,
    packet,
}: {
    row: PacketTableRow | ReceptionPreview;
    reception?: Reception;
    now?: string;
    packet?: Packet | null;
}) {
    const row = "summary" in source ? source : undefined;
    const observation = "summary" in source ? reception : source;
    const signal = observation && receptionSignal(observation);
    const { region, arrivedAt, code } = source;
    return (
        <div className="packet-inspection-facts" data-drawer-no-drag="">
            <section className="reception-packet-section" aria-label="Exact packet">
                <div className="packet-identity-line">
                    <h4>
                        <code className="packet-reception-code" title={code}>
                            {code}
                        </code>
                    </h4>
                    {row && (
                        <PacketTypeBadge
                            code={row.packetType}
                            passive={!row.packetType}
                            fullLabel
                        />
                    )}
                </div>
                {row && !row.scopeUnavailable && <PacketRouting row={row} />}
                <dl className="group-arrivals" data-heard={reception?.heardAt ? "" : undefined}>
                    <dt>Server arrival</dt>
                    <dd>
                        <ArrivalHint value={arrivedAt} now={now} label="Server arrival" />
                    </dd>
                    {reception?.heardAt && (
                        <>
                            <dt>Heard by observer</dt>
                            <dd>
                                <ArrivalHint
                                    value={reception.heardAt}
                                    now={now}
                                    label="Heard by observer"
                                />
                            </dd>
                        </>
                    )}
                    {signal ? (
                        <>
                            <dt>RSSI</dt>
                            <dd>{signal.rssi}</dd>
                            <dt>SNR</dt>
                            <dd>{signal.snr}</dd>
                        </>
                    ) : (
                        <>
                            <dt>Region</dt>
                            <dd>{region}</dd>
                        </>
                    )}
                </dl>
            </section>
            {row && <ReceptionSummary key={row.id} row={row} packet={packet} />}
            {observation && (
                <section className="reception-packet-section" aria-label="Observer">
                    <h4>Observer</h4>
                    <ReceptionObserver {...observation} region={region} linkToNode />
                </section>
            )}
        </div>
    );
}
