import { Button } from "@ui-sdk/react/button";
import {
    Component,
    useCallback,
    useId,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    type ReactNode,
    type RefObject,
} from "react";
import { createTimestampFormatter } from "../ui/timestamp-format";
import { GroupCardContent } from "./packet-group-row";
import { PacketSummaryContent } from "./packet-summary";
import {
    PacketFeedStatusContent,
    PacketJumpToStart,
    ReceptionAge,
    packetFeedStatus,
    type PacketTableRow,
    type PacketTableStatusRow,
} from "./packet-table";
import { PacketTypeBadge } from "./packet-type-badge";
import { restorePrependScroll } from "./restore-prepend-scroll";
import { RouteBadge } from "./route-badge";
import "./packet-reception-cards.css";

const loadAhead = 160;

type CardListScrollProps = {
    scroller: RefObject<HTMLDivElement | null>;
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    resetKey: string;
    preserveScroll: boolean;
    preserveTop: boolean;
    prependSpacer: RefObject<HTMLDivElement | null>;
    children: ReactNode;
};

type CardSnapshot = {
    anchor: { row: HTMLElement; top: number } | null;
    focused: HTMLElement | null;
};

class CardListScroll extends Component<CardListScrollProps, object, CardSnapshot | null> {
    getSnapshotBeforeUpdate(previous: CardListScrollProps) {
        const { rows, resetKey, preserveScroll, preserveTop, scroller } = this.props;
        const root = scroller.current;
        if (!root || previous.rows === rows) return null;

        const focused = root.querySelector<HTMLElement>("[data-reception-id]:focus");
        const frame = root.getBoundingClientRect();
        if (
            !preserveScroll ||
            previous.resetKey !== resetKey ||
            (!preserveTop &&
                !root.scrollTop &&
                (!focused || focused.getBoundingClientRect().top >= frame.bottom))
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
        const spacer = this.props.prependSpacer.current;
        if (previous.resetKey !== this.props.resetKey) {
            if (spacer) spacer.style.blockSize = "0px";
            root.scrollTop = 0;
        } else if (anchor) {
            restorePrependScroll(
                root,
                root.scrollTop +
                    anchor.row.getBoundingClientRect().top -
                    root.getBoundingClientRect().top -
                    anchor.top,
                spacer,
            );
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
    groups = false,
    onProtectedRows,
    onJumpToStart,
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
    loadNewer,
    isLoadingNewer = false,
    preserveTop = false,
    selectedId,
    onActivate,
    heading,
    statusLabels,
    preserveScroll = false,
}: {
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    groups?: boolean;
    onProtectedRows?: (ids: ReadonlySet<string>) => void;
    onJumpToStart?: () => void;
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
    loadMore: (() => void) | undefined;
    loadNewer?: () => void;
    isLoadingNewer?: boolean;
    preserveTop?: boolean;
    selectedId?: string;
    onActivate: (row: PacketTableRow) => void;
    heading: string;
    statusLabels?: Partial<Record<PacketTableStatusRow["status"], string>>;
    preserveScroll?: boolean;
}) {
    const scroller = useRef<HTMLDivElement>(null);
    const list = useRef<HTMLUListElement>(null);
    const unit = groups ? "groups" : "receptions";
    const loadAction = useRef<HTMLButtonElement>(null);
    const prependSpacer = useRef<HTMLDivElement>(null);
    const touchStart = useRef<number | null>(null);
    const previousScrollTop = useRef(0);
    const [scrolled, setScrolled] = useState(false);
    const deferredScroll = useRef(false);
    const canPage = hasMore && !isLoading && !isLoadingMore && !isLoadingNewer && !error;
    const checkForOlder = useCallback(
        (root: HTMLDivElement) => {
            if (!canPage || loadAction.current === root.ownerDocument.activeElement) return;
            if (root.scrollHeight - root.scrollTop - root.clientHeight > loadAhead) return;
            if (loadMore) loadMore();
            else deferredScroll.current = true;
        },
        [canPage, loadMore],
    );
    useLayoutEffect(() => {
        deferredScroll.current = false;
    }, [resetKey]);
    useLayoutEffect(() => {
        if (!deferredScroll.current || !loadMore || !scroller.current) return;
        deferredScroll.current = false;
        checkForOlder(scroller.current);
    }, [checkForOlder, loadMore]);
    const reportProtectedRows = useCallback(() => {
        const root = scroller.current;
        if (!onProtectedRows || !root) return;
        const ids = new Set<string>();
        const focused =
            root.ownerDocument.activeElement?.closest<HTMLElement>("[data-reception-id]");
        if (focused && root.contains(focused)) ids.add(focused.dataset.receptionId!);
        const cards = list.current?.children;
        if (cards && root.clientHeight) {
            const frame = root.getBoundingClientRect();
            // Cards have variable heights. Find the first nearby card without scanning history.
            let first = 0;
            let end = cards.length;
            while (first < end) {
                const mid = Math.floor((first + end) / 2);
                if (cards[mid].getBoundingClientRect().bottom < frame.top - loadAhead)
                    first = mid + 1;
                else end = mid;
            }
            for (let index = first; index < cards.length; index++) {
                const item = cards[index];
                if (item.getBoundingClientRect().top > frame.bottom + loadAhead) break;
                const card = item.querySelector<HTMLElement>("[data-reception-id]");
                if (card) ids.add(card.dataset.receptionId!);
            }
        }
        onProtectedRows(ids);
    }, [onProtectedRows]);
    useLayoutEffect(() => {
        // CardListScroll restores the offset before this layout effect runs.
        previousScrollTop.current = scroller.current?.scrollTop ?? 0;
        setScrolled(previousScrollTop.current > 0);
        reportProtectedRows();
    }, [rows, resetKey, reportProtectedRows]);
    const hasRows = rows.length > 0;
    useLayoutEffect(() => {
        const root = scroller.current;
        if (!onProtectedRows || !root) return;
        const resize = new ResizeObserver(reportProtectedRows);
        resize.observe(root);
        if (list.current) resize.observe(list.current);
        return () => {
            resize.disconnect();
            onProtectedRows(new Set());
        };
    }, [hasRows, onProtectedRows, reportProtectedRows]);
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
            aria-label={groups ? "Group list scroll area" : "Reception list scroll area"}
            onFocusCapture={reportProtectedRows}
            onBlurCapture={reportProtectedRows}
            onWheel={(event) => {
                if (!event.ctrlKey && event.deltaY < 0 && event.currentTarget.scrollTop <= 0)
                    loadNewer?.();
            }}
            onTouchStart={(event) => {
                touchStart.current = event.touches.length === 1 ? event.touches[0]!.clientY : null;
            }}
            onTouchMove={(event) => {
                if (event.touches.length !== 1 || touchStart.current === null) return;
                if (
                    event.currentTarget.scrollTop <= 0 &&
                    event.touches[0]!.clientY - touchStart.current > 12
                ) {
                    touchStart.current = null;
                    loadNewer?.();
                }
            }}
            onKeyDown={(event) => {
                if (
                    !loadNewer ||
                    event.defaultPrevented ||
                    event.altKey ||
                    event.ctrlKey ||
                    event.metaKey ||
                    event.shiftKey ||
                    event.currentTarget.scrollTop !== 0 ||
                    !["ArrowUp", "PageUp", "Home"].includes(event.key)
                )
                    return;
                event.preventDefault();
                loadNewer();
            }}
            onScroll={(event) => {
                reportProtectedRows();
                const root = event.currentTarget;
                const top = root.scrollTop;
                const movedUp = top < previousScrollTop.current;
                previousScrollTop.current = top;
                setScrolled(top > 0);
                deferredScroll.current = false;
                if (movedUp && top <= loadAhead && loadNewer) {
                    loadNewer();
                    return;
                }
                checkForOlder(root);
            }}
        >
            {(scrolled || onJumpToStart) && (
                <PacketJumpToStart
                    scroller={scroller}
                    onJump={() => {
                        previousScrollTop.current = 0;
                        deferredScroll.current = false;
                        setScrolled(false);
                        onJumpToStart?.();
                    }}
                />
            )}
            {hasRows && (
                <ul
                    ref={list}
                    className="packet-reception-cards"
                    role="list"
                    aria-labelledby={heading}
                >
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
                                    groups={groups}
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
            <span className="ks-visually-hidden" role="status">
                {isLoadingNewer && `Loading newer ${unit}…`}
            </span>
            {historyReady &&
                !hasMore &&
                !isLoading &&
                !error &&
                !rows.some((row) => !("status" in row)) && (
                    <p className="packet-reception-cards-message" role="status">
                        No {unit} match the current filters.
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
                        <span role="status">Loading {unit}…</span>
                    ) : (
                        <Button
                            ref={loadAction}
                            className="packet-reception-table-action"
                            aria-label={hasMore ? `Load older ${unit}` : undefined}
                            disabled={!canPage || !loadMore}
                            focusableWhenDisabled
                            onClick={loadMore}
                        >
                            {isLoadingMore
                                ? `Loading older ${unit}…`
                                : hasMore
                                  ? `Load older ${unit}`
                                  : "End of available history."}
                        </Button>
                    )}
                    <span className="ks-visually-hidden" role="status">
                        {isLoadingMore && `Loading older ${unit}…`}
                    </span>
                </div>
            )}
            {preserveTop && <div ref={prependSpacer} aria-hidden="true" />}
        </div>
    );
    return (
        <CardListScroll
            scroller={scroller}
            rows={rows}
            resetKey={resetKey}
            preserveScroll={preserveScroll}
            preserveTop={preserveTop}
            prependSpacer={prependSpacer}
        >
            {cards}
        </CardListScroll>
    );
}

function ReceptionCard({
    row,
    groups,
    referenceTime,
    arrivalLabel,
    selected,
    onActivate,
}: {
    row: PacketTableRow;
    groups: boolean;
    referenceTime: string;
    arrivalLabel: string;
    selected: boolean;
    onActivate: (row: PacketTableRow) => void;
}) {
    const type = useId();
    const summary = useId();
    const transport = useId();
    const age = (
        <ReceptionAge
            arrivedAt={row.arrivedAt}
            referenceTime={referenceTime}
            arrivalLabel={arrivalLabel}
        />
    );
    return (
        <Button
            className="packet-reception-card"
            data-group-card={groups ? "" : undefined}
            data-reception-id={row.id}
            data-activatable=""
            aria-current={selected || undefined}
            aria-haspopup="dialog"
            aria-label={
                groups
                    ? undefined
                    : `View reception details for ${row.code}, ${row.region}, ${arrivalLabel}`
            }
            aria-describedby={
                groups
                    ? undefined
                    : row.summary
                      ? `${type} ${summary} ${transport}`
                      : `${type} ${transport}`
            }
            onClick={(event) => {
                // Mobile Safari does not focus buttons on tap, but the Drawer needs the opener.
                event.currentTarget.focus({ preventScroll: true });
                onActivate(row);
            }}
        >
            {groups ? (
                <GroupCardContent row={row} age={age} />
            ) : (
                <>
                    <span className="packet-reception-card-top">
                        <code className="packet-reception-code" title={row.code}>
                            {row.code}
                        </code>
                        <span id={type}>
                            <PacketTypeBadge code={row.packetType} passive />
                        </span>
                        {age}
                    </span>
                    <span className="packet-reception-card-summary" id={summary}>
                        <PacketSummaryContent summary={row.summary} />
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
                </>
            )}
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
