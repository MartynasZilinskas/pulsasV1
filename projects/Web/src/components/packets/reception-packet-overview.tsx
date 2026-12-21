"use client";

import {
    Accordion,
    AccordionHeader,
    AccordionItem,
    AccordionPanel,
    AccordionTrigger,
} from "@ui-sdk/react/accordion";
import { Button } from "@ui-sdk/react/button";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { useId, type ReactNode } from "react";
import type { PacketOverviewData } from "../../routes/packets/packet-overview";
import { PacketPathChain, type PacketPathHop } from "./packet-path-chain";
import { EvidenceTime, ReceptionFacts } from "./reception-facts";
import { PacketTypeBadge } from "./packet-type-badge";
import type { PacketTableRow } from "./packet-table";
import { RouteBadge } from "./route-badge";
import "../ui/badge.css";
import "./reception-packet-overview.css";

type ExactPacket = NonNullable<PacketOverviewData["packet"]>;

type InspectionProps = {
    onInspectNode?: (nodeId: string, hopId: string) => void;
    groupContext?: {
        alias: string;
        scope: "Matching" | "All";
        count: number;
        outside?: boolean;
        matchesWire?: boolean;
        possibleRepeat?: boolean;
    };
    now?: string;
    candidateStatus?: { state: "loading" | "error"; retry: () => void };
    assessmentFailed?: boolean;
    retryAssessment?: () => void;
};

function AssessedPath({
    path,
    onInspectNode,
    candidateStatus,
    assessmentFailed,
    retryAssessment,
    now,
}: InspectionProps & { path: ExactPacket["path"] }) {
    const title = {
        flood: "Flood history",
        direct: "Remaining route",
        trace: "Trace data",
        unavailable: "Path unavailable",
    }[path.kind];
    const hops: PacketPathHop[] = path.hops.map(({ id, prefix, outcome, candidates }) => ({
        id,
        prefix,
        outcome,
        candidateNote:
            candidateStatus?.state === "loading"
                ? "Loading candidates…"
                : candidateStatus?.state === "error"
                  ? "Couldn’t load candidates."
                  : !candidates
                    ? "Candidates unknown"
                    : undefined,
        candidates:
            candidates?.map((candidate) => ({
                name: candidate.name,
                publicKey: candidate.publicKey,
                confidence: candidate.confidence,
                reason: candidate.reasons.join(" · "),
                assessment: {
                    nodeId: candidate.id,
                    selected: candidate.selected,
                    supportCount: candidate.supportCount,
                },
            })) ?? [],
    }));
    return (
        <section className="reception-packet-section" aria-label={title}>
            <div className="reception-packet-section-heading">
                <h4>{title}</h4>
                {!assessmentFailed && <span className="reception-packet-state">{path.status}</span>}
            </div>
            {assessmentFailed && (
                <div className="packet-evidence-notice">
                    <span role="status">Couldn’t load the path assessment.</span>
                    {retryAssessment && (
                        <Button className="ks-reception-step" onClick={retryAssessment}>
                            Retry assessment
                        </Button>
                    )}
                </div>
            )}
            {path.kind === "trace" ? (
                <p>SNR samples, not a node path.</p>
            ) : path.kind === "unavailable" ? (
                <p>
                    {path.status === "Unsupported"
                        ? "Path assessment is not supported for this route."
                        : "Route not decoded."}
                </p>
            ) : (
                <>
                    <dl className="packet-facts-grid">
                        <dt>Prefix width</dt>
                        <dd>
                            {path.prefixWidth === null
                                ? "Unknown"
                                : `${path.prefixWidth} ${path.prefixWidth === 1 ? "byte" : "bytes"}`}
                        </dd>
                        {path.assessedAt && (
                            <>
                                <dt>Assessed</dt>
                                <dd>
                                    <EvidenceTime value={path.assessedAt} now={now} />
                                </dd>
                            </>
                        )}
                    </dl>
                    {hops.length ? (
                        <PacketPathChain
                            label="Packet prefix evidence"
                            hops={hops}
                            onSelect={({ candidate, hop }) => {
                                if (candidate.assessment)
                                    onInspectNode?.(candidate.assessment.nodeId, hop.id);
                            }}
                        />
                    ) : (
                        <p className="reception-packet-note">
                            {path.empty || path.status === "Empty"
                                ? path.kind === "direct"
                                    ? "No remaining hops."
                                    : "No path prefixes."
                                : "Prefixes unavailable."}
                        </p>
                    )}
                    {candidateStatus && (
                        <div className="packet-evidence-notice">
                            <span role="status">
                                {candidateStatus.state === "loading"
                                    ? "Loading candidates…"
                                    : "Couldn’t load candidates."}
                            </span>
                            {candidateStatus.state === "error" && (
                                <Button
                                    className="ks-reception-step"
                                    onClick={candidateStatus.retry}
                                >
                                    Retry candidates
                                </Button>
                            )}
                        </div>
                    )}
                    {!assessmentFailed && path.status === "Unavailable" && (
                        <p className="reception-packet-note">No assessment recorded.</p>
                    )}
                </>
            )}
        </section>
    );
}

const timestamp = new Intl.DateTimeFormat("en-GB", {
    day: "2-digit",
    month: "short",
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
    timeZone: "UTC",
});

function Time({ value }: { value: string | null }) {
    return value ? (
        <time dateTime={value}>{timestamp.format(Date.parse(value))} UTC</time>
    ) : (
        <>Unknown</>
    );
}

function PacketPath({ path, now }: { path: ExactPacket["path"]; now?: string }) {
    const title =
        path.kind === "flood"
            ? "Flood history"
            : path.kind === "direct"
              ? "Remaining route"
              : path.kind === "trace"
                ? "Trace data"
                : "Path unavailable";
    const nodePrefixes = path.kind === "flood" || path.kind === "direct";

    return (
        <section className="reception-packet-section" aria-label={title}>
            <div className="reception-packet-section-heading">
                <h3>{title}</h3>
                <span className="reception-packet-state">{path.status}</span>
            </div>
            {path.kind === "trace" ? (
                <p className="reception-packet-note">SNR samples, not a node path.</p>
            ) : path.kind === "unavailable" ? (
                <p className="reception-packet-note">
                    {path.status === "Unsupported"
                        ? "Path assessment is not supported for this route."
                        : "Route not decoded."}
                </p>
            ) : (
                <>
                    <dl className="reception-packet-facts reception-packet-path-meta">
                        <div>
                            <dt>Prefix width</dt>
                            <dd>
                                {path.prefixWidth === null
                                    ? "Unknown"
                                    : `${path.prefixWidth} ${path.prefixWidth === 1 ? "byte" : "bytes"}`}
                            </dd>
                        </div>
                        {path.assessedAt && (
                            <div>
                                <dt>Assessed</dt>
                                <dd>
                                    {now ? (
                                        <EvidenceTime value={path.assessedAt} now={now} />
                                    ) : (
                                        <Time value={path.assessedAt} />
                                    )}
                                </dd>
                            </div>
                        )}
                    </dl>
                </>
            )}
            {nodePrefixes &&
                (path.hops.length === 0 ? (
                    <p className="reception-packet-note">
                        {path.status === "Empty"
                            ? "No path prefixes."
                            : path.status === "Unavailable"
                              ? "No assessment recorded; prefixes unknown."
                              : "Prefixes unavailable."}
                    </p>
                ) : (
                    <Accordion
                        className="reception-packet-prefixes"
                        aria-label="Packet prefix evidence"
                        multiple
                    >
                        {path.hops.map((hop, index) => {
                            const { candidates } = hop;
                            const candidatesUnknown =
                                hop.outcome === "Unknown" && candidates?.length === 0;
                            const candidateCount =
                                candidates === undefined
                                    ? undefined
                                    : candidatesUnknown
                                      ? "Candidates unknown"
                                      : `${candidates.length} ${candidates.length === 1 ? "candidate" : "candidates"}`;
                            return (
                                <AccordionItem
                                    key={hop.id}
                                    value={hop.id}
                                    className="reception-packet-hop"
                                >
                                    <AccordionHeader render={<h4 />}>
                                        <AccordionTrigger
                                            className="reception-packet-hop-trigger"
                                            aria-label={`Inspect prefix ${index + 1}: ${hop.prefix}, ${hop.outcome}${candidateCount ? `, ${candidateCount}` : ""}`}
                                        >
                                            <span className="reception-packet-hop-number">
                                                {index + 1}
                                            </span>{" "}
                                            <code>{hop.prefix}</code>{" "}
                                            <span className="reception-packet-hop-summary">
                                                {hop.outcome}{" "}
                                                {candidateCount && <span>{candidateCount}</span>}
                                            </span>
                                            <svg
                                                aria-hidden="true"
                                                width="14"
                                                height="14"
                                                viewBox="0 0 24 24"
                                                fill="none"
                                                stroke="currentColor"
                                                strokeWidth="2"
                                            >
                                                <path d="m6 9 6 6 6-6" />
                                            </svg>
                                        </AccordionTrigger>
                                    </AccordionHeader>
                                    <AccordionPanel className="reception-packet-hop-details">
                                        {candidates?.length === 0 && (
                                            <p className="reception-packet-note">
                                                {candidatesUnknown
                                                    ? "No candidate assessment recorded."
                                                    : "No matching candidates."}
                                            </p>
                                        )}
                                        {!!candidates?.length && (
                                            <ul className="reception-packet-candidates">
                                                {candidates.map((candidate) => (
                                                    <li
                                                        key={candidate.id}
                                                        data-assessment-selected={
                                                            candidate.selected ? "" : undefined
                                                        }
                                                    >
                                                        <div className="reception-packet-candidate-heading">
                                                            <strong>{candidate.name}</strong>{" "}
                                                            <span
                                                                className="ks-badge"
                                                                data-tone={
                                                                    candidate.confidence ===
                                                                    "Strong"
                                                                        ? "green"
                                                                        : "amber"
                                                                }
                                                            >
                                                                {candidate.confidence}
                                                            </span>
                                                        </div>
                                                        <p className="reception-packet-candidate-selection">
                                                            {candidate.selected
                                                                ? "Assessment pick"
                                                                : "Alternative"}
                                                        </p>
                                                        <code className="reception-packet-public-key">
                                                            {candidate.publicKey}
                                                        </code>
                                                        <p className="reception-packet-note">
                                                            {candidate.reasons.join(" · ")}
                                                            <br />
                                                            Support: {candidate.supportCount}
                                                        </p>
                                                    </li>
                                                ))}
                                            </ul>
                                        )}
                                    </AccordionPanel>
                                </AccordionItem>
                            );
                        })}
                    </Accordion>
                ))}
        </section>
    );
}

export function ReceptionPacketOverview({
    overview,
    onSelectReception,
    parentGroup,
    fixture = true,
    ...inspection
}: InspectionProps & {
    overview: PacketOverviewData;
    onSelectReception: (row: PacketTableRow) => void;
    parentGroup?: ReactNode;
    fixture?: boolean;
}) {
    const { reception, packet, otherHearings } = overview;
    const { row } = reception;
    const { groupContext, onInspectNode, now } = inspection;
    const related =
        parentGroup !== undefined ? (
            parentGroup
        ) : (
            <OtherHearings
                hearings={otherHearings?.filter((hearing) => hearing.row.id !== row.id)}
                onSelectReception={onSelectReception}
                now={fixture ? now : undefined}
            />
        );
    if (onInspectNode || fixture)
        return (
            <section
                className="reception-packet-overview packet-inspection"
                aria-label="Packet overview"
                data-overview-reception={row.id}
            >
                {fixture && <p className="reception-packet-fixture">Synthetic fixture</p>}
                <ReceptionFacts
                    row={fixture && !packet ? { ...row, scopeUnavailable: true } : row}
                    reception={reception}
                    now={now}
                    facts={packet?.facts}
                    context={
                        groupContext && (
                            <div className="packet-group-context">
                                Group <code>{groupContext.alias}</code> · {groupContext.scope}{" "}
                                {groupContext.count}
                                {groupContext.matchesWire && <strong>Matching wire packet</strong>}
                                {groupContext.outside && <p>Outside current filters or search</p>}
                                {groupContext.possibleRepeat && <p>⚠ Possible repeat</p>}
                            </div>
                        )
                    }
                />
                {parentGroup}
                {packet &&
                    (onInspectNode ? (
                        <AssessedPath path={packet.path} {...inspection} />
                    ) : (
                        <PacketPath path={packet.path} now={now} />
                    ))}
                {fixture && parentGroup === undefined && related}
                <Collapsible className="packet-technical">
                    <CollapsibleTrigger>Technical details</CollapsibleTrigger>
                    <CollapsiblePanel>
                        <dl className="packet-facts-grid">
                            <dt>Reception ID</dt>
                            <dd>
                                <code>{row.id}</code>
                            </dd>
                            {packet && (
                                <>
                                    <dt>Packet ID</dt>
                                    <dd>
                                        <code>{packet.id}</code>
                                    </dd>
                                </>
                            )}
                        </dl>
                    </CollapsiblePanel>
                </Collapsible>
            </section>
        );

    return (
        <section
            className="reception-packet-overview"
            aria-label="Packet overview"
            data-overview-reception={row.id}
        >
            <section className="reception-packet-section" aria-label="Reception">
                <h3>Reception</h3>
                <dl className="reception-packet-facts">
                    <div>
                        <dt>Observer</dt>
                        <dd>{reception.observer}</dd>
                    </div>
                    <div>
                        <dt>Broker</dt>
                        <dd>{reception.broker}</dd>
                    </div>
                    <div>
                        <dt>Heard</dt>
                        <dd>
                            <Time value={reception.heardAt} />
                        </dd>
                    </div>
                    <div>
                        <dt>Arrived</dt>
                        <dd>
                            <Time value={row.arrivedAt} />
                        </dd>
                    </div>
                    <div>
                        <dt>Signal</dt>
                        <dd>
                            RSSI {reception.rssi === null ? "unknown" : `${reception.rssi} dBm`}
                            <br />
                            SNR {reception.snr === null ? "unknown" : `${reception.snr} dB`}
                        </dd>
                    </div>
                    <div>
                        <dt>Region</dt>
                        <dd>{row.region}</dd>
                    </div>
                </dl>
            </section>
            <section className="reception-packet-section" aria-label="Exact packet">
                <div className="reception-packet-section-heading">
                    <h3>Exact packet</h3>
                    <PacketTypeBadge code={row.packetType} passive />
                </div>
                {packet ? (
                    <>
                        <dl className="reception-packet-facts">
                            <div>
                                <dt>Code</dt>
                                <dd>
                                    <code>{packet.code}</code>
                                </dd>
                            </div>
                            <div>
                                <dt>Transport</dt>
                                <dd>
                                    <RouteBadge route={row.route} />
                                </dd>
                            </div>
                            <div>
                                <dt>Scope</dt>
                                <dd>
                                    {row.scope ??
                                        row.unresolvedScopeCode ??
                                        (row.scopeUnavailable ? "Unavailable" : "No scope")}
                                </dd>
                            </div>
                            {packet.facts.map((fact) => (
                                <div key={fact.label}>
                                    <dt>{fact.label}</dt>
                                    <dd>{fact.value}</dd>
                                </div>
                            ))}
                        </dl>
                    </>
                ) : (
                    <p className="reception-packet-note">
                        {parentGroup !== undefined && typeof row.summary === "string" && row.summary
                            ? row.summary
                            : "Packet not decoded."}
                    </p>
                )}
            </section>
            {packet && <PacketPath path={packet.path} />}
            {related}
        </section>
    );
}

function OtherHearings({
    hearings,
    onSelectReception,
    now,
}: {
    hearings: PacketOverviewData["otherHearings"];
    onSelectReception: (row: PacketTableRow) => void;
    now?: string;
}) {
    const hearingContext = useId();
    return (
        <section className="reception-packet-section" aria-label="Other hearings">
            <h3>Other hearings</h3>
            {hearings?.length === 0 && <p className="reception-packet-note">None.</p>}
            {!!hearings?.length && (
                <>
                    <Collapsible>
                        <CollapsibleTrigger className="reception-packet-hearings-toggle">
                            Browse {hearings.length} hearings
                        </CollapsibleTrigger>
                        <CollapsiblePanel>
                            <ul className="reception-packet-hearings">
                                {hearings.map((hearing) => (
                                    <li key={hearing.row.id}>
                                        <Button
                                            className="reception-packet-hearing"
                                            aria-label={`Open hearing at ${hearing.observer}: ${hearing.row.code}, ${hearing.row.arrivedAt}`}
                                            aria-describedby={`${hearingContext}-${hearing.row.id}`}
                                            onClick={() => onSelectReception(hearing.row)}
                                        >
                                            <span className="reception-packet-hearing-title">
                                                {hearing.observer}
                                                <span aria-hidden="true">→</span>
                                            </span>{" "}
                                            <code>{hearing.row.code}</code>
                                        </Button>
                                        <p
                                            className="reception-packet-hearing-context"
                                            id={`${hearingContext}-${hearing.row.id}`}
                                        >
                                            {hearing.samePacket
                                                ? "Same exact packet"
                                                : "Different packet · shared payload"}
                                            <br />
                                            {hearing.row.region} ·{" "}
                                            {now ? (
                                                <EvidenceTime
                                                    value={hearing.row.arrivedAt}
                                                    now={now}
                                                />
                                            ) : (
                                                <Time value={hearing.row.arrivedAt} />
                                            )}
                                        </p>
                                    </li>
                                ))}
                            </ul>
                        </CollapsiblePanel>
                    </Collapsible>
                </>
            )}
        </section>
    );
}
