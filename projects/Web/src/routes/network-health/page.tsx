"use client";

import { useInfiniteQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import {
    Timeline,
    TimelineItem,
    TimelineTitle,
    TimelineDescription,
    TimelineMarker,
} from "@ui-sdk/react/timeline";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import {
    DistantLinkHealthDocument,
    ForwardingDeclineHealthDocument,
    LinkDeclineHealthDocument,
    NetworkHealthDocument,
    NightGapHealthDocument,
    ObserverReceptionHealthDocument,
    PropagationHealthDocument,
    RepeaterActivityHealthDocument,
    ResolutionDeclineHealthDocument,
    RouteChangeHealthDocument,
    RoutingLoopHealthDocument,
    type DistantLinkHealthQuery,
    type ForwardingDeclineHealthQuery,
    type LinkDeclineHealthQuery,
    type NetworkHealthQuery,
    type NightGapHealthQuery,
    type ObserverReceptionHealthQuery,
    type PropagationHealthQuery,
    type RepeaterActivityHealthQuery,
    type ResolutionDeclineHealthQuery,
    type RouteChangeHealthQuery,
    type RoutingLoopHealthQuery,
} from "../../generated/graphql";
import { nextPage, packetGraphQL, sortableInstant } from "../../receptions/packet-data";
import "./page.css";

type ReportFinding = NetworkHealthQuery["observerReportFindings"]["edges"][number]["node"];
type ReceptionFinding =
    ObserverReceptionHealthQuery["observerReceptionFindings"]["edges"][number]["node"];
type RepeaterFinding =
    RepeaterActivityHealthQuery["repeaterActivityFindings"]["edges"][number]["node"];
type DeclineFinding =
    ForwardingDeclineHealthQuery["forwardingDeclineFindings"]["edges"][number]["node"];
type LinkFinding = LinkDeclineHealthQuery["linkDeclineFindings"]["edges"][number]["node"];
type DistantFinding = DistantLinkHealthQuery["distantLinkFindings"]["edges"][number]["node"];
type NightFinding = NightGapHealthQuery["nightGapFindings"]["edges"][number]["node"];
type PropagationFinding = PropagationHealthQuery["propagationFindings"]["edges"][number]["node"];
type LoopFinding = RoutingLoopHealthQuery["routingLoopFindings"]["edges"][number]["node"];
type ResolutionFinding =
    ResolutionDeclineHealthQuery["resolutionDeclineFindings"]["edges"][number]["node"];
type RouteFinding = RouteChangeHealthQuery["routeChangeFindings"]["edges"][number]["node"];
type Finding =
    | ReportFinding
    | ReceptionFinding
    | RepeaterFinding
    | DeclineFinding
    | LinkFinding
    | DistantFinding
    | NightFinding
    | PropagationFinding
    | LoopFinding
    | ResolutionFinding
    | RouteFinding;

const assessments = {
    STATUS_MISSING: "Missing status update · packets still arriving",
    FEED_MISSING: "Missing feed · suspected observer outage",
    INGESTION_FAILURE: "The Worker observed an ingestion interruption",
    COVERAGE_UNCERTAIN: "Coverage uncertain · cause unknown",
};

function timestamp(instant: string | null) {
    return instant ? (
        <time dateTime={instant}>{instant.slice(0, 19).replace("T", " ")}</time>
    ) : (
        "No evidence"
    );
}

function interval(seconds: unknown) {
    if (seconds == null) return "Interval unknown";
    const value = Number(seconds);
    return value % 60 === 0 ? `Every ${value / 60} min` : `Every ${value} s`;
}

function ReportSummary({ finding }: { finding: ReportFinding }) {
    const statusOnly = finding.assessment === "STATUS_MISSING";
    const regions = statusOnly
        ? "Regions"
        : finding.assessment === "COVERAGE_UNCERTAIN"
          ? "Regions with uncertain coverage"
          : "Regions that lost this feed";
    return (
        <>
            <p>
                {finding.recoveredAt &&
                    (finding.severity === "WARNING" ? "Warning: " : "Observation: ")}
                {assessments[finding.assessment]}
            </p>
            <p className="health-regions">
                {regions}: {finding.regionCodes.join(", ") || "Unknown"}
            </p>
        </>
    );
}

function signal(value: number | null) {
    return value == null ? "Unknown" : `${value} dBm`;
}

function ReceptionEvidence({ finding }: { finding: ReceptionFinding }) {
    return (
        <>
            <div>
                <dt>Receptions</dt>
                <dd>{String(finding.receptions)}</dd>
                <dd>
                    {timestamp(finding.from)} to {timestamp(finding.to)}
                </dd>
            </div>
            <div>
                <dt>Expected receptions</dt>
                <dd>{finding.baselineDays ? String(finding.expectedReceptions) : "Unknown"}</dd>
                <dd>
                    {finding.baselineDays
                        ? `Same hours on ${finding.baselineDays} of the prior 7 days`
                        : "No baseline for these hours"}
                </dd>
                <dd>
                    {timestamp(finding.baselineFrom)} to {timestamp(finding.baselineTo)}
                </dd>
            </div>
            <div>
                <dt>Peer receptions</dt>
                <dd>{String(finding.peerReceptions)}</dd>
                <dd>
                    {finding.peerCount === 1
                        ? "1 peer normally hears"
                        : `${finding.peerCount} peers normally hear`}{" "}
                    the same flood packets
                </dd>
            </div>
            <div>
                <dt>Noise floor</dt>
                <dd>{signal(finding.noiseFloor)}</dd>
            </div>
            <div>
                <dt>Minimum RSSI</dt>
                <dd>{signal(finding.minimumRssi)}</dd>
            </div>
            <div>
                <dt>Maximum RSSI</dt>
                <dd>{signal(finding.maximumRssi)}</dd>
            </div>
        </>
    );
}

function FindingTimes({ finding }: { finding: Finding }) {
    return (
        <>
            <div>
                <dt>First detected</dt>
                <dd>{timestamp(finding.detectedAt)}</dd>
            </div>
            <div>
                <dt>Last checked</dt>
                <dd>{timestamp(finding.checkedAt)}</dd>
            </div>
            {finding.recoveredAt && (
                <div>
                    <dt>
                        {"links" in finding
                            ? "Ended"
                            : "historyUnknown" in finding
                              ? "Expired"
                              : "Recovered"}
                    </dt>
                    <dd>{timestamp(finding.recoveredAt)}</dd>
                </div>
            )}
        </>
    );
}

function NightReport({ finding }: { finding: NightFinding }) {
    const name = finding.name?.trim() || finding.nodeId;
    const periods = [...finding.periods].sort(
        (a, b) => Date.parse(a.silentFrom) - Date.parse(b.silentFrom),
    );
    return (
        <article className="health-report">
            <div>
                <h3>{name}</h3>
                <p>
                    {finding.recoveredAt
                        ? "Overnight pattern ended"
                        : finding.coverageUnknown
                          ? "Overnight activity unknown · coverage gap"
                          : "Recurring overnight gaps"}
                </p>
                <p className="health-regions">
                    {finding.solar
                        ? "Local sunset and sunrise shown in UTC"
                        : "Fixed UTC windows · no solar comparison"}
                </p>
                <Button
                    aria-label={`Node details for ${name} · overnight gaps at ${finding.detectedAt}`}
                    render={<Link to="/nodes/$nodeId" params={{ nodeId: finding.nodeId }} />}
                >
                    Node details
                </Button>
            </div>
            <dl>
                <div>
                    <dt>Last 7 nights</dt>
                    <dd>
                        {finding.affectedNights} affected · {finding.coveredNights} with sufficient
                        coverage
                    </dd>
                </div>
                <div>
                    <dt>Minimum hop prefix</dt>
                    <dd>
                        {finding.minimumHopPrefixBytes}{" "}
                        {finding.minimumHopPrefixBytes === 1 ? "byte" : "bytes"}
                    </dd>
                </div>
                <FindingTimes finding={finding} />
            </dl>
            {periods.length > 0 && (
                <Timeline
                    className="night-gaps"
                    aria-label={`Overnight gaps for ${name} at ${finding.detectedAt}`}
                >
                    {periods.map((period) => (
                        <TimelineItem
                            key={period.silentFrom}
                            value={period.silentFrom}
                            className="night-gap"
                        >
                            <TimelineMarker className="night-gap-marker" />
                            <TimelineTitle className="night-gap-times" render={<div />}>
                                <strong>Silent from</strong> {timestamp(period.silentFrom)}
                                <br />
                                <strong>Returned</strong> {timestamp(period.returnedAt)}
                            </TimelineTitle>
                            <TimelineDescription render={<div />}>
                                <p>
                                    {finding.solar ? "Sunset" : "Window start"}:{" "}
                                    {timestamp(period.sunset)} ·{" "}
                                    {finding.solar ? "Sunrise" : "Window end"}:{" "}
                                    {timestamp(period.sunrise)}
                                </p>
                                <p>
                                    Forwarding hours: {period.forwardingHours} · Verified advert
                                    hours: {period.advertHours} · Reporting observers:{" "}
                                    {period.reportingObservers}
                                </p>
                                {period.batteryVoltage != null && (
                                    <p>Battery voltage: {period.batteryVoltage} V</p>
                                )}
                                {period.supplyVoltage != null && (
                                    <p>Supply voltage: {period.supplyVoltage} V</p>
                                )}
                                {period.uptimeResetAt && (
                                    <p>Uptime reset: {timestamp(period.uptimeResetAt)}</p>
                                )}
                            </TimelineDescription>
                        </TimelineItem>
                    ))}
                </Timeline>
            )}
        </article>
    );
}

const linkEvidence = {
    DIRECT_ADVERT: "Direct advert to listener",
    ADVERT_FIRST_HOP: "Advert to first hop",
    CONSECUTIVE_HOPS: "Inferred adjacent hops",
};

const percent = new Intl.NumberFormat(undefined, { style: "percent", maximumFractionDigits: 1 });

const eligibleOutcomes = [
    ["resolved", "Resolved"],
    ["ambiguous", "Ambiguous"],
    ["unknown", "Unknown"],
    ["unresolved", "Unresolved"],
] as const;
const otherOutcomes = [
    ["pending", "Unassessed / pending"],
    ["rejected", "Rejected advert"],
    ["unsupported", "Unsupported"],
    ["excluded", "Policy excluded"],
] as const;

function resolutionShare(counts: ResolutionFinding["current"]) {
    const eligible = eligibleOutcomes.reduce((sum, [key]) => sum + Number(counts[key]), 0);
    return eligible
        ? `${counts.resolved} of ${eligible} (${percent.format(Number(counts.resolved) / eligible)})`
        : "No eligible hops";
}

function ResolutionReport({ finding }: { finding: ResolutionFinding }) {
    const { regionCode, prefixBytes, minimumHopPrefixBytes, current, baseline } = finding;
    const label = `${regionCode} · ${prefixBytes} ${prefixBytes === 1 ? "byte" : "bytes"}`;
    return (
        <article className="health-report">
            <div>
                <h3>{label}</h3>
                <p>
                    {finding.recoveredAt
                        ? "Hop resolution recovered"
                        : finding.coverageUnknown
                          ? "Hop resolution unknown · coverage gap"
                          : "Hop resolution declined"}
                </p>
                <p className="health-regions">
                    Minimum hop prefix: {minimumHopPrefixBytes}{" "}
                    {minimumHopPrefixBytes === 1 ? "byte" : "bytes"}
                </p>
                <Button
                    aria-label={`Path Quality for ${label} at ${finding.detectedAt}`}
                    render={<Link to="/analytics" />}
                >
                    Path Quality
                </Button>
            </div>
            <dl>
                <div>
                    <dt>Observed hours</dt>
                    <dd>{resolutionShare(current)}</dd>
                    <dd>
                        {timestamp(finding.from)} to {timestamp(finding.to)}
                    </dd>
                </div>
                <div>
                    <dt>
                        Matching hours · {finding.baselineDays} paired{" "}
                        {finding.baselineDays === 1 ? "day" : "days"}
                    </dt>
                    <dd>{resolutionShare(baseline)}</dd>
                    <dd>
                        {timestamp(finding.baselineFrom)} to {timestamp(finding.baselineTo)}
                    </dd>
                </div>
                <div>
                    <dt>Prefixes by increase</dt>
                    <dd>{finding.prefixes.join(", ") || "None reported"}</dd>
                    {finding.newCollisions.length > 0 && (
                        <dd>
                            New collisions may explain the decline:{" "}
                            {finding.newCollisions.join(", ")}
                        </dd>
                    )}
                </div>
                <FindingTimes finding={finding} />
            </dl>
            <table className="resolution-counts" aria-label={`Flood hop outcomes for ${label}`}>
                <thead>
                    <tr>
                        <th scope="col">Outcome</th>
                        <th scope="col">Observed</th>
                        <th scope="col">Baseline</th>
                    </tr>
                </thead>
                {(
                    [
                        ["Eligible hops", eligibleOutcomes],
                        ["Outside the denominator", otherOutcomes],
                    ] as const
                ).map(([group, outcomes]) => (
                    <tbody key={group}>
                        <tr>
                            <th scope="rowgroup" colSpan={3}>
                                {group}
                            </th>
                        </tr>
                        {outcomes.map(([key, title]) => (
                            <tr key={key}>
                                <th scope="row">{title}</th>
                                <td>{String(current[key])}</td>
                                <td>{String(baseline[key])}</td>
                            </tr>
                        ))}
                    </tbody>
                ))}
            </table>
        </article>
    );
}

function LoopReport({ finding }: { finding: LoopFinding }) {
    const name = finding.name?.trim() || finding.nodeId;
    const eligible = Number(finding.eligibleReceptions);
    const affected = Number(finding.affectedReceptions);
    return (
        <article className="health-report">
            <div>
                <h3>{name}</h3>
                <p>
                    {finding.recoveredAt
                        ? "Routing loop pattern ended"
                        : finding.coverageUnknown
                          ? "Routing loops unknown · coverage gap"
                          : "Recurring routing loops"}
                </p>
                <Button
                    aria-label={`Node details for ${name} · routing loops at ${finding.detectedAt}`}
                    render={<Link to="/nodes/$nodeId" params={{ nodeId: finding.nodeId }} />}
                >
                    Node details
                </Button>
            </div>
            <dl>
                <div>
                    <dt>Affected flood receptions</dt>
                    <dd>
                        {eligible
                            ? `${finding.affectedReceptions} of ${finding.eligibleReceptions} eligible (${percent.format(affected / eligible)})`
                            : "No eligible receptions"}
                    </dd>
                </div>
                <div>
                    <dt>Distinct payloads</dt>
                    <dd>
                        {finding.distinctPayloads >= 3 ? "3 or more" : finding.distinctPayloads}
                    </dd>
                </div>
                <div>
                    <dt>Minimum hop prefix</dt>
                    <dd>
                        {finding.minimumHopPrefixBytes}{" "}
                        {finding.minimumHopPrefixBytes === 1 ? "byte" : "bytes"}
                    </dd>
                </div>
                <div>
                    <dt>Assessment window</dt>
                    <dd>
                        {timestamp(finding.from)} to {timestamp(finding.to)}
                    </dd>
                </div>
                <FindingTimes finding={finding} />
            </dl>
            {finding.examples.length > 0 && (
                <div className="loop-examples">
                    <h4>Representative resolved sections</h4>
                    {finding.examples.map((example, index) => (
                        <div className="loop-example" key={`${example.observedAt}-${index}`}>
                            {timestamp(example.observedAt)}
                            <ol aria-label={`Ordered hops for example ${index + 1}`}>
                                {example.hops.map((hop, position) => {
                                    const label = hop.name?.trim() || hop.nodeId;
                                    return (
                                        <li key={`${position}-${hop.nodeId}`}>
                                            {position > 0 && <span aria-hidden="true">→ </span>}
                                            <bdi>
                                                {hop.nodeId === finding.nodeId ? (
                                                    <strong>{label}</strong>
                                                ) : (
                                                    label
                                                )}
                                            </bdi>
                                        </li>
                                    );
                                })}
                            </ol>
                        </div>
                    ))}
                </div>
            )}
        </article>
    );
}

function activeHours(active: number, covered: number) {
    return covered
        ? `${active} of ${covered} covered hours active (${percent.format(active / covered)})`
        : "No covered hours";
}

function linkAssessment(finding: LinkFinding | DistantFinding) {
    if ("historyUnknown" in finding) {
        if (finding.recoveredAt) return "Distant link observation expired";
        return finding.historyUnknown ? "Distant link · insufficient history" : "New distant link";
    }
    if (finding.recoveredAt) return "Link activity recovered";
    if (finding.coverageUnknown) return "Link activity unknown · coverage gap";
    return finding.lost ? "Link lost · no activity observed" : "Link activity declined";
}

const kilometres = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });

function LinkActivity({
    finding,
}: {
    finding: Pick<DistantFinding, "receptions" | "activeHours">;
}) {
    return (
        <div>
            <dt>Latest 24-hour window with evidence</dt>
            <dd>Receptions: {String(finding.receptions)}</dd>
            <dd>Active hours: {finding.activeHours}</dd>
        </div>
    );
}

function LinkHistory({
    finding,
}: {
    finding: Pick<DistantFinding, "priorCoveredHours" | "historyUnknown">;
}) {
    return (
        <div>
            <dt>Prior 168 hours</dt>
            <dd>{finding.priorCoveredHours} hours covered</dd>
            <dd>
                {finding.historyUnknown
                    ? "Too little history to tell if this link is new"
                    : "Not seen during covered hours"}
            </dd>
        </div>
    );
}

function ObservationTimes({
    finding,
}: {
    finding: Pick<DistantFinding, "firstObserved" | "lastObserved">;
}) {
    return (
        <>
            <div>
                <dt>First observed</dt>
                <dd>{timestamp(finding.firstObserved)}</dd>
            </div>
            <div>
                <dt>Last observed</dt>
                <dd>{timestamp(finding.lastObserved)}</dd>
            </div>
        </>
    );
}

function PropagationReport({ finding }: { finding: PropagationFinding }) {
    return (
        <article className="health-report">
            <div>
                <h3>Possible propagation event</h3>
                <p>
                    <bdi>{finding.fromArea}</bdi> and <bdi>{finding.toArea}</bdi>
                </p>
                {finding.coverageChanged && (
                    <p>Observer coverage changed. New coverage could reveal existing links.</p>
                )}
                {finding.positionsChanged && (
                    <p>Reported positions changed. This could affect the distances.</p>
                )}
            </div>
            <dl>
                <ObservationTimes finding={finding} />
                <FindingTimes finding={finding} />
            </dl>
            <ul className="propagation-links" aria-label="Participating links">
                {finding.links.map((link) => {
                    const source = link.fromName?.trim() || link.fromNodeId;
                    const target = link.toName?.trim() || link.toNodeId;
                    return (
                        <li key={link.id}>
                            <div>
                                <h4>
                                    <bdi>{source}</bdi> <span aria-hidden="true">→</span>
                                    <span className="ks-visually-hidden">to</span>{" "}
                                    <bdi>{target}</bdi>
                                </h4>
                                <p className="health-regions">
                                    {kilometres.format(link.distanceKm)} km ·{" "}
                                    {linkEvidence[link.evidence]}
                                </p>
                            </div>
                            <dl>
                                <ObservationTimes finding={link} />
                                <LinkActivity finding={link} />
                                <LinkHistory finding={link} />
                            </dl>
                        </li>
                    );
                })}
            </ul>
        </article>
    );
}

function DistantEvidence({ finding }: { finding: DistantFinding }) {
    return (
        <>
            <div>
                <dt>Distance</dt>
                <dd>{kilometres.format(finding.distanceKm)} km</dd>
                <dd>Local threshold: {kilometres.format(finding.thresholdKm)} km</dd>
            </div>
            <div>
                <dt>Location sources</dt>
                <dd>From: {finding.fromLocationSource}</dd>
                <dd>To: {finding.toLocationSource}</dd>
            </div>
            <LinkHistory finding={finding} />
            <div>
                <dt>First observed</dt>
                <dd>{timestamp(finding.firstObserved)}</dd>
            </div>
            <LinkActivity finding={finding} />
        </>
    );
}

function LinkComparison({ finding }: { finding: LinkFinding }) {
    const baselineTo = new Date(Date.parse(finding.baselineFrom) + 7 * 86_400_000).toISOString();
    return (
        <>
            <div>
                <dt>Last 24 hours</dt>
                <dd>{activeHours(finding.recentHours, finding.recentCoveredHours)}</dd>
                <dd>
                    {timestamp(finding.from)} to {timestamp(finding.to)}
                </dd>
            </div>
            <div>
                <dt>Baseline · 7 days</dt>
                <dd>{activeHours(finding.baselineHours, finding.baselineCoveredHours)}</dd>
                <dd>
                    {timestamp(finding.baselineFrom)} to {timestamp(baselineTo)}
                </dd>
            </div>
        </>
    );
}

function Direction({ source, target }: { source: string; target: string }) {
    return (
        <h3>
            <bdi>{source}</bdi> <span aria-hidden="true">→</span>
            <span className="ks-visually-hidden">to</span> <bdi>{target}</bdi>
        </h3>
    );
}

function routeAssessment(finding: RouteFinding) {
    if (finding.recoveredAt) return "Route change ended";
    if (finding.coverageUnknown) return "Route unknown · coverage gap";
    if (finding.currentHops === null) return "No route observed";
    const longer = finding.currentHops > finding.previousHops;
    const fewer = finding.currentAlternatives < finding.previousAlternatives;
    if (longer && fewer) return "Longer detour · fewer first-hop choices";
    if (longer) return "Longer detour";
    return fewer ? "Fewer first-hop choices" : "Observed route changed";
}

function RoutePeriod({ finding, baseline }: { finding: RouteFinding; baseline: boolean }) {
    const hops = baseline ? finding.previousHops : finding.currentHops;
    const choices = baseline ? finding.previousAlternatives : finding.currentAlternatives;
    const covered = baseline ? finding.baselineCoveredHours : finding.recentCoveredHours;
    return (
        <div>
            <dt>{baseline ? "Baseline week" : "Observed day"}</dt>
            <dd>
                {hops === null
                    ? "No observed path"
                    : `Shortest route: ${hops} ${hops === 1 ? "hop" : "hops"}`}
            </dd>
            <dd>First-hop choices: {choices}</dd>
            <dd>
                {covered} of {baseline ? 168 : 24} hours covered
            </dd>
            <dd>
                {timestamp(baseline ? finding.baselineFrom : finding.from)} to{" "}
                {timestamp(baseline ? finding.baselineTo : finding.to)}
            </dd>
        </div>
    );
}

function RouteReport({ finding }: { finding: RouteFinding }) {
    const source = finding.fromName?.trim() || finding.fromNodeId;
    const target = finding.toName?.trim() || finding.toNodeId;
    return (
        <article className="health-report" id={`route-${finding.id}`}>
            <div>
                <Direction source={source} target={target} />
                <p>{routeAssessment(finding)}</p>
                <p className="health-regions">
                    Minimum hop prefix: {finding.minimumHopPrefixBytes}{" "}
                    {finding.minimumHopPrefixBytes === 1 ? "byte" : "bytes"}
                </p>
                {finding.bridgeNodeId && (
                    <>
                        <p>
                            Previous bridge:{" "}
                            <bdi>{finding.bridgeName?.trim() || finding.bridgeNodeId}</bdi>
                        </p>
                        <Button
                            aria-label={`Simulated bridge removal for ${source} to ${target} at ${finding.detectedAt}`}
                            render={
                                <Link
                                    to="/nodes/$nodeId"
                                    params={{ nodeId: finding.bridgeNodeId }}
                                />
                            }
                        >
                            Simulated bridge removal
                        </Button>
                    </>
                )}
            </div>
            <dl>
                <RoutePeriod finding={finding} baseline />
                <RoutePeriod finding={finding} baseline={false} />
                <FindingTimes finding={finding} />
            </dl>
        </article>
    );
}

function LinkReport({ finding }: { finding: LinkFinding | DistantFinding }) {
    const source = finding.fromName?.trim() || finding.fromNodeId;
    const target = finding.toName?.trim() || finding.toNodeId;
    const evidence = linkEvidence[finding.evidence];
    const distant = "historyUnknown" in finding;
    return (
        <article className="health-report">
            <div>
                <Direction source={source} target={target} />
                <p>{linkAssessment(finding)}</p>
                <p className="health-regions">{evidence}</p>
                <Button
                    aria-label={`Neighbor history for ${source} to ${target}, ${evidence} at ${finding.detectedAt}${distant ? " (distant link)" : ""}`}
                    render={<Link to="/nodes/$nodeId" params={{ nodeId: finding.fromNodeId }} />}
                >
                    Neighbor history
                </Button>
            </div>
            <dl>
                {distant ? (
                    <DistantEvidence finding={finding} />
                ) : (
                    <LinkComparison finding={finding} />
                )}
                <div>
                    <dt>Last observed</dt>
                    <dd>{timestamp(finding.lastObserved)}</dd>
                    {finding.evidence !== "DIRECT_ADVERT" && (
                        <dd>
                            Minimum hop prefix: {finding.minimumHopPrefixBytes}{" "}
                            {finding.minimumHopPrefixBytes === 1 ? "byte" : "bytes"}
                        </dd>
                    )}
                </div>
                <FindingTimes finding={finding} />
            </dl>
        </article>
    );
}

function inactivityLimit(seconds: unknown) {
    const value = Number(seconds);
    if (value % 86400 === 0) return `${value / 86400} ${value === 86400 ? "day" : "days"}`;
    if (value % 3600 === 0) return `${value / 3600} h`;
    if (value % 60 === 0) return `${value / 60} min`;
    return `${value} s`;
}

function ForwardingEvidence({ finding }: { finding: DeclineFinding }) {
    return (
        <>
            <div>
                <dt>Forwarded payloads</dt>
                <dd>
                    {String(finding.forwarded)} actual · {String(finding.expectedForwarded)}{" "}
                    expected
                </dd>
                <dd>Excludes adverts</dd>
            </div>
            <div>
                <dt>Regional traffic</dt>
                <dd>
                    {String(finding.regionalTraffic)} actual ·{" "}
                    {String(finding.expectedRegionalTraffic)} expected
                </dd>
            </div>
            <div>
                <dt>Two completed hours</dt>
                <dd>
                    {timestamp(finding.from)} to {timestamp(finding.to)}
                </dd>
            </div>
            <div>
                <dt>Usual activity</dt>
                <dd>Same hours on {finding.baselineDays} of the prior 7 days</dd>
            </div>
        </>
    );
}

function repeaterAssessment(finding: RepeaterFinding | DeclineFinding) {
    if ("forwarded" in finding) {
        if (finding.recoveredAt) return "Forwarding recovered";
        return finding.insufficientEvidence
            ? "Insufficient evidence of a forwarding decline"
            : "Forwarding declined despite a recent advert";
    }
    if (finding.recoveredAt) return "Repeater activity resumed";
    return finding.coverageUnknown
        ? "Repeater activity unknown · coverage gap"
        : "Inactive repeater";
}

function RepeaterReport({ finding }: { finding: RepeaterFinding | DeclineFinding }) {
    const name = finding.nodeName?.trim() || finding.nodeId;
    const decline = "forwarded" in finding;
    const destination = decline ? "Repeater traffic" : "Node details";
    return (
        <article className="health-report">
            <div>
                <h3>{name}</h3>
                <p>{repeaterAssessment(finding)}</p>
                <p className="health-regions">
                    {finding.reportingObservers} of {finding.usualObservers} usual observers
                    reporting
                </p>
                <Button
                    aria-label={`${destination} for ${name} at ${finding.detectedAt}`}
                    render={<Link to="/nodes/$nodeId" params={{ nodeId: finding.nodeId }} />}
                >
                    {destination}
                </Button>
            </div>
            <dl>
                {decline && <ForwardingEvidence finding={finding} />}
                <div>
                    <dt>Last verified advert</dt>
                    <dd>{timestamp(finding.lastAdvert)}</dd>
                    <dd>Signed time, not arrival</dd>
                </div>
                <div>
                    {decline ? (
                        <dt>Forwarding policy</dt>
                    ) : (
                        <>
                            <dt>Last strongly attributed forwarding</dt>
                            <dd>{timestamp(finding.lastForwarding)}</dd>
                        </>
                    )}
                    <dd>
                        Minimum hop prefix: {finding.minimumHopPrefixBytes}{" "}
                        {finding.minimumHopPrefixBytes === 1 ? "byte" : "bytes"}
                    </dd>
                </div>
                {!decline && (
                    <div>
                        <dt>Inactivity limit</dt>
                        <dd>{inactivityLimit(finding.limitSeconds)}</dd>
                        <dd>Without a verified advert or strongly attributed forwarding</dd>
                    </div>
                )}
                <FindingTimes finding={finding} />
            </dl>
        </article>
    );
}

function ObserverReport({ finding }: { finding: ReportFinding | ReceptionFinding }) {
    const name = finding.observerName?.trim() || finding.observerId;
    const reception = "insufficientEvidence" in finding;
    // Report gaps need lead-up and recovery; reception comparisons have exact arrival bounds.
    const from = reception
        ? finding.from
        : new Date(Date.parse(finding.detectedAt) - 3_600_000).toISOString();
    const to = reception
        ? finding.to
        : new Date(Date.parse(finding.recoveredAt ?? finding.checkedAt) + 1_000).toISOString();
    return (
        <article className="health-report">
            <div>
                <h3>{name}</h3>
                {reception ? (
                    <>
                        <p>
                            {finding.insufficientEvidence
                                ? "Insufficient evidence of a receiver problem"
                                : "Sustained reception drop"}
                        </p>
                        <p className="health-regions">
                            Status reports received · Two complete hours
                        </p>
                    </>
                ) : (
                    <ReportSummary finding={finding} />
                )}
                <Button
                    aria-label={`Packet history for ${name} at ${finding.detectedAt}${reception ? " (reception comparison)" : ""}`}
                    render={
                        <Link
                            to="/packets"
                            search={{
                                observerIds: [finding.observerId],
                                from,
                                to,
                                packetMode: "receptions",
                            }}
                        />
                    }
                >
                    Packet history
                </Button>
            </div>
            <dl>
                {reception && <ReceptionEvidence finding={finding} />}
                {!reception && (
                    <>
                        <div>
                            <dt>Last status</dt>
                            <dd>{timestamp(finding.lastStatusArrival)}</dd>
                            <dd>{interval(finding.expectedStatusSeconds)}</dd>
                        </div>
                        <div>
                            <dt>Last packet</dt>
                            <dd>{timestamp(finding.lastPacketArrival)}</dd>
                            <dd>{interval(finding.expectedPacketSeconds)}</dd>
                        </div>
                    </>
                )}
                <FindingTimes finding={finding} />
            </dl>
        </article>
    );
}

function latestFindings(pages: { findings: Finding[] }[]) {
    const latest = new Map<string, Finding>();
    for (const { findings } of pages) {
        for (const finding of findings) {
            const previous = latest.get(finding.id);
            // A recovery can move a finding across the cursor. The same incident never reopens.
            if (previous?.recoveredAt && !finding.recoveredAt) continue;
            if (
                !previous ||
                (finding.recoveredAt && !previous.recoveredAt) ||
                sortableInstant(finding.checkedAt) > sortableInstant(previous.checkedAt)
            ) {
                latest.set(finding.id, finding);
            }
        }
    }
    return [...latest.values()];
}

type Check =
    | "observer reports"
    | "observer receptions"
    | "repeater activity"
    | "forwarding declines"
    | "link declines"
    | "distant links"
    | "overnight gaps"
    | "propagation events"
    | "routing loops"
    | "resolution declines"
    | "route changes";

async function loadFindings(check: Check, after: string | null, signal: AbortSignal) {
    const client = packetGraphQL();
    const options = { variables: { first: 25, after }, signal };
    switch (check) {
        case "observer reports":
            return (await client.request({ ...options, document: NetworkHealthDocument }))
                .observerReportFindings;
        case "observer receptions":
            return (await client.request({ ...options, document: ObserverReceptionHealthDocument }))
                .observerReceptionFindings;
        case "repeater activity":
            return (await client.request({ ...options, document: RepeaterActivityHealthDocument }))
                .repeaterActivityFindings;
        case "forwarding declines":
            return (await client.request({ ...options, document: ForwardingDeclineHealthDocument }))
                .forwardingDeclineFindings;
        case "link declines":
            return (await client.request({ ...options, document: LinkDeclineHealthDocument }))
                .linkDeclineFindings;
        case "distant links":
            return (await client.request({ ...options, document: DistantLinkHealthDocument }))
                .distantLinkFindings;
        case "overnight gaps":
            return (await client.request({ ...options, document: NightGapHealthDocument }))
                .nightGapFindings;
        case "propagation events":
            return (await client.request({ ...options, document: PropagationHealthDocument }))
                .propagationFindings;
        case "routing loops":
            return (await client.request({ ...options, document: RoutingLoopHealthDocument }))
                .routingLoopFindings;
        case "resolution declines":
            return (await client.request({ ...options, document: ResolutionDeclineHealthDocument }))
                .resolutionDeclineFindings;
        case "route changes":
            return (await client.request({ ...options, document: RouteChangeHealthDocument }))
                .routeChangeFindings;
    }
}

function useFindings(check: Check) {
    const query = useInfiniteQuery({
        queryKey: ["network-health", check],
        initialPageParam: null as string | null,
        queryFn: async ({ signal, pageParam }) => {
            const result = await loadFindings(check, pageParam, signal);
            return {
                findings: result.edges.map(({ node }) => node),
                next: nextPage(result.pageInfo, pageParam),
            };
        },
        getNextPageParam: (page) => page.next,
        retry: false,
        gcTime: 0,
    });
    return [check, query] as const;
}

function isWarning(finding: Finding) {
    if ("historyUnknown" in finding || "links" in finding) return false;
    if ("coverageUnknown" in finding) return !finding.coverageUnknown;
    return "severity" in finding ? finding.severity === "WARNING" : !finding.insufficientEvidence;
}

export default function NetworkHealthPage() {
    const checks = [
        useFindings("observer reports"),
        useFindings("observer receptions"),
        useFindings("repeater activity"),
        useFindings("forwarding declines"),
        useFindings("link declines"),
        useFindings("distant links"),
        useFindings("overnight gaps"),
        useFindings("propagation events"),
        useFindings("routing loops"),
        useFindings("resolution declines"),
        useFindings("route changes"),
    ] as const;
    const findings = checks.flatMap(([, query]) => latestFindings(query.data?.pages ?? []));
    const groups = [
        ["Warnings", findings.filter((item) => !item.recoveredAt && isWarning(item))],
        ["Observations", findings.filter((item) => !item.recoveredAt && !isWarning(item))],
        [
            "Recovered",
            findings.filter(
                (item) => item.recoveredAt && !("historyUnknown" in item) && !("links" in item),
            ),
        ],
        ["Expired", findings.filter((item) => item.recoveredAt && "historyUnknown" in item)],
        ["Ended", findings.filter((item) => item.recoveredAt && "links" in item)],
    ] as const;
    return (
        <section className="app-section network-health" aria-labelledby="section-heading">
            <h1 id="section-heading">Network Health</h1>
            <div className="health-intro">
                <p>Observer and repeater activity · All times UTC</p>
                <Button
                    disabled={checks.some(([, query]) => query.isFetching)}
                    onClick={() => Promise.all(checks.map(([, query]) => query.refetch()))}
                >
                    Refresh findings
                </Button>
            </div>
            {checks.map(([label, query]) => (
                <div key={label}>
                    {query.isPending && <LoadingState label={`Loading ${label}`} />}
                    {query.isRefetchError && (
                        <p role="alert">
                            Could not refresh {label}. These findings may be outdated.
                        </p>
                    )}
                    {query.isLoadingError && (
                        <SectionError
                            title={`Could not load ${label}`}
                            retryLabel={`Retry ${label}`}
                            onRetry={() => query.refetch()}
                        />
                    )}
                </div>
            ))}
            {checks.every(([, query]) => query.isSuccess) && !findings.length && (
                <p role="status">No network health findings.</p>
            )}
            {findings.some((finding) => "forwarded" in finding) && (
                <p>
                    <strong>Forwarding warnings:</strong> In each of two complete hours, forwarding
                    must fall to 25% of normal or less while regional traffic stays at or above 50%.
                    The baseline requires at least 5 non-advert payloads per hour and 3 usable days
                    in the prior week.
                </p>
            )}
            {findings.some((finding) => "historyUnknown" in finding) && (
                <p>
                    <strong>Distant links:</strong> The threshold starts at 100 km. If the source
                    had at least 8 distinct neighbors with known locations, Pulsas uses the median
                    distance to those neighbors when it is higher. Pulsas labels a link new if the
                    prior 168 hours include at least 126 hours of coverage and no observations of
                    that link. One distant link does not establish ducting.
                </p>
            )}
            {findings.some((finding) => "links" in finding) && (
                <p>
                    <strong>Possible propagation:</strong> At least 3 distinct physical links with
                    known prior history appeared at unusual distances within 3 hours of each other.
                    Each end must be within 50 km of the corresponding end of the same reference
                    link. Repeated receptions count only once. This pattern does not confirm
                    tropospheric ducting.
                </p>
            )}
            {findings.some((finding) => "examples" in finding) && (
                <p>
                    <strong>Routing loops:</strong> A flood path returns to the same repeater within
                    one continuous section of resolved hops. A matching prefix alone is not enough.
                    Each reception counts once per repeater, even if the path returns several times.
                    Copies of one payload count as one distinct payload.
                </p>
            )}
            {findings.some((finding) => "newCollisions" in finding) && (
                <div>
                    <p>
                        <strong>Hop resolution:</strong> The share is resolved hops divided by all
                        resolved, ambiguous, unknown and unresolved hops. A warning requires a drop
                        of at least 20 percentage points in each of 2 completed hours against
                        matching hours on at least 3 paired days in the prior 7 days, with at least
                        30 eligible hops per hour. The baseline spans the first to last matched day
                        and includes only matching hours. This measures attribution, not radio
                        performance.
                    </p>
                    <p>
                        <strong>Prefixes:</strong> Ranked by increases in ambiguous, unknown and
                        unresolved hops, not total counts. Older summaries lack prefixes for unknown
                        and unresolved hops. Only ambiguous prefixes with multiple candidate nodes
                        can be new collisions.
                    </p>
                </div>
            )}
            {findings.some((finding) => "previousHops" in finding) && (
                <p>
                    <strong>Observed routes:</strong> Each direction is assessed separately.
                    First-hop choices count distinct next nodes, including the primary choice. A
                    missing route does not establish a physical network split. Bridge removal
                    estimates are simulations, not observed changes.
                </p>
            )}
            {groups.map(
                ([label, items]) =>
                    items.length > 0 && (
                        <section
                            key={label}
                            aria-label={label}
                            className={label === "Warnings" ? "health-warnings" : undefined}
                        >
                            <h2>{label}</h2>
                            {items.map((finding) => {
                                if ("previousHops" in finding)
                                    return (
                                        <RouteReport
                                            key={`route-${finding.id}`}
                                            finding={finding}
                                        />
                                    );
                                if ("newCollisions" in finding)
                                    return (
                                        <ResolutionReport
                                            key={`resolution-${finding.id}`}
                                            finding={finding}
                                        />
                                    );
                                if ("examples" in finding)
                                    return (
                                        <LoopReport key={`loop-${finding.id}`} finding={finding} />
                                    );
                                if ("links" in finding)
                                    return (
                                        <PropagationReport
                                            key={`propagation-${finding.id}`}
                                            finding={finding}
                                        />
                                    );
                                if ("periods" in finding)
                                    return (
                                        <NightReport
                                            key={`night-${finding.id}`}
                                            finding={finding}
                                        />
                                    );
                                if ("fromNodeId" in finding)
                                    return (
                                        <LinkReport
                                            key={`${"historyUnknown" in finding ? "distant" : "link"}-${finding.id}`}
                                            finding={finding}
                                        />
                                    );
                                return "nodeId" in finding ? (
                                    <RepeaterReport
                                        key={`${"forwarded" in finding ? "decline" : "repeater"}-${finding.id}`}
                                        finding={finding}
                                    />
                                ) : (
                                    <ObserverReport
                                        key={`${"severity" in finding ? "report" : "reception"}-${finding.id}`}
                                        finding={finding}
                                    />
                                );
                            })}
                        </section>
                    ),
            )}
            <div className="health-intro">
                {checks.map(
                    ([label, query]) =>
                        query.hasNextPage && (
                            <div key={label}>
                                {query.isFetchNextPageError && (
                                    <p role="alert">Could not load more {label}. Try again.</p>
                                )}
                                <Button
                                    disabled={query.isFetching}
                                    onClick={() => query.fetchNextPage()}
                                >
                                    Load more {label}
                                </Button>
                            </div>
                        ),
                )}
            </div>
        </section>
    );
}
