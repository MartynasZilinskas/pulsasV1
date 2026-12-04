import { Button } from "@ui-sdk/react/button";
import { Component, useId, useMemo, useRef, type ReactNode, type RefObject } from "react";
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

type CardListScrollProps = {
    scroller: RefObject<HTMLDivElement | null>;
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    resetKey: string;
    preserveScroll: boolean;
    children: ReactNode;
};

type CardSnapshot = {
    anchor: { row: HTMLElement; top: number } | null;
    focused: HTMLElement | null;
};

class CardListScroll extends Component<CardListScrollProps, object, CardSnapshot | null> {
    getSnapshotBeforeUpdate(previous: CardListScrollProps) {
        const { rows, resetKey, preserveScroll, scroller } = this.props;
        const root = scroller.current;
        if (!root || previous.rows === rows) return null;

        const focused = root.querySelector<HTMLElement>("[data-reception-id]:focus");
        const frame = root.getBoundingClientRect();
        if (
            !preserveScroll ||
            previous.resetKey !== resetKey ||
            (!root.scrollTop && (!focused || focused.getBoundingClientRect().top >= frame.bottom))
        )
            return { anchor: null, focused };

        const retained = new Set(rows.filter((row) => !("status" in row)).map((row) => row.id));
        let fallback: { row: HTMLElement; top: number } | null = null;
        for (const row of root.querySelectorAll<HTMLElement>("[data-reception-id]")) {
            if (!retained.has(row.dataset.receptionId!)) continue;
            const rect = row.getBoundingClientRect();
            const anchor = { row, top: rect.top - frame.top };
            if (rect.bottom > frame.top) return { anchor, focused };
            fallback = anchor;
        }
        return { anchor: fallback, focused };
    }

    componentDidUpdate(
        previous: CardListScrollProps,
        _state: object,
        snapshot: CardSnapshot | null,
    ) {
        const root = this.props.scroller.current;
        if (!root) return;
        const anchor = snapshot?.anchor;
        if (previous.resetKey !== this.props.resetKey) root.scrollTop = 0;
        else if (anchor) {
            root.scrollTop +=
                anchor.row.getBoundingClientRect().top -
                root.getBoundingClientRect().top -
                anchor.top;
        }
        const focused = snapshot?.focused;
        if (focused && root.ownerDocument.activeElement === root.ownerDocument.body) {
            (root.contains(focused) ? focused : root).focus({ preventScroll: true });
        }
    }

    render() {
        return this.props.children;
    }
}

export function PacketReceptionCards({
    rows,
    referenceTime,
    timeZone,
    timeZoneLabel,
    resetKey,
    historyReady = true,
    hasMore,
    isLoadingMore,
    isLoading = false,
    error,
    retry,
    loadMore,
    selectedId,
    onActivate,
    heading,
    statusLabels,
    preserveScroll = false,
}: {
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    referenceTime: string;
    timeZone: string;
    timeZoneLabel: string;
    resetKey: string;
    historyReady?: boolean;
    hasMore: boolean;
    isLoadingMore: boolean;
    isLoading?: boolean;
    error?: string;
    retry?: () => void;
    loadMore: () => void;
    selectedId?: string;
    onActivate: (row: PacketTableRow) => void;
    heading: string;
    statusLabels?: Partial<Record<PacketTableStatusRow["status"], string>>;
    preserveScroll?: boolean;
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

    const cards = (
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
                    !isLoading &&
                    !isLoadingMore &&
                    !error &&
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
                                    label={statusLabels?.[row.status]}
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
            {historyReady &&
                !hasMore &&
                !isLoading &&
                !error &&
                !rows.some((row) => !("status" in row)) && (
                    <p className="packet-reception-cards-message" role="status">
                        No receptions match the current filters.
                    </p>
                )}
            {((historyReady && rows.length > 0) || hasMore || isLoading || error) && (
                <div className="packet-reception-cards-tail">
                    {error ? (
                        <>
                            <span role="alert">{error}</span>
                            {retry && (
                                <Button
                                    ref={loadAction}
                                    className="packet-reception-table-action"
                                    onClick={retry}
                                >
                                    Retry
                                </Button>
                            )}
                        </>
                    ) : isLoading ? (
                        <span role="status">Loading receptions…</span>
                    ) : (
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
                    )}
                    <span className="ks-visually-hidden" role="status">
                        {isLoadingMore && "Loading older receptions…"}
                    </span>
                </div>
            )}
        </div>
    );
    return (
        <CardListScroll
            scroller={scroller}
            rows={rows}
            resetKey={resetKey}
            preserveScroll={preserveScroll}
        >
            {cards}
        </CardListScroll>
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
                    <RouteBadge
                        route={row.route}
                        scope={row.scope}
                        unresolvedScopeCode={row.unresolvedScopeCode}
                        passive
                    />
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
