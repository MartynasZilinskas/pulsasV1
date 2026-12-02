import { Button } from "@ui-sdk/react/button";
import { useId, useLayoutEffect, useMemo, useRef } from "react";
import { createTimestampFormatter } from "../ui/timestamp-format";
import {
    PacketFeedStatusContent,
    packetFeedStatus,
    receptionAgeLabel,
    type PacketTableRow,
    type PacketTableStatusRow,
} from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { RouteBadge } from "./route-badge";
import "./packet-reception-cards.css";

export function PacketReceptionCards({
    rows,
    referenceTime,
    timeZone,
    timeZoneLabel,
    resetKey,
    hasMore,
    isLoadingMore,
    loadMore,
    selectedId,
    onActivate,
    heading,
    statusLabels,
}: {
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    referenceTime: string;
    timeZone: string;
    timeZoneLabel: string;
    resetKey: string;
    hasMore: boolean;
    isLoadingMore: boolean;
    loadMore: () => void;
    selectedId?: string;
    onActivate: (row: PacketTableRow) => void;
    heading: string;
    statusLabels: Record<PacketTableStatusRow["status"], string>;
}) {
    const scroller = useRef<HTMLDivElement>(null);
    const loadAction = useRef<HTMLButtonElement>(null);
    const timestamp = useMemo(() => createTimestampFormatter(timeZone), [timeZone]);
    const clock = useMemo(
        () =>
            new Intl.DateTimeFormat(undefined, {
                timeZone,
                hour: "2-digit",
                minute: "2-digit",
                second: "2-digit",
                hourCycle: "h23",
            }),
        [timeZone],
    );

    useLayoutEffect(() => {
        if (scroller.current) scroller.current.scrollTop = 0;
    }, [resetKey]);

    return (
        <div
            className="packet-reception-cards-scroll"
            data-packet-cards-scroll
            ref={scroller}
            tabIndex={0}
            role="region"
            aria-label="Reception list scroll area"
            onScroll={(event) => {
                const root = event.currentTarget;
                const remaining = root.scrollHeight - root.scrollTop - root.clientHeight;
                if (
                    hasMore &&
                    !isLoadingMore &&
                    loadAction.current !== root.ownerDocument.activeElement &&
                    remaining <= 160
                )
                    loadMore();
            }}
        >
            {rows.length > 0 && (
                <ul className="packet-reception-cards" role="list" aria-labelledby={heading}>
                    {rows.map((row) =>
                        "status" in row ? (
                            <li
                                key={`status:${row.id}`}
                                className="packet-reception-card-status"
                                data-feed-status={row.status}
                                data-tone={packetFeedStatus[row.status].tone}
                            >
                                <PacketFeedStatusContent
                                    row={row}
                                    clock={clock}
                                    timestamp={timestamp}
                                    timeZoneLabel={timeZoneLabel}
                                    label={statusLabels[row.status]}
                                />
                            </li>
                        ) : (
                            <li key={`packet:${row.id}`}>
                                <ReceptionCard
                                    row={row}
                                    referenceTime={referenceTime}
                                    arrivalLabel={`${timestamp.format(Date.parse(row.arrivedAt))} (${timeZoneLabel})`}
                                    selected={row.id === selectedId}
                                    onActivate={onActivate}
                                />
                            </li>
                        ),
                    )}
                </ul>
            )}
            {!rows.length && !hasMore && (
                <p className="packet-reception-cards-message" role="status">
                    No receptions match the current filters.
                </p>
            )}
            {(rows.length > 0 || hasMore) && (
                <div className="packet-reception-cards-tail">
                    <Button
                        ref={loadAction}
                        className="packet-reception-table-action"
                        aria-label={hasMore ? "Load older receptions" : undefined}
                        disabled={isLoadingMore || !hasMore}
                        focusableWhenDisabled
                        onClick={loadMore}
                    >
                        {isLoadingMore
                            ? "Loading older receptions…"
                            : hasMore
                              ? "Load older receptions"
                              : "End of available history."}
                    </Button>
                    <span className="ks-visually-hidden" role="status">
                        {isLoadingMore && "Loading older receptions…"}
                    </span>
                </div>
            )}
        </div>
    );
}

function ReceptionCard({
    row,
    referenceTime,
    arrivalLabel,
    selected,
    onActivate,
}: {
    row: PacketTableRow;
    referenceTime: string;
    arrivalLabel: string;
    selected: boolean;
    onActivate: (row: PacketTableRow) => void;
}) {
    const type = useId();
    const summary = useId();
    const transport = useId();
    return (
        <Button
            className="packet-reception-card"
            data-reception-id={row.id}
            data-activatable=""
            aria-current={selected || undefined}
            aria-haspopup="dialog"
            aria-label={`View reception details for ${row.code}, ${row.region}, ${arrivalLabel}`}
            aria-describedby={`${type} ${summary} ${transport}`}
            onClick={(event) => {
                // Mobile Safari does not focus buttons on tap, but the Drawer needs the opener.
                event.currentTarget.focus({ preventScroll: true });
                onActivate(row);
            }}
        >
            <span className="packet-reception-card-top">
                <code className="packet-reception-code">{row.code}</code>
                <span id={type}>
                    <PacketTypeBadge code={row.packetType} passive />
                </span>
                <time dateTime={row.arrivedAt} className="packet-reception-age" aria-hidden="true">
                    {receptionAgeLabel(row.arrivedAt, referenceTime)}
                </time>
            </span>
            <span className="packet-reception-card-summary" id={summary}>
                {row.summary}
            </span>
            <span className="packet-reception-card-metadata">
                <span id={transport}>
                    <span className="ks-visually-hidden">Transport: </span>
                    <RouteBadge route={row.route} scope={row.scope} passive />
                </span>
                <span aria-hidden="true">{row.region}</span>
            </span>
            <svg
                className="packet-reception-card-chevron"
                aria-hidden="true"
                focusable="false"
                viewBox="0 0 16 16"
                fill="none"
                stroke="currentColor"
                strokeWidth="1.5"
            >
                <path d="m6 4 4 4-4 4" />
            </svg>
        </Button>
    );
}
