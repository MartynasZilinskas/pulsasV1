"use client";

import { useQuery, type UseQueryResult } from "@tanstack/react-query";
import { Button } from "@ui-sdk/react/button";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { readSimulatedObservers, type SimulatedObserver } from "./simulated-status";
import "../../components/ui/badge.css";
import "./simulated-observers.css";

const time = createTimestampFormatter("UTC");
const states = {
    online: { label: "Online", tone: "green" },
    offline: { label: "Offline", tone: "neutral" },
    stale: { label: "Stale", tone: "amber" },
};

function snapshotStatus(status: UseQueryResult<SimulatedObserver[]>) {
    if (status.isPaused || status.isError) {
        const message = status.isPaused
            ? "Refresh paused. Check your connection."
            : "Couldn’t load the generator status. Check the generator and refresh.";
        return status.data?.length
            ? `${message} Showing the last snapshot from ${time.format(status.dataUpdatedAt)}.`
            : message;
    }
    if (status.isPending || status.isFetching) return "Checking the generator…";
    if (!status.data.length) return "No simulated observers reported.";
    return `Last checked: ${time.format(status.dataUpdatedAt)}`;
}

export default function SimulatedObservers() {
    const status = useQuery({
        queryKey: ["simulated-observers"],
        queryFn: ({ signal }) => readSimulatedObservers(signal),
        retry: false,
        refetchOnWindowFocus: false,
    });

    return (
        <section className="app-section simulated-observers" aria-labelledby="simulated-title">
            <header>
                <h1 id="simulated-title">Simulated observers</h1>
                <Button
                    className="simulated-refresh"
                    disabled={status.isFetching}
                    focusableWhenDisabled
                    onClick={() => void status.refetch()}
                >
                    Refresh
                </Button>
            </header>
            <p>These states come from the traffic generator, not live observer presence.</p>
            <p role="status" aria-atomic="true" className="simulated-check">
                {snapshotStatus(status)}
            </p>
            {!!status.data?.length && (
                <ul role="list" aria-label="Simulated observers">
                    {status.data.map((observer) => (
                        <li key={observer.publicKey}>
                            <div>
                                <header>
                                    <h2>{observer.name || "Unnamed observer"}</h2>
                                    <span
                                        className="ks-badge"
                                        data-tone={states[observer.state].tone}
                                    >
                                        {states[observer.state].label}
                                    </span>
                                </header>
                                <code className="ks-public-key">
                                    <span className="ks-visually-hidden">Public key: </span>
                                    {observer.publicKey}
                                </code>
                            </div>
                            <dl>
                                <div>
                                    <dt>Region</dt>
                                    <dd>{observer.region || "Unknown"}</dd>
                                </div>
                                <div>
                                    <dt>Model</dt>
                                    <dd>{observer.model || "Unknown"}</dd>
                                </div>
                                <div>
                                    <dt>Firmware</dt>
                                    <dd>{observer.firmwareVersion || "Unknown"}</dd>
                                </div>
                                <div>
                                    <dt>Last report</dt>
                                    <dd>
                                        <time dateTime={observer.timestamp}>
                                            {time.format(Date.parse(observer.timestamp))}
                                        </time>
                                    </dd>
                                </div>
                            </dl>
                        </li>
                    ))}
                </ul>
            )}
        </section>
    );
}
