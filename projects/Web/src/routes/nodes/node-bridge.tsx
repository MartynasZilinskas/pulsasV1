"use client";

import { Button } from "@ui-sdk/react/button";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { useNodeBridge } from "../../nodes/use-node-bridge";
import { Arrival, ArrivalRange } from "../analytics/traffic-trends";
import type { Period } from "../observation-period";
import { packetCount } from "./observer-values";

const percent = new Intl.NumberFormat(undefined, { style: "percent", maximumSignificantDigits: 4 });

export function NodeBridge({ nodeId, period }: { nodeId: string; period: Period }) {
    const query = useNodeBridge(nodeId, period);
    const report = query.data;
    const impact = report?.impact;
    return (
        <section className="node-bridge" aria-label="Bridge impact">
            <div className="node-section-title">
                <h4>Bridge impact</h4>
                <span>Experimental</span>
            </div>
            {query.isPending && <p role="status">Loading bridge impact…</p>}
            {query.isError && (
                <div className="node-retry">
                    <span role="alert">
                        {report
                            ? "Couldn’t refresh bridge impact. Showing the last calculation."
                            : "Couldn’t load bridge impact."}
                    </span>
                    <Button className="node-action" onClick={() => query.refetch()}>
                        Retry bridge impact
                    </Button>
                </div>
            )}
            {report === null && !query.isError && (
                <p role="status">Waiting for the first bridge calculation for {period}…</p>
            )}
            {report && (
                <>
                    {impact ? (
                        <>
                            <dl className="node-facts" aria-live="polite" aria-atomic="true">
                                <dt>Shortest-path betweenness</dt>
                                <dd>{percent.format(impact.score)}</dd>
                            </dl>
                            <p>Without this repeater in the model:</p>
                            <dl className="node-facts">
                                <dt>Pairs losing all paths</dt>
                                <dd>{packetCount(impact.lostPairs)}</dd>
                                <dt>Pairs with only longer paths</dt>
                                <dd>{packetCount(impact.detourPairs)}</dd>
                            </dl>
                            <p>
                                A → B and B → A count separately. These estimates don’t prove an
                                outage or network split and don’t measure traffic, reach or
                                delivery.
                            </p>
                        </>
                    ) : (
                        <p role="status">
                            Bridge impact unavailable. No eligible evidence for this repeater in
                            this period.
                        </p>
                    )}
                    <p>
                        Nodes: {packetCount(report.nodeCount)} · Directed links:{" "}
                        {packetCount(report.edgeCount)}
                        <br />
                        Calculated <Arrival value={report.calculatedAt} />
                    </p>
                    <Collapsible>
                        <CollapsibleTrigger className="node-action">
                            How bridge impact works
                        </CollapsibleTrigger>
                        <CollapsiblePanel>
                            <p>
                                Evidence window: <ArrivalRange {...report} />
                            </p>
                            <p>
                                Each link supported by observations counts as one hop in its
                                observed direction. Only repeaters can relay paths. Stale repeaters
                                need recent forwarding evidence unless they also act as observers.
                            </p>
                            <p>
                                For each ordered pair, the score counts the fraction of shortest
                                paths through this repeater. It excludes pairs that start or end
                                here and divides the sum by (n − 1)(n − 2), where n is the number of
                                nodes in the model.
                            </p>
                        </CollapsiblePanel>
                    </Collapsible>
                </>
            )}
        </section>
    );
}
