import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import type { DistantFinding, LinkFinding, PropagationFinding } from "./findings";
import { Direction, FindingTimes, percent, timestamp } from "./report-details";

const linkEvidence = {
    DIRECT_ADVERT: "Direct advert to listener",
    ADVERT_FIRST_HOP: "Advert to first hop",
    CONSECUTIVE_HOPS: "Inferred adjacent hops",
};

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

export function PropagationReport({ finding }: { finding: PropagationFinding }) {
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

export function LinkReport({ finding }: { finding: LinkFinding | DistantFinding }) {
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

export function DistantLinkNote() {
    return (
        <p>
            <strong>Distant links:</strong> The threshold starts at 100 km. If the source had at
            least 8 distinct neighbors with known locations, Pulsas uses the median distance to
            those neighbors when it is higher. Pulsas labels a link new if the prior 168 hours
            include at least 126 hours of coverage and no observations of that link. One distant
            link does not establish ducting.
        </p>
    );
}

export function PropagationNote() {
    return (
        <p>
            <strong>Possible propagation:</strong> At least 3 distinct physical links with known
            prior history appeared at unusual distances within 3 hours of each other. Each end must
            be within 50 km of the corresponding end of the same reference link. Repeated receptions
            count only once. This pattern does not confirm tropospheric ducting.
        </p>
    );
}
