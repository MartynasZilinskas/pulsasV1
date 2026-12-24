import { Button } from "@ui-sdk/react/button";
import { Fragment, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { GroupSummary } from "../../routes/packets/group-overview";
import type { PacketOverviewData, ReceptionPreview } from "../../routes/packets/packet-overview";
import { trafficTimeZone } from "../../routes/packets/packet-traffic-receptions";
import { PanelSection } from "../ui/panel";
import { createTimestampFormatter } from "../ui/timestamp-format";
import { ObserverNodeFact } from "./observer-node-fact";
import { PacketIdentity } from "./packet-identity";
import { receptionAgeLabel, type PacketTableRow } from "./packet-table";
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

function FactsSection({
    inspector,
    title,
    children,
    ...props
}: {
    inspector: boolean;
    title: string;
    children: ReactNode;
}) {
    if (inspector)
        return (
            <PanelSection {...props} aria-label={title} title={<h4>{title}</h4>}>
                {children}
            </PanelSection>
        );
    return (
        <section {...props} className="reception-packet-section" aria-label={title}>
            <h4>{title}</h4>
            {children}
        </section>
    );
}

function ReceptionSummary({
    row,
    packet,
    inspector,
}: {
    row: PacketTableRow;
    packet?: Packet | null;
    inspector: boolean;
}) {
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
        <FactsSection
            inspector={inspector}
            title="Summary"
            data-message-preview={!expanded ? "" : undefined}
        >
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
        </FactsSection>
    );
}

export function ReceptionFacts({
    row: source,
    reception,
    inspector = false,
    loading = false,
    now,
    packet,
    children,
}: {
    row: PacketTableRow | ReceptionPreview;
    reception?: Reception;
    inspector?: boolean;
    loading?: boolean;
    now?: string;
    packet?: Packet | null;
    children?: ReactNode;
}) {
    const row = "summary" in source ? source : undefined;
    const observation = "summary" in source ? reception : source;
    const signal = observation && receptionSignal(observation);
    const pending =
        !reception && inspector ? (
            <span className="group-meta">
                <span aria-hidden="true">—</span>
                <span className="ks-visually-hidden">{loading ? "Loading" : "Unavailable"}</span>
            </span>
        ) : undefined;
    return (
        <div className="packet-inspection-facts" data-drawer-no-drag="">
            <PacketIdentity
                row={source}
                heardAt={reception?.heardAt}
                pendingValue={pending}
                now={now}
                inspector={inspector}
            >
                {signal || inspector ? (
                    <>
                        <dt>RSSI</dt>
                        <dd>{signal?.rssi ?? pending}</dd>
                        <dt>SNR</dt>
                        <dd>{signal?.snr ?? pending}</dd>
                    </>
                ) : (
                    <>
                        <dt>Region</dt>
                        <dd>{source.region}</dd>
                    </>
                )}
            </PacketIdentity>
            {row && (
                <ReceptionSummary key={row.id} row={row} packet={packet} inspector={inspector} />
            )}
            {(observation || inspector) && (
                <FactsSection inspector={inspector} title="Observer">
                    {observation ? (
                        <ReceptionObserver {...observation} region={source.region} linkToNode />
                    ) : (
                        <div className="group-line">
                            {pending}
                            <span className="group-reception-region">{source.region}</span>
                        </div>
                    )}
                </FactsSection>
            )}
            {children}
        </div>
    );
}
