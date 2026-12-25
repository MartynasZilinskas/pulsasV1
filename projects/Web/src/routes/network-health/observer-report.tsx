import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import type { ReceptionFinding, ReportFinding } from "./findings";
import { FindingTimes, timestamp } from "./report-details";

const assessments = {
    STATUS_MISSING: "Missing status update · packets still arriving",
    FEED_MISSING: "Missing feed · suspected observer outage",
    INGESTION_FAILURE: "The Worker observed an ingestion interruption",
    COVERAGE_UNCERTAIN: "Coverage uncertain · cause unknown",
};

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

export function ObserverReport({ finding }: { finding: ReportFinding | ReceptionFinding }) {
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
