import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { useEffect, useState } from "react";
import { useStore } from "zustand";
import {
    AdvertReceptionCard,
    EvidenceCardSkeleton,
    NeighborCard,
} from "../../components/nodes/node-evidence-cards";
import { receptionAgeLabel } from "../../components/packets/packet-table";
import { PacketTypeBadge } from "../../components/packets/packet-type-badge";
import { ExplainedBadge } from "../../components/ui/explained-badge";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { tooltipHoverDelay } from "../../components/ui/tooltip-delay";
import { nodeRegistryStore, type MeshNodeRecord } from "../../nodes/node-registry";
import { trafficTimeZone } from "../packets/packet-traffic-receptions";
import type { useNodeDetails } from "./node-details";
import { NodeHint } from "./node-hint";
import { nodeName, nodePrefix, nodeRole } from "./node-list";
import { DeviceUptime, packetCount, statusLabels } from "./observer-values";

type Details = ReturnType<typeof useNodeDetails>;
export type EvidenceLayout = {
    activity?: { times: number[]; regions: number[]; neighbors: number[] };
    receptions?: number[];
};
const timestamp = createTimestampFormatter(trafficTimeZone);
const date = new Intl.DateTimeFormat("en-GB", {
    timeZone: trafficTimeZone,
    day: "numeric",
    month: "short",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
});

function NodeTime({
    value,
    now,
    description,
    showDate = false,
}: {
    value: string | null;
    now: string;
    description: string;
    showDate?: boolean;
}) {
    const [hint, setHint] = useState<"closed" | "waiting" | "open">("closed");
    function cancelHover() {
        setHint((state) => (state === "waiting" ? "closed" : state));
    }
    useEffect(() => {
        if (hint !== "waiting") return;
        const timer = window.setTimeout(() => {
            setHint((state) => (state === "waiting" ? "open" : state));
        }, tooltipHoverDelay);
        function escape(event: KeyboardEvent) {
            if (event.key === "Escape") cancelHover();
        }
        window.addEventListener("keydown", escape, true);
        window.addEventListener("blur", cancelHover);
        return () => {
            window.clearTimeout(timer);
            window.removeEventListener("keydown", escape, true);
            window.removeEventListener("blur", cancelHover);
        };
    }, [hint]);
    if (!value) return <>Unknown</>;
    const instant = Date.parse(value);
    if (!Number.isFinite(instant)) return <>Unknown</>;
    const age = receptionAgeLabel(value, now);
    return (
        <ExplainedBadge
            className="node-time"
            aria-label={showDate ? undefined : `${description}: ${age}`}
            explanation={`${description}: ${timestamp.format(instant)}`}
            tooltip={{
                // Grouped SDK tooltips otherwise skip the delay on adjacent timestamps.
                delay: 0,
                open: hint === "open",
                onOpenChange(next, details) {
                    if (next && details.reason === "trigger-hover") {
                        details.cancel();
                        setHint("waiting");
                    } else {
                        setHint(next ? "open" : "closed");
                    }
                },
            }}
            onPointerLeave={cancelHover}
            onPointerCancel={cancelHover}
            onPointerDown={cancelHover}
            data-drawer-no-drag=""
        >
            <time dateTime={value}>
                <span>{age}</span>
                {showDate && <span>{date.format(instant)}</span>}
            </time>
        </ExplainedBadge>
    );
}

function EmptyPlaceholder() {
    return (
        <p className="node-empty-placeholder" aria-hidden="true">
            <span className="node-placeholder" />
        </p>
    );
}

function rowSizes(heights?: number[]) {
    return heights?.map((height) => `${height}px`).join(" ");
}

function CardPlaceholders({
    kind,
    heights,
}: {
    kind: "neighbor" | "reception";
    heights?: number[];
}) {
    const cards = Array.from({ length: heights?.length ?? 3 }, (_, index) => (
        <EvidenceCardSkeleton kind={kind} key={index} />
    ));
    if (!heights) return cards;
    if (!heights.length) return kind === "neighbor" ? <EmptyPlaceholder /> : null;
    return (
        <div className="node-card-placeholders" style={{ gridTemplateRows: rowSizes(heights) }}>
            {cards}
        </div>
    );
}

function Neighbors({
    neighbors,
    onSelect,
    layout,
}: {
    neighbors?: NonNullable<Details["activity"]>["neighbors"];
    onSelect?: (id: string) => void;
    layout?: number[];
}) {
    const nodes = useStore(nodeRegistryStore, (state) => state.nodesById);
    const top =
        neighbors && [...neighbors].sort((a, b) => b.observations - a.observations).slice(0, 3);
    return (
        <section>
            <div className="node-section-title">
                <h3>Neighbors</h3>
                <span>Direct observations</span>
            </div>
            {!top && <CardPlaceholders kind="neighbor" heights={layout} />}
            {top?.length === 0 && <p>No direct observations.</p>}
            {top?.map(({ id, observations, outgoing, incoming }) => {
                const node = nodes.get(id);
                return (
                    <NeighborCard
                        key={id}
                        name={node ? nodeName(node) : id}
                        prefix={node && nodePrefix(node)}
                        role={node && nodeRole(node)}
                        observations={observations}
                        outgoing={outgoing}
                        incoming={incoming}
                        {...(onSelect
                            ? { onSelect: () => onSelect(id) }
                            : { link: <Link to="/nodes/$nodeId" params={{ nodeId: id }} /> })}
                    />
                );
            })}
        </section>
    );
}

export function NodeActivity({
    details,
    showNeighbors,
    onSelect,
    now,
    layout,
}: {
    details: Details;
    showNeighbors: boolean;
    onSelect?: (id: string) => void;
    now: string;
    layout?: EvidenceLayout["activity"];
}) {
    const { activity, activityPending, activityError, retryActivity } = details;
    const loadingEmpty = activityPending && layout?.times.length === 0;
    const regions =
        activity &&
        [...activity.heardIn].sort(
            (a, b) => Date.parse(b.lastReceivedAt) - Date.parse(a.lastReceivedAt),
        );
    return (
        <>
            <section>
                <div className="node-section-title">
                    <h3>Activity</h3>
                </div>
                {activityError ? (
                    <div className="node-retry">
                        <span role="alert">Couldn’t load activity.</span>
                        <Button className="node-action" onClick={retryActivity}>
                            Retry
                        </Button>
                    </div>
                ) : activityPending ? (
                    <>
                        <span className="ks-visually-hidden" role="status">
                            Loading activity…
                        </span>
                        {loadingEmpty ? (
                            <EmptyPlaceholder />
                        ) : (
                            <dl
                                className="node-facts node-activity"
                                aria-hidden="true"
                                style={{ gridTemplateRows: rowSizes(layout?.times) }}
                            >
                                <dt>First seen</dt>
                                <dd>
                                    <span className="node-placeholder" />
                                </dd>
                                <dt>Last received</dt>
                                <dd>
                                    <span className="node-placeholder" />
                                </dd>
                                <dt>Last advert</dt>
                                <dd>
                                    <span className="node-placeholder" />
                                </dd>
                            </dl>
                        )}
                    </>
                ) : (
                    !activity && <p>No activity recorded.</p>
                )}
                {activity && (
                    <dl className="node-facts node-activity">
                        <dt>First seen</dt>
                        <dd>
                            <NodeTime
                                value={activity.firstSeenAt}
                                now={now}
                                description="First verified advert received"
                            />
                        </dd>
                        <dt>Last received</dt>
                        <dd>
                            <NodeTime
                                value={activity.lastReceivedAt}
                                now={now}
                                description="Last verified advert received"
                            />
                        </dd>
                        <dt>Last advert</dt>
                        <dd>
                            <NodeTime
                                value={activity.lastAdvertAt}
                                now={now}
                                description="Signed timestamp of last advert"
                            />
                        </dd>
                    </dl>
                )}
            </section>
            {(activity || (activityPending && !loadingEmpty)) && (
                <>
                    <section>
                        <div className="node-section-title">
                            <h3>Heard in</h3>
                            <span>Last received</span>
                        </div>
                        {activityPending ? (
                            layout?.regions.length === 0 ? (
                                <EmptyPlaceholder />
                            ) : (
                                (layout?.regions ?? [undefined]).map((height, index) => (
                                    <div
                                        className="node-region"
                                        aria-hidden="true"
                                        key={index}
                                        style={{ blockSize: height }}
                                    >
                                        <span className="node-placeholder" />
                                    </div>
                                ))
                            )
                        ) : regions?.length ? (
                            regions.map(({ regionCode, lastReceivedAt }) => (
                                <div className="node-region" key={regionCode}>
                                    <span>{regionCode}</span>
                                    <NodeTime
                                        value={lastReceivedAt}
                                        now={now}
                                        description={`Last received in ${regionCode}`}
                                    />
                                </div>
                            ))
                        ) : (
                            <p>No regions recorded.</p>
                        )}
                    </section>
                    {showNeighbors && (
                        <Neighbors
                            neighbors={activity?.neighbors}
                            onSelect={onSelect}
                            layout={layout?.neighbors}
                        />
                    )}
                </>
            )}
        </>
    );
}

function ObserverReception({
    reception,
    now,
    full,
}: {
    reception: Details["receptions"][number];
    now: string;
    full: boolean;
}) {
    const { id, arrivedAt, heardAt, regionCode, packetType } = reception;
    const arrival = timestamp.format(Date.parse(arrivedAt));
    const heard = heardAt && timestamp.format(Date.parse(heardAt));
    return (
        <div className="ks-evidence-card node-reception" data-reception-id={id}>
            <NodeHint text={`Received ${arrival}${heard ? ` · Heard ${heard}` : ""}`}>
                <Link className="node-reception-summary" to="/packets" search={{ reception: id }}>
                    <PacketTypeBadge code={packetType} passive fullLabel />{" "}
                    <span className="ks-badge ks-region-badge" data-tone="neutral">
                        {regionCode ?? "Unknown region"}
                    </span>{" "}
                    <time dateTime={arrivedAt}>{receptionAgeLabel(arrivedAt, now)}</time>
                </Link>
            </NodeHint>
            {full && (
                <div className="node-reception-times">
                    <span>
                        Received <time dateTime={arrivedAt}>{arrival}</time>
                    </span>
                    {heard && (
                        <span>
                            Heard <time dateTime={heardAt ?? undefined}>{heard}</time>
                        </span>
                    )}
                </div>
            )}
        </div>
    );
}

export function NodeReceptions({
    node,
    observerOnly,
    details,
    full,
    now,
    layout,
}: {
    node: MeshNodeRecord;
    observerOnly: boolean;
    details: Details;
    full: boolean;
    now: string;
    layout?: number[];
}) {
    const {
        receptions,
        receptionsPending,
        receptionsError,
        retryReceptions,
        hasMore,
        loadingMore,
        loadMore,
    } = details;
    return (
        <section className="node-receptions">
            <div className="node-section-title">
                <h3>{observerOnly ? "Recent packets received" : "Recent receptions"}</h3>
                {observerOnly ? (
                    details.observer?.id && (
                        <Link
                            to="/packets"
                            search={{
                                observerIds: [details.observer.id],
                                packetMode: "receptions",
                            }}
                        >
                            View in Packets
                        </Link>
                    )
                ) : (
                    <Link
                        to="/packets"
                        search={{ packetSearch: node.publicKey, packetTypes: ["ADVERT"] }}
                    >
                        View in Packets
                    </Link>
                )}
            </div>
            <div className="node-reception-list">
                {receptionsPending && !receptions.length && (
                    <CardPlaceholders kind="reception" heights={layout} />
                )}
                {receptions.map((reception) =>
                    observerOnly ? (
                        <ObserverReception
                            key={reception.id}
                            reception={reception}
                            now={now}
                            full={full}
                        />
                    ) : (
                        <AdvertReceptionCard
                            key={reception.id}
                            reception={reception}
                            timestamp={timestamp}
                            age={receptionAgeLabel(reception.arrivedAt, now)}
                            expanded={full}
                            link={<Link to="/packets" search={{ reception: reception.id }} />}
                        />
                    ),
                )}
            </div>
            {receptionsError ? (
                <div className="node-retry">
                    <span role="alert">
                        Couldn’t load {receptions.length ? "more " : ""}receptions.
                    </span>
                    <Button className="node-action" onClick={retryReceptions}>
                        Retry
                    </Button>
                </div>
            ) : receptionsPending && !receptions.length ? (
                <>
                    <p className="ks-visually-hidden" role="status">
                        Loading receptions…
                    </p>
                    {layout &&
                        (layout.length ? (
                            <div className="node-receptions-end" aria-hidden="true" />
                        ) : (
                            <EmptyPlaceholder />
                        ))}
                </>
            ) : !receptions.length ? (
                <p>{observerOnly ? "No packets received." : "No advert receptions recorded."}</p>
            ) : hasMore || loadingMore ? (
                <Button
                    className="node-action node-load-more"
                    disabled={loadingMore}
                    onClick={loadMore}
                >
                    {loadingMore ? "Loading…" : "Load more"}
                </Button>
            ) : (
                <p className="node-receptions-end" role="status">
                    All receptions shown.
                </p>
            )}
        </section>
    );
}

export function NodeObserverInfo({
    details,
    observerOnly,
    full,
    now,
}: {
    details: Details;
    observerOnly: boolean;
    full: boolean;
    now: string;
}) {
    const { observer, activityPending, activityError, retryActivity } = details;
    const placeholder = activityPending && <span className="node-placeholder" />;
    const stats = observer?.packetStats;
    return (
        <section className="node-observer-info">
            <div className="node-section-title">
                <h3>Observer info</h3>
            </div>
            {activityError && (
                <div className="node-retry">
                    <span role="alert">Couldn’t load observer info.</span>
                    <Button
                        className="node-action"
                        aria-label="Retry observer info"
                        onClick={retryActivity}
                    >
                        Retry
                    </Button>
                </div>
            )}
            {activityPending && (
                <span className="ks-visually-hidden" role="status">
                    Loading observer info…
                </span>
            )}
            {(!activityError || observer) && (
                <dl className="node-facts" aria-hidden={activityPending}>
                    {observerOnly && (
                        <>
                            <dt>Status</dt>
                            <dd>{placeholder || statusLabels[observer?.status ?? "UNKNOWN"]}</dd>
                            <dt>Last status</dt>
                            <dd>
                                {placeholder || (
                                    <NodeTime
                                        value={observer?.lastStatusAt ?? null}
                                        showDate
                                        now={now}
                                        description="Last observer status"
                                    />
                                )}
                            </dd>
                            <dt>Packets/hour</dt>
                            <dd>{placeholder || packetCount(stats?.packetsLastHour)}</dd>
                            <dt>Total packets</dt>
                            <dd>{placeholder || packetCount(stats?.totalPackets)}</dd>
                            <dt>Last packet</dt>
                            <dd>
                                {placeholder || (
                                    <NodeTime
                                        value={stats?.lastPacketAt ?? null}
                                        showDate
                                        now={now}
                                        description="Last packet received"
                                    />
                                )}
                            </dd>
                        </>
                    )}
                    <dt>{full ? "Device uptime" : "Uptime"}</dt>
                    <dd>
                        {placeholder || <DeviceUptime seconds={observer?.deviceUptimeSeconds} />}
                    </dd>
                    {full && (
                        <>
                            <dt>Connection duration</dt>
                            <dd>
                                {placeholder ||
                                    (observer?.uptimeSeconds == null
                                        ? "—"
                                        : `${packetCount(observer.uptimeSeconds)} s`)}
                            </dd>
                        </>
                    )}
                    <dt>Firmware version</dt>
                    <dd>{placeholder || observer?.firmwareVersion?.trim() || "Unknown"}</dd>
                    <dt>Hardware model</dt>
                    <dd>{placeholder || observer?.hardwareModel?.trim() || "Unknown"}</dd>
                    <dt>Client</dt>
                    <dd>{placeholder || observer?.clientVersion?.trim() || "Unknown"}</dd>
                </dl>
            )}
            {full && observer && (
                <p>
                    Device uptime is time since boot at the last report. Connection duration covers
                    consecutive online reports.
                </p>
            )}
        </section>
    );
}
