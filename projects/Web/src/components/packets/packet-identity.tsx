import { Tooltip, TooltipContent, TooltipTrigger } from "@ui-sdk/react/tooltip";
import type { ReactNode } from "react";
import { routes, sortableInstant } from "../../receptions/packet-data";
import type { PacketGroup } from "../../receptions/packet-groups";
import type { ReceptionPreview } from "../../routes/packets/packet-overview";
import { trafficTimeZone } from "../../routes/packets/packet-traffic-receptions";
import { ExplainedBadge } from "../ui/explained-badge";
import { LucideGlyph } from "../ui/lucide-glyph";
import { PanelSection } from "../ui/panel";
import { createTimestampFormatter } from "../ui/timestamp-format";
import { tooltipHoverDelay } from "../ui/tooltip-delay";
import { GroupCode } from "./packet-group-row";
import { receptionAgeLabel, type PacketTableRow } from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { RouteBadge, routeLabel } from "./route-badge";
import "./packet-identity.css";

const timestamp = createTimestampFormatter(trafficTimeZone);
const clock = new Intl.DateTimeFormat("en-GB", { timeZone: trafficTimeZone, timeStyle: "medium" });

export function PacketIdentity({
    row,
    group,
    heardAt,
    pendingValue,
    now,
    inspector,
    children,
}: {
    row: PacketTableRow | ReceptionPreview;
    group?: PacketGroup;
    heardAt?: string | null;
    pendingValue?: ReactNode;
    now?: string;
    inspector: boolean;
    children?: ReactNode;
}) {
    const packet = "summary" in row ? row : undefined;
    const showHeard = inspector || !!heardAt;
    const first = group?.firstArrivedAt ?? row.arrivedAt;
    const firstLabel = group ? "First heard" : "Server arrival";
    const secondLabel = group ? "Last heard" : "Heard by observer";
    const content = (
        <>
            <div className="packet-identity-line">
                <h4>
                    {group ? (
                        <GroupCode group={group} />
                    ) : (
                        <code className="packet-reception-code" title={row.code}>
                            {row.code}
                        </code>
                    )}
                </h4>
                {packet && (
                    <PacketTypeBadge
                        code={packet.packetType}
                        passive={!packet.packetType || (!!group && !inspector)}
                        fullLabel
                    />
                )}
            </div>
            {packet && (group || !packet.scopeUnavailable) && (
                <PacketRouting row={packet} routeTypes={group?.routeTypes} inspector={inspector} />
            )}
            <dl
                className="group-arrivals"
                aria-label={group ? "Server arrivals" : undefined}
                data-heard={showHeard ? "" : undefined}
            >
                <dt>{firstLabel}</dt>
                <dd>
                    <ArrivalHint value={first} now={now} label={firstLabel} />
                </dd>
                {(group || showHeard) && (
                    <>
                        <dt>{secondLabel}</dt>
                        <dd>
                            {pendingValue ?? (
                                <ArrivalHint
                                    value={group ? group.lastArrivedAt : (heardAt ?? null)}
                                    first={group?.firstArrivedAt}
                                    alwaysOffset={!!group}
                                    now={now}
                                    label={secondLabel}
                                />
                            )}
                        </dd>
                    </>
                )}
                {children}
            </dl>
        </>
    );
    if (inspector)
        return (
            <PanelSection
                className="packet-identity"
                aria-label={group ? undefined : "Exact packet"}
            >
                {content}
            </PanelSection>
        );
    if (group) return content;
    return (
        <section className="reception-packet-section" aria-label="Exact packet">
            {content}
        </section>
    );
}

function PacketRouting({
    row,
    routeTypes,
    inspector,
}: {
    row: PacketTableRow;
    routeTypes?: PacketGroup["routeTypes"];
    inspector: boolean;
}) {
    const mixed = routeTypes !== undefined && routeTypes.length > 1;
    const route = routeTypes
        ? routeTypes.length
            ? routes[routeTypes[0]]
            : "unavailable"
        : row.route;
    return (
        <dl className="packet-facts-grid group-routing">
            <dt>Transport</dt>
            <dd className="group-transports">
                {mixed ? (
                    <ExplainedBadge
                        className="group-hint"
                        explanation={routeTypes
                            .map((route) => routeLabel(routes[route]))
                            .join(", ")}
                    >
                        Mixed
                    </ExplainedBadge>
                ) : (
                    <RouteBadge
                        route={route}
                        passive={!!routeTypes && !inspector}
                        responsiveTransport
                    />
                )}
            </dd>
            <dt>{mixed ? "Packet scope" : "Scope"}</dt>
            <dd>
                <GroupScope row={row} mixed={mixed} />
            </dd>
        </dl>
    );
}

function GroupScope({ row, mixed }: { row: PacketTableRow; mixed: boolean }) {
    const scope = row.scope ?? row.unresolvedScopeCode;
    const unresolved = !row.scope && !!row.unresolvedScopeCode;
    const value = scope ?? (row.scopeUnavailable ? "Unavailable" : "No scope");
    const explanation = `${mixed ? "Representative packet only · " : ""}${unresolved ? "Unresolved scope" : "Scope"}: ${value}`;
    return (
        <ExplainedBadge
            className="group-hint group-scope"
            aria-label={explanation}
            explanation={explanation}
            data-tone={unresolved ? "amber" : scope ? "green" : undefined}
        >
            {unresolved && <LucideGlyph name="circle-question-mark" />}
            {scope ? <code>{scope}</code> : <span>{value}</span>}
        </ExplainedBadge>
    );
}

export function Arrival({ value, now }: { value: string; now?: string }) {
    const instant = Date.parse(value);
    const label = timestamp.format(instant);
    const age = now ? receptionAgeLabel(value, now) : undefined;
    return (
        <time dateTime={value} title={label} aria-label={age ? `${age} · ${label}` : label}>
            {age ?? clock.format(instant)}
        </time>
    );
}

export function ArrivalHint({
    value,
    label,
    first = value,
    now,
    alwaysOffset = false,
}: {
    value: string | null;
    label: string;
    first?: string | null;
    now?: string;
    alwaysOffset?: boolean;
}) {
    if (!value) return <>Unknown</>;
    const instant = Date.parse(value);
    if (!Number.isFinite(instant)) return <>Unknown</>;
    const elapsed = first ? elapsedMilliseconds(first, value) : null;
    const offset = elapsed !== null && (alwaysOffset || elapsed > 0);
    let text = now === undefined ? clock.format(instant) : "Unknown";
    if (offset) text = elapsedTime(elapsed);
    else if (elapsed === 0 && now && Number.isFinite(Date.parse(now)))
        text = receptionAgeLabel(value, now);
    return (
        <Tooltip type="description" delay={tooltipHoverDelay} toggleable>
            <TooltipTrigger
                className="ks-explained-badge group-hint"
                aria-label={`${label}: ${text}${offset ? " since the group was first heard" : ""}`}
            >
                <time dateTime={value}>{text}</time>
            </TooltipTrigger>
            <TooltipContent
                className="group-arrival-tooltip"
                side="start"
                sideOffset={6}
                collisionPadding={8}
            >
                {timestamp.format(instant)}
            </TooltipContent>
        </Tooltip>
    );
}

function elapsedMilliseconds(first: string, value: string) {
    if (first === value) return 0;
    // Date.parse drops the final six fractional digits of GraphQL instants.
    const nanos = (instant: string) => Number(sortableInstant(instant).slice(-7, -1));
    const ms = Date.parse(value) - Date.parse(first) + (nanos(value) - nanos(first)) / 1_000_000;
    return Number.isFinite(ms) && ms >= 0 ? ms : null;
}

function elapsedTime(elapsed: number) {
    if (elapsed === 0) return "+0ms";
    if (elapsed < 1) return "+<1ms";
    const ms = Math.floor(elapsed);
    if (ms < 1000) return `+${ms}ms`;
    const days = Math.floor(ms / 86400000);
    const hours = Math.floor(ms / 3600000) % 24;
    const minutes = Math.floor(ms / 60000) % 60;
    const seconds = (ms % 60000) / 1000;
    return (
        "+" +
        [
            days && `${days}d`,
            hours && `${hours}h`,
            minutes && `${minutes}m`,
            seconds && `${seconds}s`,
        ]
            .filter(Boolean)
            .join(" ")
    );
}
