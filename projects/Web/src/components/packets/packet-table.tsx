import { Button } from "@ui-sdk/react/button";
import {
    Component,
    memo,
    useCallback,
    useEffect,
    useId,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    type KeyboardEvent,
    type MouseEvent,
    type ReactNode,
    type RefObject,
} from "react";
import { flushSync } from "react-dom";
import type { PacketGroup } from "../../receptions/packet-groups";
import {
    GroupCells,
    GroupColumnHeading,
    groupColumns,
    stackedGroupColumns,
} from "./packet-group-row";
import { LucideGlyph, type LucideGlyphName } from "../ui/lucide-glyph";
import { createTimestampFormatter } from "../ui/timestamp-format";
import { useRowWindow } from "../ui/use-row-window";
import { PacketSummaryContent, packetSummaryText, type PacketSummary } from "./packet-summary";
import { PacketTypeBadge, type PacketTypeCode } from "./packet-type-badge";
import { restorePrependScroll } from "./restore-prepend-scroll";
import { RouteBadge, type RouteKind } from "./route-badge";
import "./packet-table.css";

export type PacketTableRow = {
    id: string;
    group?: PacketGroup;
    sharedPayloadId?: string | null;
    observerId?: string | null;
    code: string;
    packetType?: PacketTypeCode;
    route: RouteKind;
    scope?: string;
    unresolvedScopeCode?: string;
    scopeUnavailable?: boolean;
    summary: PacketSummary;
    region: string;
    arrivedAt: string;
};

export type PacketTableStatusRow = {
    id: string;
    status: "live" | "resumed" | "lost-connection" | "paused" | "history-gap";
    occurredAt?: string;
};

export const packetFeedStatus = {
    live: { label: "Live packets", icon: "radio", tone: "green" },
    resumed: { label: "Live resumed", icon: "check", tone: "green" },
    "lost-connection": { label: "Lost connection", icon: "circle-dashed", tone: "amber" },
    paused: { label: "Live paused", icon: "circle-dashed", tone: "amber" },
    "history-gap": {
        label: "Earlier live receptions not retained",
        icon: "circle-dashed",
        tone: "amber",
    },
} satisfies Record<
    PacketTableStatusRow["status"],
    { label: string; icon: LucideGlyphName; tone: string }
>;

const columns = ["Code", "Type", "Transport", "Summary", "Region", "Age"];
const compactColumns = ["Age", "Type", "Summary"];
const fittedColumns = [
    ["--transport-content", ".ks-route-badge"],
    ["--paths-content", ".packet-group-paths"],
];
export const rowHeight = 40;
const overscan = 6;
const loadAhead = 16 * rowHeight;
const clickSlop = 6;
const relative = new Intl.RelativeTimeFormat(undefined, { style: "narrow", numeric: "auto" });

function isStatusRow(row: PacketTableRow | PacketTableStatusRow): row is PacketTableStatusRow {
    return "status" in row;
}

type TableScrollProps = {
    scroller: RefObject<HTMLDivElement | null>;
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    resetKey: string;
    preserveScroll: boolean;
    preserveTop: boolean;
    prependSpacer: RefObject<HTMLDivElement | null>;
    children: ReactNode;
};

type TableSnapshot = { top: number | null; focused: HTMLElement | null };

class TableScrollAnchor extends Component<TableScrollProps, object, TableSnapshot | null> {
    getSnapshotBeforeUpdate(previous: TableScrollProps) {
        const { rows, resetKey, preserveScroll, preserveTop, scroller } = this.props;
        const root = scroller.current;
        if (!root || previous.rows === rows) return null;

        const focused = root.querySelector<HTMLElement>(
            "[data-reception-id]:focus, [data-reception-id] :focus",
        );
        // A live update can commit before the scroll event records the new position.
        const top = root.scrollTop;
        if (
            !preserveScroll ||
            previous.resetKey !== resetKey ||
            (!preserveTop &&
                !top &&
                (!focused ||
                    focused.getBoundingClientRect().top >= root.getBoundingClientRect().bottom))
        )
            return { top: null, focused };

        const before = previous.rows;
        const first = Math.min(before.length - 1, Math.floor(top / rowHeight));
        const positions = new Map<string, number>();
        for (const [index, row] of rows.entries()) {
            if (!isStatusRow(row)) positions.set(row.id, index);
        }
        const survives = (row: PacketTableRow | PacketTableStatusRow) =>
            !isStatusRow(row) && positions.has(row.id);
        let anchor = before.findIndex((row, index) => index >= first && survives(row));
        if (anchor < 0) {
            for (let index = first - 1; index >= 0; index--) {
                if (survives(before[index]!)) {
                    anchor = index;
                    break;
                }
            }
        }
        const next = anchor < 0 ? undefined : positions.get(before[anchor]!.id);
        return { top: next === undefined ? null : top + (next - anchor) * rowHeight, focused };
    }

    componentDidUpdate(previous: TableScrollProps, _state: object, snapshot: TableSnapshot | null) {
        const root = this.props.scroller.current;
        const spacer = this.props.prependSpacer.current;
        if (spacer && previous.resetKey !== this.props.resetKey) spacer.style.blockSize = "0px";
        if (!root || !snapshot) return;
        if (snapshot.top !== null) restorePrependScroll(root, snapshot.top, spacer);
        if (snapshot.focused && root.ownerDocument.activeElement === root.ownerDocument.body) {
            (root.contains(snapshot.focused) ? snapshot.focused : root).focus({
                preventScroll: true,
            });
        }
    }

    render() {
        return this.props.children;
    }
}

function rowTabStop(row: HTMLTableRowElement, position: "first" | "last") {
    const rowStop = row.tabIndex >= 0 ? row : undefined;
    if (position === "first" && rowStop) return rowStop;
    const buttons = row.querySelectorAll<HTMLButtonElement>(
        'button:not(:disabled):not([tabindex="-1"])',
    );
    return buttons[position === "first" ? 0 : buttons.length - 1] ?? rowStop;
}

export function receptionAgeLabel(timestamp: string, referenceTime: string) {
    const seconds = Math.max(
        0,
        Math.floor((Date.parse(referenceTime) - Date.parse(timestamp)) / 1000),
    );
    if (seconds < 60) return relative.format(-seconds, "second");
    if (seconds < 3600) return relative.format(-Math.floor(seconds / 60), "minute");
    if (seconds < 86400) return relative.format(-Math.floor(seconds / 3600), "hour");
    return relative.format(-Math.floor(seconds / 86400), "day");
}

export function ReceptionAge({
    arrivedAt,
    referenceTime,
    arrivalLabel,
}: {
    arrivedAt: string;
    referenceTime: string;
    arrivalLabel: string;
}) {
    return (
        <time dateTime={arrivedAt} title={arrivalLabel} className="packet-reception-age">
            {receptionAgeLabel(arrivedAt, referenceTime)}
            <span className="ks-visually-hidden"> · {arrivalLabel}</span>
        </time>
    );
}

export function PacketJumpToStart({
    scroller,
    onJump,
}: {
    scroller: RefObject<HTMLDivElement | null>;
    onJump: () => void;
}) {
    const overlay = useRef<HTMLDivElement>(null);
    useLayoutEffect(() => {
        const layer = overlay.current;
        const root = layer?.parentElement;
        const summary = root?.querySelector("[data-packet-summary]");
        if (!root || !layer || !summary) return;
        // Keep the control over Summary, but within reach when the table scrolls sideways.
        let left = root.scrollLeft;
        const align = () => {
            const cell = summary.getBoundingClientRect();
            const center = cell.left + cell.width / 2 - root.getBoundingClientRect().left;
            layer.style.setProperty("--summary-center", `${center}px`);
        };
        const onScroll = () => {
            if (left === root.scrollLeft) return;
            left = root.scrollLeft;
            align();
        };
        const resize = new ResizeObserver(align);
        resize.observe(root);
        resize.observe(summary);
        root.addEventListener("scroll", onScroll);
        align();
        return () => {
            root.removeEventListener("scroll", onScroll);
            resize.disconnect();
        };
    }, []);
    return (
        <div className="packet-jump" ref={overlay}>
            <Button
                onClick={() => {
                    const root = scroller.current!;
                    root.scrollTop = 0;
                    root.focus({ preventScroll: true });
                    onJump();
                }}
            >
                <span aria-hidden="true">↑</span> Jump to start
            </Button>
        </div>
    );
}

export function PacketTable({
    rows,
    groups = false,
    onProtectedRows,
    onJumpToStart,
    referenceTime,
    timeZone = "UTC",
    timeZoneLabel = timeZone,
    resetKey,
    paginationKey,
    historyReady = true,
    hasMore,
    isLoadingMore,
    loadMore,
    loadNewer,
    isLoadingNewer = false,
    preserveTop = false,
    selectedId,
    onActivate,
    onNavigate,
    selectionControls,
    opensDialog = false,
    passiveCells = false,
    isLoading = false,
    error,
    retry,
    compact = false,
    statusLabels,
    preserveScroll = false,
}: {
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    groups?: boolean;
    onProtectedRows?: (ids: ReadonlySet<string>) => void;
    onJumpToStart?: () => void;
    referenceTime: string;
    timeZone?: string;
    timeZoneLabel?: string;
    resetKey: string;
    paginationKey?: number;
    historyReady?: boolean;
    hasMore: boolean;
    isLoadingMore: boolean;
    loadMore: (() => void) | undefined;
    loadNewer?: () => void;
    isLoadingNewer?: boolean;
    preserveTop?: boolean;
    selectedId?: string;
    onActivate?: (row: PacketTableRow) => void;
    onNavigate?: (row: PacketTableRow) => void;
    selectionControls?: string;
    opensDialog?: boolean;
    passiveCells?: boolean;
    isLoading?: boolean;
    error?: string;
    retry?: () => void;
    compact?: boolean;
    statusLabels?: Partial<Record<PacketTableStatusRow["status"], string>>;
    preserveScroll?: boolean;
}) {
    const [stacked, setStacked] = useState(false);
    const visibleColumns = groups
        ? stacked
            ? stackedGroupColumns
            : groupColumns
        : compact
          ? compactColumns
          : columns;
    const unit = groups ? "groups" : "receptions";
    const caption = useId();
    const scroller = useRef<HTMLDivElement>(null);
    const head = useRef<HTMLTableSectionElement>(null);
    const tail = useRef<HTMLDivElement>(null);
    const tailAction = useRef<HTMLButtonElement>(null);
    const prependSpacer = useRef<HTMLDivElement>(null);
    const touchStart = useRef<number | null>(null);
    const previousScrollTop = useRef(0);
    const lastRequested = useRef<number | null>(null);
    const loading = useRef(false);
    const previousResetKey = useRef(resetKey);
    const previouslyLoading = useRef(isLoadingMore);
    const committedSelectedId = useRef(selectedId);
    const { start, end, scrolled, readViewport } = useRowWindow(
        scroller,
        rowHeight,
        overscan,
        rows.length,
        440,
    );
    const [focusedId, setFocusedId] = useState<string | null>(null);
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
    const packetCount = useMemo(
        () => rows.reduce((count, row) => (isStatusRow(row) ? count : count + 1), 0),
        [rows],
    );
    const pageProgress = paginationKey ?? packetCount;
    const showJump = !!onJumpToStart || scrolled;

    const scrollRowIntoView = useCallback((root: HTMLDivElement, index: number) => {
        const headHeight = head.current?.offsetHeight ?? 0;
        const rowTop = index * rowHeight;
        if (rowTop < root.scrollTop) root.scrollTop = rowTop;
        else if (rowTop + rowHeight + headHeight > root.scrollTop + root.clientHeight) {
            root.scrollTop = rowTop + rowHeight + headHeight - root.clientHeight;
        }
    }, []);

    useLayoutEffect(() => {
        if (previousResetKey.current !== resetKey) {
            previousResetKey.current = resetKey;
            if (scroller.current) scroller.current.scrollTop = 0;
            lastRequested.current = null;
            loading.current = false;
            setFocusedId(null);
        }
        // Reset and prepend corrections are not upward scroll intent.
        previousScrollTop.current = scroller.current?.scrollTop ?? 0;
        readViewport();
    }, [resetKey, readViewport, rows]);

    useLayoutEffect(() => {
        const previous = committedSelectedId.current;
        committedSelectedId.current = selectedId;
        const root = scroller.current;
        if (
            opensDialog ||
            !root ||
            previous === undefined ||
            selectedId === undefined ||
            previous === selectedId
        )
            return;
        const index = rows.findIndex((row) => !isStatusRow(row) && row.id === selectedId);
        if (index < 0) return;
        scrollRowIntoView(root, index);
        readViewport();
    }, [opensDialog, readViewport, rows, scrollRowIntoView, selectedId]);

    useLayoutEffect(() => {
        const root = scroller.current;
        if (!root) return;
        const measure = () => {
            if (groups) {
                const narrow =
                    root.clientWidth <
                    51 * parseFloat(getComputedStyle(document.documentElement).fontSize);
                if (narrow !== stacked) setStacked(narrow);
            }
            readViewport();
        };
        if (groups) measure();
        const resize = new ResizeObserver(measure);
        resize.observe(root);
        return () => resize.disconnect();
    }, [readViewport, groups, stacked]);

    useLayoutEffect(() => {
        if (
            !isLoadingMore &&
            (previouslyLoading.current || error || lastRequested.current !== pageProgress)
        ) {
            loading.current = false;
        }
        previouslyLoading.current = isLoadingMore;
    }, [error, isLoadingMore, pageProgress]);

    const loadOlder =
        hasMore && !isLoading && !isLoadingMore && !isLoadingNewer && !error ? loadMore : undefined;
    const requestMore = useCallback(
        (automatic: boolean) => {
            if (!loadOlder || loading.current) return;
            if (automatic && lastRequested.current === pageProgress) return;
            lastRequested.current = pageProgress;
            loading.current = true;
            loadOlder();
        },
        [loadOlder, pageProgress],
    );

    useEffect(() => {
        const root = scroller.current;
        const marker = tail.current;
        if (!root || !marker || !loadOlder) return;
        const check = () => {
            if (
                root.clientHeight > 0 &&
                marker.getBoundingClientRect().top <=
                    root.getBoundingClientRect().top + root.clientHeight + loadAhead
            )
                requestMore(true);
        };
        const observer = new IntersectionObserver(check, {
            root,
            rootMargin: `0px 0px ${loadAhead}px 0px`,
        });
        const resize = new ResizeObserver(check);
        observer.observe(marker);
        resize.observe(root);
        check();
        return () => {
            observer.disconnect();
            resize.disconnect();
        };
    }, [loadOlder, requestMore, resetKey]);

    useLayoutEffect(() => {
        const table = head.current?.closest("table");
        if (compact || !table) return;
        return () => {
            for (const [property] of fittedColumns) table.style.removeProperty(property);
        };
    }, [compact, groups, stacked, resetKey]);
    useLayoutEffect(() => {
        const table = head.current?.closest("table");
        if (compact || !table) return;
        const rem = parseFloat(getComputedStyle(document.documentElement).fontSize);
        const widths = fittedColumns.map(([, selector]) => {
            let width = 0;
            for (const element of table.querySelectorAll(selector)) {
                width = Math.max(width, element.getBoundingClientRect().width);
            }
            return Math.ceil(width) / rem;
        });
        // Keep the widest mounted values as virtualized rows scroll out of view.
        for (const [index, [property]] of fittedColumns.entries()) {
            const previous = parseFloat(table.style.getPropertyValue(property)) || 0;
            if (widths[index] > previous) table.style.setProperty(property, `${widths[index]}rem`);
        }
    }, [compact, groups, stacked, resetKey, rows, start, end]);
    const focusedIndex =
        focusedId === null
            ? -1
            : rows.findIndex((row) => !isStatusRow(row) && row.id === focusedId);
    const indexes = useMemo(() => {
        const mounted = Array.from({ length: end - start }, (_, index) => start + index);
        // Keep a focused row mounted even when it leaves the visible window.
        if (focusedIndex >= 0 && focusedIndex < start) mounted.unshift(focusedIndex);
        else if (focusedIndex >= end) mounted.push(focusedIndex);
        return mounted;
    }, [start, end, focusedIndex]);
    useLayoutEffect(() => {
        if (!onProtectedRows) return;
        const ids = new Set<string>();
        for (const index of indexes) {
            const row = rows[index];
            if (!isStatusRow(row)) ids.add(row.id);
        }
        onProtectedRows(ids);
    }, [onProtectedRows, rows, indexes]);
    useLayoutEffect(() => {
        if (onProtectedRows) return () => onProtectedRows(new Set());
    }, [onProtectedRows]);

    function nextPacketIndex(from: number, direction: 1 | -1) {
        for (let index = from + direction; index >= 0 && index < rows.length; index += direction) {
            if (!isStatusRow(rows[index]!)) return index;
        }
        return -1;
    }

    function focusRow(index: number, position: "first" | "last") {
        const root = scroller.current;
        const row = rows[index];
        if (!root || !row || isStatusRow(row)) return;
        scrollRowIntoView(root, index);
        flushSync(() => {
            setFocusedId(row.id);
            readViewport();
        });
        const reception = root.querySelector<HTMLTableRowElement>(
            `tr[data-reception-id][data-row-index="${index}"]`,
        );
        if (!reception) return;
        const target = rowTabStop(reception, position);
        target?.focus({ preventScroll: true });
        if (target && target !== reception) {
            const focus = target.getBoundingClientRect();
            const frame = root.getBoundingClientRect();
            if (focus.left < frame.left) root.scrollLeft += focus.left - frame.left - 4;
            if (focus.right > frame.right) root.scrollLeft += focus.right - frame.right + 4;
        }
        onNavigate?.(row);
    }

    function onTableKeys(event: KeyboardEvent<HTMLDivElement>) {
        const target = event.target;
        if (!(target instanceof Element)) return;
        if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
        const row = target.closest<HTMLTableRowElement>("tr[data-reception-id]");
        if (
            loadNewer &&
            !event.shiftKey &&
            scroller.current?.scrollTop === 0 &&
            ((target === scroller.current && ["ArrowUp", "PageUp", "Home"].includes(event.key)) ||
                (target === row && Number(row?.dataset.rowIndex) === 0 && event.key === "ArrowUp"))
        ) {
            event.preventDefault();
            loadNewer();
            return;
        }
        if (event.key === "Tab") {
            const backward = event.shiftKey;
            let from: number;
            if (!backward && (target === scroller.current || target.closest(".packet-jump"))) {
                if (target === scroller.current && showJump) return;
                from = Math.floor((scroller.current?.scrollTop ?? 0) / rowHeight) - 1;
            } else if (backward && target === tailAction.current) from = rows.length;
            else if (row && target === rowTabStop(row, backward ? "first" : "last"))
                from = Number(row.dataset.rowIndex);
            else return;
            const next = nextPacketIndex(from, backward ? -1 : 1);
            if (next >= 0) {
                event.preventDefault();
                focusRow(next, backward ? "last" : "first");
            }
            return;
        }
        if (
            row &&
            target === row &&
            !event.shiftKey &&
            (event.key === "ArrowUp" || event.key === "ArrowDown")
        ) {
            const next = nextPacketIndex(
                Number(row.dataset.rowIndex),
                event.key === "ArrowUp" ? -1 : 1,
            );
            if (next >= 0) {
                event.preventDefault();
                focusRow(next, "first");
            }
        }
    }

    const spacer = (count: number) =>
        count > 0 && (
            <tr aria-hidden="true" className="packet-reception-table-spacer">
                <td colSpan={visibleColumns.length} style={{ height: count * rowHeight }} />
            </tr>
        );
    let cursor = 0;

    const headings = useMemo(
        () => (
            <thead ref={head}>
                <tr>
                    {visibleColumns.map((title) => (
                        <th
                            scope="col"
                            key={title}
                            data-packet-summary={title === "Summary" ? "" : undefined}
                            aria-sort={title === "First heard" ? "descending" : undefined}
                            aria-label={title === "Obs" ? "Observers" : undefined}
                        >
                            {groups ? <GroupColumnHeading title={title} /> : title}
                        </th>
                    ))}
                </tr>
            </thead>
        ),
        [visibleColumns, groups],
    );

    const table = (
        <div
            className="ks-data-scroll packet-reception-table-scroll"
            data-packet-table-scroll
            ref={scroller}
            tabIndex={0}
            role="region"
            aria-label={groups ? "Group list scroll area" : "Reception list scroll area"}
            onScroll={(event) => {
                const top = event.currentTarget.scrollTop;
                const movedUp = top < previousScrollTop.current;
                previousScrollTop.current = top;
                if (movedUp && top <= loadAhead) loadNewer?.();
                readViewport();
            }}
            onKeyDown={onTableKeys}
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
            onFocusCapture={(event) => {
                const row = (event.target as Element).closest<HTMLTableRowElement>(
                    "[data-reception-id]",
                );
                setFocusedId(row?.dataset.receptionId ?? null);
            }}
            onBlurCapture={(event) => {
                if (!event.currentTarget.contains(event.relatedTarget)) setFocusedId(null);
            }}
        >
            {showJump && (
                <PacketJumpToStart
                    scroller={scroller}
                    onJump={() => {
                        previousScrollTop.current = 0;
                        readViewport();
                        onJumpToStart?.();
                    }}
                />
            )}
            <table
                className="ks-data-table packet-reception-table"
                data-compact={compact || undefined}
                data-groups={groups || undefined}
                data-stacked={(groups && stacked) || undefined}
                aria-labelledby={caption}
                aria-rowcount={rows.length ? rows.length + 1 : undefined}
            >
                <caption className="ks-visually-hidden" id={caption}>
                    Packet {unit}
                </caption>
                {groups ? (
                    <colgroup>
                        {visibleColumns.map((title) => (
                            <col key={title} data-group-column={title} />
                        ))}
                    </colgroup>
                ) : compact ? (
                    <colgroup>
                        <col className="packet-col-age" />
                        <col className="packet-col-type" />
                        <col />
                    </colgroup>
                ) : (
                    <colgroup>
                        <col className="packet-col-code" />
                        <col className="packet-col-type" />
                        <col className="packet-col-route" />
                        <col />
                        <col className="packet-col-region" />
                        <col className="packet-col-age" />
                    </colgroup>
                )}
                {headings}
                <tbody>
                    {indexes.map((index) => {
                        const row = rows[index]!;
                        const gap = index - cursor;
                        cursor = index + 1;
                        if (isStatusRow(row))
                            return (
                                <PacketStatusEntry
                                    key={`status:${row.id}`}
                                    leading={spacer(gap)}
                                    row={row}
                                    index={index}
                                    clock={clock}
                                    timestamp={timestamp}
                                    timeZoneLabel={timeZoneLabel}
                                    columnCount={visibleColumns.length}
                                    label={statusLabels?.[row.status]}
                                />
                            );
                        return (
                            <PacketTableEntry
                                key={`packet:${row.id}`}
                                leading={spacer(gap)}
                                row={row}
                                index={index}
                                referenceTime={referenceTime}
                                groups={groups}
                                stacked={stacked}
                                timestamp={timestamp}
                                timeZoneLabel={timeZoneLabel}
                                selected={selectedId === row.id}
                                onActivate={onActivate}
                                selectionControls={selectionControls}
                                opensDialog={opensDialog}
                                passiveCells={passiveCells}
                                compact={compact}
                            />
                        );
                    })}
                    {spacer(rows.length - cursor)}
                    {historyReady && !packetCount && !hasMore && !isLoading && !error && (
                        <tr className="packet-reception-table-message">
                            <td colSpan={visibleColumns.length}>
                                No {unit} match the current filters.
                            </td>
                        </tr>
                    )}
                </tbody>
            </table>
            <span className="ks-visually-hidden" role="status">
                {isLoadingNewer && `Loading newer ${unit}…`}
            </span>
            {((historyReady && rows.length > 0) || isLoading || hasMore || error) && (
                <div className="packet-reception-table-tail" ref={tail}>
                    {error ? (
                        <>
                            <span role="alert">{error}</span>
                            {retry && (
                                <Button
                                    ref={tailAction}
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
                            ref={tailAction}
                            className="packet-reception-table-action"
                            aria-label={hasMore ? `Load older ${unit}` : undefined}
                            disabled={!loadOlder}
                            focusableWhenDisabled
                            onClick={() => requestMore(false)}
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
        <TableScrollAnchor
            scroller={scroller}
            rows={rows}
            resetKey={resetKey}
            preserveScroll={preserveScroll}
            preserveTop={preserveTop}
            prependSpacer={prependSpacer}
        >
            {table}
        </TableScrollAnchor>
    );
}

function PacketStatusEntry({
    leading,
    row,
    index,
    clock,
    timestamp,
    timeZoneLabel,
    columnCount,
    label: labelOverride,
}: {
    leading: ReactNode;
    row: PacketTableStatusRow;
    index: number;
    clock: Intl.DateTimeFormat;
    timestamp: Intl.DateTimeFormat;
    timeZoneLabel: string;
    columnCount: number;
    label?: string;
}) {
    const { tone } = packetFeedStatus[row.status];
    return (
        <>
            {leading}
            <tr
                className="packet-feed-status"
                data-feed-status={row.status}
                data-tone={tone}
                data-row-index={index}
                aria-rowindex={index + 2}
            >
                <td colSpan={columnCount}>
                    <PacketFeedStatusContent
                        row={row}
                        clock={clock}
                        timestamp={timestamp}
                        timeZoneLabel={timeZoneLabel}
                        label={labelOverride}
                    />
                </td>
            </tr>
        </>
    );
}

export function PacketFeedStatusContent({
    row,
    clock,
    timestamp,
    timeZoneLabel,
    label: labelOverride,
}: {
    row: PacketTableStatusRow;
    clock: Intl.DateTimeFormat;
    timestamp: Intl.DateTimeFormat;
    timeZoneLabel: string;
    label?: string;
}) {
    const { label, icon } = packetFeedStatus[row.status];
    function renderTime(value: string) {
        const instant = Date.parse(value);
        const absolute = `${timestamp.format(instant)} (${timeZoneLabel})`;
        return (
            <time dateTime={value} title={absolute}>
                <span aria-hidden="true">{clock.format(instant)}</span>
                <span className="ks-visually-hidden">{absolute}</span>
            </time>
        );
    }
    return (
        <div className="packet-feed-status-content">
            <LucideGlyph name={icon} />
            <strong>{labelOverride ?? label}</strong>
            {row.status !== "history-gap" && row.occurredAt && (
                <span className="packet-feed-status-times">{renderTime(row.occurredAt)}</span>
            )}
        </div>
    );
}

function isPrimaryUnmodifiedClick(event: MouseEvent) {
    return (
        !event.defaultPrevented &&
        event.button === 0 &&
        !event.altKey &&
        !event.ctrlKey &&
        !event.metaKey &&
        !event.shiftKey
    );
}

function passiveRowTarget(row: HTMLTableRowElement, target: EventTarget) {
    if (target === row) return row;
    if (
        !(target instanceof Element) ||
        !row.contains(target) ||
        target.closest('button, [data-slot="tooltip-content"], .packet-reception-copy')
    )
        return null;
    const cell = target.closest("td");
    return cell?.parentElement === row ? cell : null;
}

const TableGroupCells = memo(GroupCells);

type CellProps = {
    row: PacketTableRow;
    groups: boolean;
    stacked: boolean;
    referenceTime: string;
    timestamp: Intl.DateTimeFormat;
    timeZoneLabel: string;
    passiveCells: boolean;
    compact: boolean;
};

function PacketTableEntry({
    leading,
    row,
    index,
    selected,
    onActivate,
    selectionControls,
    opensDialog,
    ...cells
}: CellProps & {
    leading: ReactNode;
    index: number;
    selected: boolean;
    onActivate?: (row: PacketTableRow) => void;
    selectionControls?: string;
    opensDialog: boolean;
}) {
    const press = useRef<{
        target: HTMLTableRowElement | HTMLTableCellElement;
        pointerId: number;
        x: number;
        y: number;
    } | null>(null);
    const cancelPress = () => {
        press.current = null;
    };

    return (
        <>
            {leading}
            <tr
                className="ks-data-row packet-reception-row"
                data-reception-id={row.id}
                data-row-index={index}
                data-selected={selected ? "" : undefined}
                data-activatable={onActivate ? "" : undefined}
                aria-rowindex={index + 2}
                tabIndex={onActivate ? 0 : undefined}
                aria-current={selected || undefined}
                aria-controls={selected ? selectionControls : undefined}
                aria-haspopup={opensDialog && onActivate ? "dialog" : undefined}
                aria-description={
                    onActivate
                        ? `Press Enter or Space to view ${row.group ? "group overview" : "reception details"}.`
                        : undefined
                }
                onKeyDown={
                    onActivate &&
                    ((event) => {
                        if (
                            event.target !== event.currentTarget ||
                            event.defaultPrevented ||
                            event.altKey ||
                            event.ctrlKey ||
                            event.metaKey ||
                            event.shiftKey
                        )
                            return;
                        if (event.key !== "Enter" && event.key !== " ") return;
                        event.preventDefault();
                        if (!event.repeat) onActivate(row);
                    })
                }
                onPointerDown={
                    onActivate &&
                    ((event) => {
                        const target = passiveRowTarget(event.currentTarget, event.target);
                        press.current =
                            target && event.isPrimary && isPrimaryUnmodifiedClick(event)
                                ? {
                                      target,
                                      pointerId: event.pointerId,
                                      x: event.clientX,
                                      y: event.clientY,
                                  }
                                : null;
                    })
                }
                onPointerMove={
                    onActivate &&
                    ((event) => {
                        const down = press.current;
                        if (
                            down?.pointerId === event.pointerId &&
                            Math.hypot(event.clientX - down.x, event.clientY - down.y) > clickSlop
                        )
                            cancelPress();
                    })
                }
                onPointerLeave={
                    onActivate &&
                    ((event) => {
                        // Touch fires pointerleave on release before the synthesized click.
                        if (event.pointerType === "mouse") cancelPress();
                    })
                }
                onPointerCancel={onActivate && cancelPress}
                onDragStart={onActivate && cancelPress}
                onContextMenu={onActivate && cancelPress}
                onClick={
                    onActivate &&
                    ((event) => {
                        const down = press.current;
                        cancelPress();
                        const target = passiveRowTarget(event.currentTarget, event.target);
                        if (!target || !isPrimaryUnmodifiedClick(event)) return;
                        if (event.detail !== 0) {
                            if (
                                !down ||
                                down.target !== target ||
                                Math.hypot(event.clientX - down.x, event.clientY - down.y) >
                                    clickSlop
                            )
                                return;
                            const selection = event.currentTarget.ownerDocument.getSelection();
                            if (
                                selection &&
                                !selection.isCollapsed &&
                                selection.getRangeAt(0).intersectsNode(event.currentTarget)
                            )
                                return;
                        }
                        event.currentTarget.focus({ preventScroll: true });
                        onActivate(row);
                    })
                }
            >
                <PacketCells row={row} {...cells} />
            </tr>
        </>
    );
}

// Prepending packets changes row indexes and navigation handlers, not retained cell contents.
const PacketCells = memo(function PacketCells({
    row,
    groups,
    stacked,
    referenceTime,
    timestamp,
    timeZoneLabel,
    passiveCells,
    compact,
}: CellProps) {
    const age = (
        <td>
            <ReceptionAge
                arrivedAt={row.arrivedAt}
                referenceTime={referenceTime}
                arrivalLabel={`${timestamp.format(Date.parse(row.arrivedAt))} (${timeZoneLabel})`}
            />
        </td>
    );
    return (
        <>
            {groups ? (
                <TableGroupCells row={row} stacked={stacked} />
            ) : (
                <>
                    {compact ? (
                        age
                    ) : (
                        <td>
                            <code className="packet-reception-code" title={row.code}>
                                {row.code}
                            </code>
                        </td>
                    )}
                    <td className="packet-reception-type">
                        <PacketTypeBadge code={row.packetType} passive={passiveCells} />
                    </td>
                    {!compact && (
                        <td>
                            <RouteBadge
                                route={row.route}
                                scope={row.scope}
                                unresolvedScopeCode={row.unresolvedScopeCode}
                                passive={passiveCells}
                            />
                        </td>
                    )}
                    <td>
                        <span
                            className={`packet-reception-summary${compact || passiveCells || !row.summary ? "" : " packet-reception-copy"}`}
                            title={packetSummaryText(row.summary) || undefined}
                        >
                            <PacketSummaryContent summary={row.summary} />
                        </span>
                    </td>
                    {!compact && (
                        <td>
                            <span className="packet-reception-summary" title={row.region}>
                                {row.region}
                            </span>
                        </td>
                    )}
                </>
            )}
            {(!compact || groups) && age}
        </>
    );
});
