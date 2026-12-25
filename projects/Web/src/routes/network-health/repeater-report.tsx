import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import type { DeclineFinding, RepeaterFinding } from "./findings";
import { FindingTimes, timestamp } from "./report-details";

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

export function RepeaterReport({ finding }: { finding: RepeaterFinding | DeclineFinding }) {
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

export function ForwardingNote() {
    return (
        <p>
            <strong>Forwarding warnings:</strong> In each of two complete hours, forwarding must
            fall to 25% of normal or less while regional traffic stays at or above 50%. The baseline
            requires at least 5 non-advert payloads per hour and 3 usable days in the prior week.
        </p>
    );
}
