import { Fragment, type ReactNode } from "react";
import type { PacketOverviewData } from "../../routes/packets/packet-overview";
import {
    trafficTimeZone,
    trafficTimeZoneLabel,
} from "../../routes/packets/packet-traffic-receptions";
import { createTimestampFormatter } from "../ui/timestamp-format";
import { ObserverNodeFact } from "./observer-node-fact";
import { PacketSummaryContent } from "./packet-summary";
import { receptionAgeLabel, type PacketTableRow } from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { RouteBadge } from "./route-badge";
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

export function PacketScope({ row }: { row: PacketTableRow }) {
    if (row.scope) return <code data-tone="green">{row.scope}</code>;
    if (row.unresolvedScopeCode)
        return (
            <span data-tone="amber">
                Unresolved · <code>{row.unresolvedScopeCode}</code>
            </span>
        );
    return <>{row.scopeUnavailable ? "Unavailable" : "No scope"}</>;
}

type Reception = PacketOverviewData["reception"];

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

export function ReceptionFacts({
    row,
    reception,
    now,
    facts,
    context,
}: {
    row: PacketTableRow;
    now?: string;
    reception?: Reception;
    facts?: readonly { label: string; value: string }[];
    context?: ReactNode;
}) {
    const showSummary = row.summary && !facts?.length;
    return (
        <div className="packet-inspection-facts" data-drawer-no-drag="">
            {context}
            <section className="reception-packet-section" aria-label="Reception">
                <div className="packet-identity-line">
                    <h4>{row.region}</h4>
                    <span>{trafficTimeZoneLabel} time</span>
                </div>
                <dl className="packet-facts-grid">
                    <dt>Server arrival</dt>
                    <dd>
                        <EvidenceTime value={row.arrivedAt} now={now} />
                    </dd>
                    {reception && (
                        <>
                            <ReceptionObserverFacts reception={reception} />
                            <dt>Heard by observer</dt>
                            <dd>
                                <EvidenceTime value={reception.heardAt} now={now} />
                            </dd>
                            <dt>RSSI</dt>
                            <dd>{reception.rssi === null ? "Unknown" : `${reception.rssi} dBm`}</dd>
                            <dt>SNR</dt>
                            <dd>{reception.snr === null ? "Unknown" : `${reception.snr} dB`}</dd>
                            <dt>Broker</dt>
                            <dd>{reception.broker}</dd>
                        </>
                    )}
                </dl>
            </section>
            <section className="reception-packet-section" aria-label="Exact packet">
                <div className="reception-packet-section-heading">
                    <h4>Exact packet</h4>
                    <PacketTypeBadge code={row.packetType} passive={!row.packetType} />
                </div>
                {!row.scopeUnavailable && (
                    <dl className="packet-facts-grid">
                        <dt>Code</dt>
                        <dd>
                            <code>{row.code}</code>
                        </dd>
                        <dt>Transport</dt>
                        <dd>
                            <RouteBadge route={row.route} />
                        </dd>
                        <dt>Scope</dt>
                        <dd>
                            <PacketScope row={row} />
                        </dd>
                        {facts?.map((fact) => (
                            <Fragment key={fact.label}>
                                <dt>{fact.label}</dt>
                                <dd>{fact.value}</dd>
                            </Fragment>
                        ))}
                    </dl>
                )}
                {showSummary ? (
                    <p className="packet-inspection-summary">
                        <PacketSummaryContent summary={row.summary} />
                    </p>
                ) : (
                    row.scopeUnavailable && <p>Packet not decoded.</p>
                )}
            </section>
        </div>
    );
}
