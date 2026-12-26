import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import type { ResolutionFinding } from "./findings";
import { FindingTimes, percent, timestamp } from "./report-details";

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

export function ResolutionReport({ finding }: { finding: ResolutionFinding }) {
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
                    render={<Link to="/analytics" search={{ view: "quality" }} />}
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

export function ResolutionNote() {
    return (
        <div>
            <p>
                <strong>Hop resolution:</strong> The share is resolved hops divided by all resolved,
                ambiguous, unknown and unresolved hops. A warning requires a drop of at least 20
                percentage points in each of 2 completed hours against matching hours on at least 3
                paired days in the prior 7 days, with at least 30 eligible hops per hour. The
                baseline spans the first to last matched day and includes only matching hours. This
                measures attribution, not radio performance.
            </p>
            <p>
                <strong>Prefixes:</strong> Ranked by increases in ambiguous, unknown and unresolved
                hops, not total counts. Older summaries lack prefixes for unknown and unresolved
                hops. Only ambiguous prefixes with multiple candidate nodes can be new collisions.
            </p>
        </div>
    );
}
