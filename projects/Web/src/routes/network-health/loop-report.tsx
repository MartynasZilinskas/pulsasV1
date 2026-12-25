import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import type { LoopFinding } from "./findings";
import { FindingTimes, percent, timestamp } from "./report-details";

export function LoopReport({ finding }: { finding: LoopFinding }) {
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

export function LoopNote() {
    return (
        <p>
            <strong>Routing loops:</strong> A flood path returns to the same repeater within one
            continuous section of resolved hops. A matching prefix alone is not enough. Each
            reception counts once per repeater, even if the path returns several times. Copies of
            one payload count as one distinct payload.
        </p>
    );
}
