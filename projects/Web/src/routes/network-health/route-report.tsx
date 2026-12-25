import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import type { RouteFinding } from "./findings";
import { Direction, FindingTimes, timestamp } from "./report-details";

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

export function RouteReport({ finding }: { finding: RouteFinding }) {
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

export function RouteNote() {
    return (
        <p>
            <strong>Observed routes:</strong> Each direction is assessed separately. First-hop
            choices count distinct next nodes, including the primary choice. A missing route does
            not establish a physical network split. Bridge removal estimates are simulations, not
            observed changes.
        </p>
    );
}
