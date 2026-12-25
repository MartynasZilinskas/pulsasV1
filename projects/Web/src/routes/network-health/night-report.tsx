import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import {
    Timeline,
    TimelineItem,
    TimelineTitle,
    TimelineDescription,
    TimelineMarker,
} from "@ui-sdk/react/timeline";
import type { NightFinding } from "./findings";
import { FindingTimes, timestamp } from "./report-details";

export function NightReport({ finding }: { finding: NightFinding }) {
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
