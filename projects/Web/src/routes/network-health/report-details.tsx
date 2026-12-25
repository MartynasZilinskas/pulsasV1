import type { Finding } from "./findings";

export const percent = new Intl.NumberFormat(undefined, {
    style: "percent",
    maximumFractionDigits: 1,
});

export function timestamp(instant: string | null) {
    return instant ? (
        <time dateTime={instant}>{instant.slice(0, 19).replace("T", " ")}</time>
    ) : (
        "No evidence"
    );
}

export function FindingTimes({ finding }: { finding: Finding }) {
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

export function Direction({ source, target }: { source: string; target: string }) {
    return (
        <h3>
            <bdi>{source}</bdi> <span aria-hidden="true">→</span>
            <span className="ks-visually-hidden">to</span> <bdi>{target}</bdi>
        </h3>
    );
}
