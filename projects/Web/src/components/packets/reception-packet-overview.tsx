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
import { useId, type ReactNode, type Ref } from "react";
import type { PacketOverviewData } from "../../routes/packets/packet-overview";
import { LucideGlyph } from "../ui/lucide-glyph";
import { PacketPathChain, type PacketPathHop } from "./packet-path-chain";
import { EvidenceTime, ReceptionFacts, ReceptionObserverFacts } from "./reception-facts";
import { PacketTypeBadge } from "./packet-type-badge";
import type { PacketTableRow } from "./packet-table";
import { RouteBadge } from "./route-badge";
import "../ui/badge.css";
import "./reception-packet-overview.css";

type ExactPacket = NonNullable<PacketOverviewData["packet"]>;

type InspectionProps = {
    onInspectNode?: (nodeId: string, hopId: string) => void;
    onViewMap?: () => void;
    groupContext?: {
        outside?: boolean;
        matchesWire?: boolean;
        possibleRepeat?: boolean;
    };
    now?: string;
    candidateStatus?: { state: "loading" | "error"; retry: () => void };
    assessmentFailed?: boolean;
    retryAssessment?: () => void;
};

function isEmptyPath(path: ExactPacket["path"]) {
    return (
        (path.kind === "direct" || path.kind === "flood") &&
        !path.hops.length &&
        (path.empty || path.status === "Empty")
    );
}

function PathNotes({ path }: { path: ExactPacket["path"] }) {
    if (isEmptyPath(path))
        return (
            <p className="reception-packet-note">
                {path.kind === "direct" ? "No remaining hops" : "No hops recorded"}
            </p>
        );
    return (
        <>
            {path.status === "Excluded by policy" && (
                <p className="reception-packet-note">
                    Excluded by policy: these prefixes are too short for hop matching.
                </p>
            )}
            {path.status === "Unsupported" && (
                <p className="reception-path-warning" data-tone="amber">
                    <span aria-hidden="true">⚠</span>
                    Path assessment is not supported for this route.
                </p>
            )}
            {path.kind === "trace" && (
                <p className="reception-packet-note">Trace data: SNR samples, not a node path.</p>
            )}
        </>
    );
}

function AssessedPath({
    path,
    onInspectNode,
    onViewMap,
    candidateStatus,
    assessmentFailed,
    retryAssessment,
}: InspectionProps & { path: ExactPacket["path"] }) {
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
        <section className="reception-packet-section" aria-label="Path">
            <div className="reception-packet-section-heading">
                <h4>Path</h4>
                {onViewMap && (
                    <Button className="ks-reception-step packets-view-overview" onClick={onViewMap}>
                        View on map <LucideGlyph name="arrow-up-right" />
                    </Button>
                )}
            </div>
            <PathDetails
                path={path}
                candidateStatus={candidateStatus}
                assessmentFailed={assessmentFailed}
                retryAssessment={retryAssessment}
            >
                {hops.length > 0 &&
                    (onInspectNode ? (
                        <PacketPathChain
                            label="Packet prefix evidence"
                            hops={hops}
                            onSelect={({ candidate, hop }) => {
                                if (candidate.assessment)
                                    onInspectNode(candidate.assessment.nodeId, hop.id);
                            }}
                        />
                    ) : (
                        <PacketPrefixes path={path} />
                    ))}
            </PathDetails>
        </section>
    );
}

export function PathDetails({
    path,
    assessmentFailed,
    retryAssessment,
    candidateStatus,
    children,
}: Pick<InspectionProps, "assessmentFailed" | "retryAssessment" | "candidateStatus"> & {
    path: ExactPacket["path"];
    children?: ReactNode;
}) {
    return (
        <>
            {(path.kind === "direct" || path.kind === "flood") && !isEmptyPath(path) && (
                <div className="group-line group-meta">
                    {path.kind === "direct" && <span>Remaining route</span>}
                    {path.status === "Excluded by policy" && (
                        <span>
                            {path.hops.length} {path.hops.length === 1 ? "hop" : "hops"}
                        </span>
                    )}
                    <span>
                        Prefix width{" "}
                        {path.prefixWidth === null
                            ? "unknown"
                            : `${path.prefixWidth} ${path.prefixWidth === 1 ? "byte" : "bytes"}`}
                    </span>
                </div>
            )}
            <PathNotes path={path} />
            {path.kind === "unavailable" && !assessmentFailed && path.status !== "Unsupported" && (
                <p className="reception-packet-note">Path unavailable</p>
            )}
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
            {children}
            {candidateStatus && (
                <div className="packet-evidence-notice">
                    <span role="status">
                        {candidateStatus.state === "loading"
                            ? "Loading candidates…"
                            : "Couldn’t load candidates."}
                    </span>
                    {candidateStatus.state === "error" && (
                        <Button className="ks-reception-step" onClick={candidateStatus.retry}>
                            Retry candidates
                        </Button>
                    )}
                </div>
            )}
        </>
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

function PacketPath({ path }: { path: ExactPacket["path"] }) {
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
            <h3>{title}</h3>
            {nodePrefixes && !isEmptyPath(path) && (
                <dl className="reception-packet-facts">
                    <div>
                        <dt>Prefix width</dt>
                        <dd>
                            {path.prefixWidth === null
                                ? "Unknown"
                                : `${path.prefixWidth} ${path.prefixWidth === 1 ? "byte" : "bytes"}`}
                        </dd>
                    </div>
                </dl>
            )}
            <PathNotes path={path} />
            {path.hops.length > 0 && <PacketPrefixes path={path} />}
        </section>
    );
}

function PacketPrefixes({ path }: { path: ExactPacket["path"] }) {
    return (
        <Accordion
            className="reception-packet-prefixes"
            aria-label="Packet prefix evidence"
            multiple
        >
            {path.hops.map((hop, index) => {
                const { candidates } = hop;
                const candidatesUnknown = hop.outcome === "Unknown" && candidates?.length === 0;
                const candidateCount =
                    candidates === undefined || hop.outcome === "Excluded by policy"
                        ? undefined
                        : candidatesUnknown
                          ? "Candidates unknown"
                          : `${candidates.length} ${candidates.length === 1 ? "candidate" : "candidates"}`;
                return (
                    <AccordionItem key={hop.id} value={hop.id} className="reception-packet-hop">
                        <AccordionHeader render={<h4 />}>
                            <AccordionTrigger
                                className="reception-packet-hop-trigger"
                                aria-label={`Inspect prefix ${index + 1}: ${hop.prefix}, ${hop.outcome}${candidateCount ? `, ${candidateCount}` : ""}`}
                            >
                                <span className="reception-packet-hop-number">{index + 1}</span>{" "}
                                <code>{hop.prefix}</code>{" "}
                                <span className="reception-packet-hop-summary">
                                    {hop.outcome} {candidateCount && <span>{candidateCount}</span>}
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
                                    {hop.outcome === "Excluded by policy"
                                        ? "This prefix is too short for hop matching."
                                        : candidatesUnknown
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
                                                        candidate.confidence === "Strong"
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
    );
}

export function ReceptionPacketOverview({
    overview,
    scrollRef,
    onSelectReception,
    parentGroup,
    pathSection,
    inspector = false,
    fixture = true,
    ...inspection
}: InspectionProps & {
    overview: PacketOverviewData;
    scrollRef?: Ref<HTMLElement>;
    onSelectReception: (row: PacketTableRow) => void;
    parentGroup?: ReactNode;
    pathSection?: ReactNode;
    inspector?: boolean;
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
    if (inspector || onInspectNode || fixture || pathSection)
        return (
            <section
                ref={scrollRef}
                className="reception-packet-overview packet-inspection"
                aria-label="Packet overview"
                data-overview-reception={row.id}
                data-path-reception={groupContext ? "" : undefined}
                data-packet-inspector={inspector ? "" : undefined}
            >
                {fixture && <p className="reception-packet-fixture">Synthetic fixture</p>}
                <ReceptionFacts
                    row={fixture && !packet ? { ...row, scopeUnavailable: true } : row}
                    reception={reception}
                    inspector={inspector}
                    now={now}
                    packet={packet}
                >
                    {inspector && packet && pathSection}
                </ReceptionFacts>
                {packet &&
                    (pathSection == null ? (
                        <AssessedPath path={packet.path} {...inspection} />
                    ) : (
                        !inspector && pathSection
                    ))}
                {(groupContext?.matchesWire ||
                    groupContext?.outside ||
                    groupContext?.possibleRepeat) && (
                    <div className="packet-group-context">
                        {groupContext.matchesWire && <strong>Matching wire packet</strong>}
                        {groupContext.outside && <p>Outside current filters or search</p>}
                        {groupContext.possibleRepeat && (
                            <p className="packet-group-warning" data-tone="amber">
                                <span aria-hidden="true">⚠ </span>Possible repeat
                            </p>
                        )}
                    </div>
                )}
                {parentGroup}
                {fixture && parentGroup === undefined && related}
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
                    <ReceptionObserverFacts reception={reception} grouped />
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
