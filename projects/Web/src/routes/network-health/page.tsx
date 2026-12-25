"use client";

import { Button } from "@ui-sdk/react/button";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { useFindings, type Finding } from "./findings";
import { DistantLinkNote, LinkReport, PropagationNote, PropagationReport } from "./link-reports";
import { LoopNote, LoopReport } from "./loop-report";
import { NightReport } from "./night-report";
import { ObserverReport } from "./observer-report";
import { ForwardingNote, RepeaterReport } from "./repeater-report";
import { ResolutionNote, ResolutionReport } from "./resolution-report";
import { RouteNote, RouteReport } from "./route-report";
import "./page.css";

function isWarning(finding: Finding) {
    if ("historyUnknown" in finding || "links" in finding) return false;
    if ("coverageUnknown" in finding) return !finding.coverageUnknown;
    return "severity" in finding ? finding.severity === "WARNING" : !finding.insufficientEvidence;
}

function renderReport(finding: Finding) {
    const { id } = finding;
    if ("previousHops" in finding) return <RouteReport key={`route-${id}`} finding={finding} />;
    if ("newCollisions" in finding)
        return <ResolutionReport key={`resolution-${id}`} finding={finding} />;
    if ("examples" in finding) return <LoopReport key={`loop-${id}`} finding={finding} />;
    if ("links" in finding)
        return <PropagationReport key={`propagation-${id}`} finding={finding} />;
    if ("periods" in finding) return <NightReport key={`night-${id}`} finding={finding} />;
    if ("fromNodeId" in finding) {
        const family = "historyUnknown" in finding ? "distant" : "link";
        return <LinkReport key={`${family}-${id}`} finding={finding} />;
    }
    if ("nodeId" in finding) {
        const family = "forwarded" in finding ? "decline" : "repeater";
        return <RepeaterReport key={`${family}-${id}`} finding={finding} />;
    }
    const family = "severity" in finding ? "report" : "reception";
    return <ObserverReport key={`${family}-${id}`} finding={finding} />;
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
    ];
    const findings = checks.flatMap((check) => check.findings);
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
                    disabled={checks.some(({ query }) => query.isFetching)}
                    onClick={() => Promise.all(checks.map(({ query }) => query.refetch()))}
                >
                    Refresh findings
                </Button>
            </div>
            {checks.map(({ label, query }) => (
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
            {checks.every(({ query }) => query.isSuccess) && !findings.length && (
                <p role="status">No network health findings.</p>
            )}
            {findings.some((finding) => "forwarded" in finding) && <ForwardingNote />}
            {findings.some((finding) => "historyUnknown" in finding) && <DistantLinkNote />}
            {findings.some((finding) => "links" in finding) && <PropagationNote />}
            {findings.some((finding) => "examples" in finding) && <LoopNote />}
            {findings.some((finding) => "newCollisions" in finding) && <ResolutionNote />}
            {findings.some((finding) => "previousHops" in finding) && <RouteNote />}
            {groups.map(
                ([label, items]) =>
                    items.length > 0 && (
                        <section
                            key={label}
                            aria-label={label}
                            className={label === "Warnings" ? "health-warnings" : undefined}
                        >
                            <h2>{label}</h2>
                            {items.map(renderReport)}
                        </section>
                    ),
            )}
            <div className="health-intro">
                {checks.map(
                    ({ label, query }) =>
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
