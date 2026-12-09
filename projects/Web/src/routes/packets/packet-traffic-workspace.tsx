import { isISODate } from "@ui-sdk/core/date";
import { Button } from "@ui-sdk/react/button";
import {
    Calendar,
    CalendarGrid,
    CalendarHeading,
    CalendarNext,
    CalendarPrevious,
    type CalendarValue,
} from "@ui-sdk/react/calendar";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import {
    Drawer,
    DrawerBackdrop,
    DrawerClose,
    DrawerContent,
    DrawerDescription,
    DrawerTitle,
    DrawerTrigger,
    createDrawerController,
} from "@ui-sdk/react/drawer";
import { Field, FieldDescription, FieldError, FieldLabel } from "@ui-sdk/react/field";
import { Input, InputClear, InputGroup } from "@ui-sdk/react/input";
import {
    Popover,
    PopoverClose,
    PopoverContent,
    PopoverDescription,
    PopoverTitle,
    PopoverTrigger,
} from "@ui-sdk/react/popover";
import {
    Select,
    SelectContent,
    SelectItem,
    SelectLabel,
    SelectTrigger,
    SelectValue,
} from "@ui-sdk/react/select";
import {
    useCallback,
    useEffect,
    useId,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    useSyncExternalStore,
    type FocusEvent,
    type FormEvent,
    type KeyboardEvent,
    type ReactNode,
    type Ref,
} from "react";
import { flushSync } from "react-dom";
import { PacketSummaryContent } from "../../components/packets/packet-summary";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { PacketTypeBadge, type PacketTypeCode } from "../../components/packets/packet-type-badge";
import { RouteBadge } from "../../components/packets/route-badge";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { Panel, PanelActionBar, PanelHeader } from "../../components/ui/panel";
import { SearchableMultiSelect } from "../../components/ui/searchable-multi-select";
import {
    TimeHistogram,
    type HistogramBucket,
    type HistogramRange,
    type HistogramSeries,
} from "../../components/ui/time-histogram";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { PacketSplitLayout } from "./packet-split-layout";
import {
    PacketTrafficReceptions,
    trafficTimeZone as timeZone,
    trafficTimeZoneLabel as timeZoneLabel,
    type TrafficList,
} from "./packet-traffic-receptions";
import {
    formatArrivalDateTime,
    isIncreasingArrivalRange,
    parseArrivalTime,
    withArrivalDate,
} from "./arrival-time-range";
import type { TrafficFilterGroup } from "./use-packet-traffic";
import { packetHistogramPresets, type PacketHistogramPreset } from "./use-packet-histogram";
import "./packet-traffic-workspace.css";

const count = new Intl.NumberFormat();
const histogramPeriods = (Object.keys(packetHistogramPresets) as PacketHistogramPreset[]).map(
    (value) => ({ value, label: packetHistogramPresets[value] }),
);
const offsetFormatter = new Intl.DateTimeFormat("en", { timeZone, timeZoneName: "shortOffset" });
const timestamp = createTimestampFormatter(timeZone);
const inlineDetailsQuery = "(min-width: 64rem)";
const phoneQuery = "(width < 48rem)";
const detailsTitle = "Reception details";
const detailsHint = "Use the Up and Down arrow keys to browse loaded receptions.";

export type PacketTrafficWorkspaceData = TrafficList & {
    buckets: readonly HistogramBucket[];
    series: readonly HistogramSeries[];
    loadedReceptions: number;
    range: HistogramRange | null;
    setRange: (range: HistogramRange | null) => void;
    histogram?: {
        preset: PacketHistogramPreset;
        setPreset: (preset: PacketHistogramPreset) => void;
        sampledAt?: string;
        loading: boolean;
        failed: boolean;
        canRetry: boolean;
        retry: () => void;
    };
    filterGroups: readonly TrafficFilterGroup[];
    filterValues: Readonly<Record<TrafficFilterGroup["key"], readonly string[]>>;
    setFilterValues: (key: TrafficFilterGroup["key"], values: readonly string[]) => false | void;
    activeFilterCount: number;
    matchesReception: (row: PacketTableRow) => boolean;
    searchUnavailable?: boolean;
    searchActive?: boolean;
    hashQuery: string;
    setHashQuery: (query: string) => void;
    commitHashQuery?: (query: string) => void;
    resetFilters?: () => void;
};

type RenderOverview = (
    row: PacketTableRow,
    onHearing: (row: PacketTableRow) => void,
    fallback: (ref: Ref<HTMLDivElement>, status?: ReactNode) => ReactNode,
    onFallbackFocusLost: () => void,
) => ReactNode;

const packetsDrawerPhysics = { response: 0.07 };
const closeIcon = (
    <svg
        aria-hidden="true"
        focusable="false"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        strokeWidth="2"
        strokeLinecap="round"
    >
        <path d="m6 6 12 12M6 18 18 6" />
    </svg>
);
const minimizeIcon = (
    <svg
        aria-hidden="true"
        focusable="false"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        strokeWidth="2"
        strokeLinecap="round"
    >
        <path d="M6 12h12" />
    </svg>
);
const browseArrow = (
    <svg
        aria-hidden="true"
        focusable="false"
        viewBox="0 0 16 16"
        fill="none"
        stroke="currentColor"
        strokeWidth="1.5"
        strokeLinecap="round"
        strokeLinejoin="round"
    >
        <path d="M8 13V3m-4 4 4-4 4 4" />
    </svg>
);

function subscribeToTrafficLayout(notify: () => void) {
    const layouts = [inlineDetailsQuery, phoneQuery].map((query) => window.matchMedia(query));
    for (const layout of layouts) layout.addEventListener("change", notify);
    return () => {
        for (const layout of layouts) layout.removeEventListener("change", notify);
    };
}

function trafficLayout() {
    if (window.matchMedia(inlineDetailsQuery).matches) return "inspector";
    return window.matchMedia(phoneQuery).matches ? "phone" : "compact";
}

function RangeSummary({ range }: { range: HistogramRange }) {
    const values = rangeValues(range);
    const [fromDay] = values.from.split(" ");
    const [toDay, toTime] = values.to.split(" ");
    const offset = (instant: string) =>
        offsetFormatter
            .formatToParts(Date.parse(instant))
            .find(({ type }) => type === "timeZoneName")?.value;
    const fromOffset = offset(range.from);
    const toOffset = offset(range.to);
    const showOffsets = fromOffset !== toOffset;
    return (
        <>
            <time dateTime={range.from}>
                {values.from}
                {showOffsets && ` ${fromOffset}`}
            </time>
            {" – "}
            <time dateTime={range.to}>
                {fromDay === toDay ? toTime : values.to}
                {showOffsets && ` ${toOffset}`}
            </time>
        </>
    );
}

function rangeValues(range: HistogramRange | null): HistogramRange {
    const format = (instant: string) => formatArrivalDateTime(instant, timeZone);
    return range ? { from: format(range.from), to: format(range.to) } : { from: "", to: "" };
}

function ArrivalRangeSummary({ range }: { range: HistogramRange | null }) {
    const values = rangeValues(range);
    const offset = (instant: string) =>
        offsetFormatter
            .formatToParts(Date.parse(instant))
            .find(({ type }) => type === "timeZoneName")?.value;
    const fromOffset = range ? offset(range.from) : undefined;
    const toOffset = range ? offset(range.to) : undefined;
    return (
        <span className="ks-arrival-summary">
            {!range && <span className="ks-arrival-all-times">All times</span>}
            {(["from", "to"] as const).map((bound) => {
                const [date, time] = values[bound].split(" ");
                const boundOffset = bound === "from" ? fromOffset : toOffset;
                return (
                    <span
                        className="ks-arrival-endpoint"
                        key={bound}
                        data-empty={!range ? "" : undefined}
                    >
                        <span>{bound === "from" ? "From" : "To"}</span>
                        <time dateTime={range?.[bound]}>
                            <span>{date || "0000-00-00"}</span>{" "}
                            <span>
                                {time || "00:00:00"}
                                {fromOffset !== toOffset && ` ${boundOffset}`}
                            </span>
                        </time>
                    </span>
                );
            })}
        </span>
    );
}

function arrivalDate(value: string) {
    const date = value.trim().split(/[ T]/, 1)[0];
    return isISODate(date) ? date : undefined;
}

function readBound(value: string): { instant: string } | { message: string } {
    if (!value.trim()) return { message: "Enter a date and time." };
    if (isISODate(value.trim())) return { message: "Enter a time after the date." };
    const result = parseArrivalTime(value, timeZone);
    if ("instant" in result) return result;
    switch (result.error) {
        case "invalid":
            return { message: "Enter a valid date and time." };
        case "nonexistent":
            return { message: "This time is skipped when the clocks change. Choose another time." };
        case "ambiguous":
            return {
                message: "This time occurs twice when the clocks change. Choose another time.",
            };
    }
}

function validateArrivalRange(
    edits: Partial<HistogramRange>,
    range: HistogramRange | null,
    applied: HistogramRange,
) {
    const withSeconds = (value: string) => {
        const local = value.trim().replace("T", " ");
        return /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$/.test(local) ? `${local}:00` : local;
    };
    const read = (bound: keyof HistogramRange) => {
        const draft = edits[bound];
        return range && (draft === undefined || withSeconds(draft) === withSeconds(applied[bound]))
            ? { instant: range[bound] }
            : readBound(draft ?? applied[bound]);
    };
    const from = read("from");
    const to = read("to");
    if ("message" in from || "message" in to)
        return {
            fromError: "message" in from ? from.message : undefined,
            toError: "message" in to ? to.message : undefined,
        };
    if (!isIncreasingArrivalRange(from.instant, to.instant))
        return { toError: "To must be later than From." };
    return { range: { from: from.instant, to: to.instant } };
}

function ArrivalCalendar({
    dates,
    month,
    onDatesChange,
}: {
    dates: CalendarValue<"range">;
    month: string;
    onDatesChange: (from: string, to: string) => void;
}) {
    return (
        <Calendar
            className="ks-arrival-calendar"
            aria-label="Arrival dates"
            mode="range"
            value={dates}
            defaultMonth={month}
            locale="lt-LT"
            timeZone={timeZone}
            weekdayFormat="short"
            fixedWeeks
            onValueChange={(next) => {
                if (Array.isArray(next) && next[0] && next[1]) onDatesChange(next[0], next[1]);
            }}
        >
            <div className="ks-arrival-month">
                <CalendarPrevious className="ks-arrival-month-step" type="button">
                    <svg
                        aria-hidden="true"
                        viewBox="0 0 16 16"
                        fill="none"
                        stroke="currentColor"
                        strokeWidth="1.5"
                    >
                        <path d="m10 4-4 4 4 4" />
                    </svg>
                </CalendarPrevious>
                <CalendarHeading className="ks-arrival-month-title" lang="lt-LT" render={<h3 />} />
                <CalendarNext className="ks-arrival-month-step" type="button">
                    <svg
                        aria-hidden="true"
                        viewBox="0 0 16 16"
                        fill="none"
                        stroke="currentColor"
                        strokeWidth="1.5"
                    >
                        <path d="m6 4 4 4-4 4" />
                    </svg>
                </CalendarNext>
            </div>
            <CalendarGrid lang="lt-LT" />
            <p className="ks-arrival-note">
                Pick two dates. For a single-day range, pick the same date twice.
            </p>
        </Calendar>
    );
}

function TrafficFilterSection({
    group,
    values,
    onValuesChange,
    validationRevision,
}: {
    group: TrafficFilterGroup;
    values: readonly string[];
    onValuesChange: (values: readonly string[]) => false | void;
    validationRevision: number;
}) {
    const selectionStatus = useId();
    const [rejection, setRejection] = useState<{
        values: readonly string[];
        revision: number;
        validationRevision: number;
    }>();
    const rejected =
        rejection?.values === values && rejection.validationRevision === validationRevision;

    return (
        <Collapsible
            className="ks-traffic-filter-section"
            data-filter-group={group.key}
            disabled={group.disabled}
        >
            <CollapsibleTrigger
                className="ks-traffic-filter-heading"
                aria-describedby={values.length ? selectionStatus : undefined}
            >
                <span>{group.label}</span>
                {values.length > 0 && (
                    <span
                        className="ks-traffic-filter-selected"
                        id={selectionStatus}
                        aria-hidden="true"
                    >
                        {count.format(values.length)} selected
                    </span>
                )}
                <svg
                    className="ks-traffic-filter-chevron"
                    aria-hidden="true"
                    focusable="false"
                    viewBox="0 0 16 16"
                    fill="none"
                    stroke="currentColor"
                    strokeWidth="1.5"
                >
                    <path d="m4 6 4 4 4-4" />
                </svg>
            </CollapsibleTrigger>
            <CollapsiblePanel className="ks-traffic-filter-options">
                <SearchableMultiSelect
                    label={`${group.label} options`}
                    searchLabel={`Search ${group.label.toLowerCase()}`}
                    options={group.options}
                    optionsReady={group.optionsReady}
                    disabled={group.disabled}
                    value={values}
                    onValueChange={(next) => {
                        if (onValuesChange(next) === false)
                            setRejection((previous) => ({
                                values,
                                revision: (previous?.revision ?? 0) + 1,
                                validationRevision,
                            }));
                        else setRejection(undefined);
                    }}
                    renderOptionLabel={
                        group.key === "packetType"
                            ? ({ value }) => (
                                  <PacketTypeBadge
                                      code={
                                          value === "unavailable"
                                              ? undefined
                                              : (value as PacketTypeCode)
                                      }
                                      passive
                                  />
                              )
                            : undefined
                    }
                />
                <Field name={`${group.key}-filter`} invalid={rejected || undefined}>
                    <div role="status" aria-atomic="true">
                        {rejected && (
                            <FieldError key={rejection.revision} className="ks-arrival-error" match>
                                Too many selections. Remove an option and try again.
                            </FieldError>
                        )}
                    </div>
                </Field>
            </CollapsiblePanel>
        </Collapsible>
    );
}

function receptionReturnTarget(workspace: HTMLElement | null, id?: string) {
    const scroller = workspace?.querySelector<HTMLElement>(
        "[data-packet-table-scroll], [data-packet-cards-scroll]",
    );
    if (!scroller || !id) return scroller;

    const row = scroller.querySelector<HTMLElement>(
        `[data-activatable][data-reception-id="${CSS.escape(id)}"]`,
    );
    if (!row) return scroller;

    const { top, bottom, left, right, height } = row.getBoundingClientRect();
    const frame = scroller.getBoundingClientRect();
    const headerBottom = row.closest("table")?.tHead?.getBoundingClientRect().bottom ?? frame.top;
    const viewport = scroller.ownerDocument.documentElement;
    const visibleTop = Math.max(0, frame.top, headerBottom);
    const visibleBottom = Math.min(frame.top + scroller.clientHeight, viewport.clientHeight);
    const visibleVertically = Math.max(top, visibleTop) < Math.min(bottom, visibleBottom);
    return height > 0 &&
        visibleVertically &&
        Math.max(left, frame.left, 0) <
            Math.min(right, frame.left + scroller.clientWidth, viewport.clientWidth)
        ? row
        : scroller;
}

function ReceptionFacts({ row }: { row: PacketTableRow }) {
    return (
        <dl className="ks-reception-facts" data-drawer-no-drag="">
            <div>
                <dt>Code</dt>
                <dd>
                    <code>{row.code}</code>
                </dd>
            </div>
            <div>
                <dt>Region</dt>
                <dd>{row.region}</dd>
            </div>
            <div>
                <dt>Type</dt>
                <dd>
                    <PacketTypeBadge code={row.packetType} />
                </dd>
            </div>
            <div>
                <dt>Transport</dt>
                <dd>
                    <RouteBadge route={row.route} />
                </dd>
            </div>
            <div>
                <dt>Scope</dt>
                <dd>
                    {row.scope ? (
                        <code data-tone="green">{row.scope}</code>
                    ) : row.unresolvedScopeCode ? (
                        <code data-tone="amber">
                            <span className="ks-visually-hidden">Unresolved MeshCore scope: </span>
                            {row.unresolvedScopeCode}
                        </code>
                    ) : (
                        <span className="ks-reception-no-scope">
                            {row.scopeUnavailable ? "Unavailable" : "No scope"}
                        </span>
                    )}
                </dd>
            </div>
            <div>
                <dt>Arrival ({timeZoneLabel})</dt>
                <dd>
                    <time dateTime={row.arrivedAt}>
                        {timestamp.format(Date.parse(row.arrivedAt))}
                    </time>
                </dd>
            </div>
            {row.summary && (
                <div className="ks-reception-summary ks-reception-fact-wide">
                    <dt>Summary</dt>
                    <dd>
                        <PacketSummaryContent summary={row.summary} />
                    </dd>
                </div>
            )}
        </dl>
    );
}

function ReceptionDetails({
    drawer,
    open,
    title,
    hint,
    row,
    filterNote,
    previous,
    next,
    overviewId,
    unresolvedDetails,
    renderOverview,
    onOverview,
    onHearing,
    onBack,
    hide,
    close,
}: {
    drawer: boolean;
    open: boolean;
    title: string;
    hint: string;
    row?: PacketTableRow;
    filterNote?: string;
    previous?: () => void;
    next?: () => void;
    overviewId?: string;
    unresolvedDetails?: ReactNode;
    renderOverview: RenderOverview;
    onOverview: () => void;
    onHearing: (row: PacketTableRow) => void;
    onBack: () => void;
    hide: () => void;
    close: () => void;
}) {
    const Title = drawer ? DrawerTitle : "h3";
    const Hint = drawer ? DrawerDescription : "p";
    const HeaderAction = drawer ? DrawerClose : Button;
    const previousOverview = useRef(overviewId);
    const heading = useRef<HTMLHeadingElement>(null);
    const viewOverview = useRef<HTMLButtonElement>(null);
    const focusOverviewHeading = useCallback(() => {
        heading.current?.focus({ preventScroll: true });
    }, []);

    useLayoutEffect(() => {
        if (previousOverview.current === overviewId) return;
        previousOverview.current = overviewId;
        if (!open) return;
        if (overviewId) focusOverviewHeading();
        else viewOverview.current?.focus({ preventScroll: true });
    }, [focusOverviewHeading, open, overviewId]);

    return (
        <>
            <PanelHeader
                className="packets-reception-header"
                leading={
                    overviewId && (
                        <Button
                            className="ks-reception-step packets-reception-back"
                            aria-label="Back to reception details"
                            title="Back to reception details"
                            onClick={onBack}
                            data-drawer-no-drag=""
                        >
                            {browseArrow}
                        </Button>
                    )
                }
                title={
                    <Title id={title} ref={heading} tabIndex={-1}>
                        {overviewId ? "Packet overview" : detailsTitle}
                    </Title>
                }
                trailing={
                    <div className="packets-details-header-actions" data-drawer-no-drag="">
                        <HeaderAction
                            className="ks-reception-header-action"
                            aria-label="Hide details"
                            title="Hide details"
                            onClick={drawer ? undefined : hide}
                        >
                            {minimizeIcon}
                        </HeaderAction>
                        <HeaderAction
                            className="ks-reception-header-action"
                            aria-label="Close reception details"
                            onClick={drawer ? undefined : close}
                            value={drawer ? "clear-reception" : undefined}
                        >
                            {closeIcon}
                        </HeaderAction>
                    </div>
                }
            />
            <Hint id={hint} className="ks-visually-hidden">
                {overviewId
                    ? "Use Back to reception details to return to the selected hearing."
                    : detailsHint}
            </Hint>
            {overviewId ? (
                <div className="packets-reception-overview" key={overviewId} data-drawer-no-drag="">
                    {row
                        ? renderOverview(
                              row,
                              onHearing,
                              (ref, status) => (
                                  <div
                                      className="ks-reception-details-scroll"
                                      ref={ref}
                                      data-drawer-no-drag=""
                                  >
                                      <ReceptionFacts row={row} />
                                      {status}
                                  </div>
                              ),
                              focusOverviewHeading,
                          )
                        : unresolvedDetails}
                </div>
            ) : (
                <>
                    <PanelActionBar className="ks-reception-browse" data-drawer-no-drag="">
                        <Button
                            className="ks-reception-step packets-reception-arrow"
                            aria-label="Previous"
                            aria-keyshortcuts="ArrowUp"
                            title="Previous reception (↑)"
                            disabled={!previous}
                            focusableWhenDisabled
                            onClick={previous}
                        >
                            {browseArrow}
                        </Button>
                        <Button
                            className="ks-reception-step packets-reception-arrow packets-reception-arrow-down"
                            aria-label="Next"
                            aria-keyshortcuts="ArrowDown"
                            title="Next reception (↓)"
                            disabled={!next}
                            focusableWhenDisabled
                            onClick={next}
                        >
                            {browseArrow}
                        </Button>
                        <Button
                            className="ks-reception-step packets-view-overview"
                            ref={viewOverview}
                            disabled={!row}
                            onClick={onOverview}
                        >
                            <span>Full overview</span>
                            <LucideGlyph name="arrow-up-right" />
                        </Button>
                    </PanelActionBar>
                    <div className="ks-reception-details-scroll">
                        {filterNote && <p className="ks-reception-filter-note">{filterNote}</p>}
                        {row ? <ReceptionFacts row={row} /> : unresolvedDetails}
                    </div>
                </>
            )}
        </>
    );
}

function HistogramControls({
    visible,
    onVisibilityChange,
    search,
    period,
    histogram,
    showBrushHint,
    children,
    detailsAction,
}: {
    visible: boolean;
    onVisibilityChange: (visible: boolean) => void;
    search: ReactNode;
    period: ReactNode;
    histogram: ReactNode;
    showBrushHint: boolean;
    children: ReactNode;
    detailsAction?: ReactNode;
}) {
    return (
        <Collapsible
            className="packets-histogram-controls"
            open={visible}
            onOpenChange={onVisibilityChange}
        >
            <div className="ks-traffic-context packets-toolbar">
                {search}
                {children}
                <div className="packets-toolbar-views">
                    <CollapsibleTrigger
                        className="ks-traffic-filter-toggle"
                        aria-label={visible ? "Hide histogram" : "Show histogram"}
                    >
                        Histogram
                    </CollapsibleTrigger>
                    {detailsAction}
                </div>
                {visible && period}
            </div>
            <CollapsiblePanel className="packets-histogram-panel">
                <div className="packets-histogram-body">
                    {histogram}
                    {showBrushHint && (
                        <p className="ks-traffic-brush-hint">Click or drag to select a range</p>
                    )}
                </div>
            </CollapsiblePanel>
        </Collapsible>
    );
}

function receptionCountLabel(loaded: number) {
    return `${count.format(loaded)} ${loaded === 1 ? "reception" : "receptions"} loaded`;
}

function receptionSelectionLabel(row: PacketTableRow, index: number, loaded: number) {
    if (index >= 0)
        return `Reception ${index + 1} of ${loaded}: ${row.code}, ${row.region}, ${timestamp.format(Date.parse(row.arrivedAt))}`;
}

type ResultsSurface = "workspace" | "filters" | "details";

function useReceptionResultsStatus(
    {
        resetKey,
        historyReady = true,
        paginationKey,
        isLoadingMore,
        loadedReceptions,
    }: PacketTrafficWorkspaceData,
    surface: ResultsSurface,
) {
    const progress = useRef<{
        resetKey: string;
        paginationKey?: number;
        isLoadingMore: boolean;
        loadedReceptions: number;
        filterPending: boolean;
    }>(null);
    const [announcement, setAnnouncement] = useState<{
        surface: ResultsSurface;
        count: number;
        revision: number;
    }>();

    useEffect(() => {
        const previous = progress.current;
        const filterChanged =
            previous && (previous.filterPending || previous.resetKey !== resetKey);
        progress.current = {
            resetKey,
            paginationKey,
            isLoadingMore,
            loadedReceptions,
            filterPending: !historyReady && Boolean(filterChanged),
        };
        if (!previous) return;

        // Fixtures without page keys have no live arrivals; their loading edge marks completion.
        const pageCompleted =
            paginationKey === undefined
                ? previous.isLoadingMore && !isLoadingMore
                : previous.paginationKey !== undefined && paginationKey > previous.paginationKey;
        if (
            historyReady &&
            (filterChanged || (pageCompleted && previous.loadedReceptions !== loadedReceptions))
        ) {
            setAnnouncement((last) => ({
                surface,
                count: loadedReceptions,
                revision: (last?.revision ?? 0) + 1,
            }));
        } else {
            setAnnouncement((last) => (last?.surface === surface ? last : undefined));
        }
    }, [historyReady, isLoadingMore, loadedReceptions, paginationKey, resetKey, surface]);

    return (at: ResultsSurface) => (
        <div
            className="ks-visually-hidden"
            role="status"
            aria-label="Reception results"
            aria-atomic="true"
        >
            {at === surface && announcement?.surface === at && (
                <span key={announcement.revision}>{receptionCountLabel(announcement.count)}</span>
            )}
        </div>
    );
}

export function PacketTrafficWorkspace({
    traffic,
    renderOverview,
    selection,
}: {
    traffic: PacketTrafficWorkspaceData;
    renderOverview: RenderOverview;
    selection?: {
        id?: string;
        row?: PacketTableRow;
        unresolvedDetails?: ReactNode;
        historyNavigation: number;
        onClear: () => void;
        onChange: (row: PacketTableRow, replace: boolean) => void;
    };
}) {
    const heading = useId();
    const rangeStatus = useId();
    const activeFilterStatus = useId();
    const filtersId = useId();
    const resultsHeading = useId();
    const detailsId = useId();
    const title = useId();
    const hint = useId();
    const workspace = useRef<HTMLDivElement>(null);
    const filterPanel = useRef<HTMLElement>(null);
    const filterRailBody = useRef<HTMLDivElement>(null);
    const filterDrawerBody = useRef<HTMLDivElement>(null);
    const inspector = useRef<HTMLElement>(null);
    const receptionDrawer = useRef<HTMLDivElement>(null);
    const filtersToggle = useRef<HTMLButtonElement>(null);
    const resetButton = useRef<HTMLButtonElement>(null);
    const trackResetButton = useCallback((button: HTMLButtonElement | null) => {
        const previous = resetButton.current;
        resetButton.current = button;
        if (!button && previous?.ownerDocument.activeElement === previous) {
            filtersToggle.current?.focus({ preventScroll: true });
        }
    }, []);
    const resizeFocus = useRef<{
        area: "filters" | "details" | "details-splitter" | "list";
        id?: string;
    }>(null);
    const subscribeToPageLayout = useCallback(
        (notify: () => void) =>
            subscribeToTrafficLayout(() => {
                const active = workspace.current?.ownerDocument.activeElement;
                if (active?.matches('[data-packets-resize="details"]')) {
                    resizeFocus.current = { area: "details-splitter" };
                } else if (
                    active &&
                    (active.matches('[data-packets-resize="filters"]') ||
                        filterPanel.current?.contains(active) ||
                        filtersToggle.current === active ||
                        filterDrawerBody.current
                            ?.closest('[data-slot="drawer-content"]')
                            ?.contains(active))
                ) {
                    resizeFocus.current = { area: "filters" };
                } else if (
                    active &&
                    (inspector.current?.contains(active) ||
                        active.closest(".packets-details-drawer"))
                ) {
                    resizeFocus.current = { area: "details" };
                } else if (
                    workspace.current?.contains(active ?? null) &&
                    active?.closest("[data-packet-cards-scroll], [data-packet-table-scroll]")
                ) {
                    resizeFocus.current = {
                        area: "list",
                        id: active.closest<HTMLElement>("[data-reception-id]")?.dataset.receptionId,
                    };
                }
                notify();
            }),
        [],
    );
    const layout = useSyncExternalStore(
        subscribeToPageLayout,
        trafficLayout,
        () => "compact" as const,
    );
    const inline = layout === "inspector";
    const cards = layout === "phone";
    const detailsButton = useRef<HTMLButtonElement>(null);
    const editTrigger = useRef<HTMLButtonElement>(null);
    const fromInput = useRef<HTMLInputElement>(null);
    const toInput = useRef<HTMLInputElement>(null);
    const {
        buckets,
        series,
        loadedReceptions,
        rows,
        range,
        setRange,
        referenceTime,
        histogram: histogramState,
        filterGroups,
        filterValues,
        setFilterValues,
        activeFilterCount,
        matchesReception,
        searchUnavailable,
        searchActive,
        hashQuery,
        setHashQuery,
        commitHashQuery,
        resetKey,
        historyReady = true,
    } = traffic;
    const [railVisible, setRailVisible] = useState(true);
    const [filterDrawerOpen, setFilterDrawerOpen] = useState(false);
    const [filterDrawer] = useState(() => createDrawerController());
    const filtersVisible = inline ? railVisible : filterDrawerOpen;
    const [histogramVisible, setHistogramVisible] = useState(true);
    const filterRail = inline && filtersVisible;
    const [editorOpen, setEditorOpen] = useState(false);
    const [filterValidationRevision, setFilterValidationRevision] = useState(0);
    const [edits, setEdits] = useState<Partial<HistogramRange>>({});
    const [submitted, setSubmitted] = useState(false);
    const [fixtureRow, setFixtureRow] = useState<PacketTableRow>();
    const receptionId = selection ? selection.id : fixtureRow?.id;
    const historyNavigation = selection?.historyNavigation ?? 0;
    const [presentation, setPresentation] = useState({
        receptionId,
        historyNavigation,
        dismissed: false,
        overview: false,
    });
    const overviewNavigation = useRef<string>(null);
    if (
        presentation.receptionId !== receptionId ||
        presentation.historyNavigation !== historyNavigation
    ) {
        setPresentation({
            receptionId,
            historyNavigation,
            dismissed: false,
            overview:
                presentation.historyNavigation === historyNavigation &&
                overviewNavigation.current !== null &&
                overviewNavigation.current === receptionId,
        });
    }
    useLayoutEffect(() => {
        overviewNavigation.current = null;
    }, [receptionId, historyNavigation]);
    const detailsOpener = useRef<{ id?: string; toolbar?: boolean; historyNavigation: number }>(
        null,
    );
    const detailsFocus = useRef(false);
    const selectedId = presentation.dismissed ? undefined : receptionId;
    const overviewId = presentation.overview ? selectedId : undefined;
    const appliedValues = useMemo(() => rangeValues(range), [range]);
    const values = useMemo(() => ({ ...appliedValues, ...edits }), [appliedValues, edits]);
    const fromDate = arrivalDate(values.from);
    const toDate = arrivalDate(values.to);
    const calendarDates: CalendarValue<"range"> =
        fromDate && toDate && fromDate <= toDate ? [fromDate, toDate] : null;
    const referenceMonth = formatArrivalDateTime(referenceTime, timeZone).slice(0, 7);
    const validation = useMemo(
        () => validateArrivalRange(edits, range, appliedValues),
        [edits, range, appliedValues],
    );
    const fromError = submitted ? validation.fromError : undefined;
    const toError = submitted ? validation.toError : undefined;
    const receptions = useMemo(
        () => rows.filter((row): row is PacketTableRow => !("status" in row)),
        [rows],
    );
    const receptionIndex = receptionId ? receptions.findIndex(({ id }) => id === receptionId) : -1;
    const retainedReception = receptionId
        ? (receptions[receptionIndex] ?? (selection ? selection.row : fixtureRow))
        : undefined;
    const selectedIndex = selectedId ? receptionIndex : -1;
    const selected = selectedId ? retainedReception : undefined;
    const previous = selectedIndex > 0 ? receptions[selectedIndex - 1] : undefined;
    const next = selectedIndex >= 0 ? receptions[selectedIndex + 1] : undefined;
    const outsideCurrentFilter = selected && !matchesReception(selected);
    const filterNote =
        outsideCurrentFilter && !traffic.anchorState
            ? "Outside the current filter"
            : selected && historyReady && selectedIndex < 0 && traffic.anchorState !== "probing"
              ? "Not in the loaded receptions"
              : undefined;
    // Keep the announced position fixed as live rows arrive or history is appended.
    const [announcedSelection, setAnnouncedSelection] = useState<{
        id: string;
        historyNavigation: number;
        overviewId?: string;
        label?: string;
    }>();
    const announcementContext = useRef<{ id: string; resetKey: string; excluded: boolean }>(null);
    const selectionAnnouncement =
        filterNote ??
        (announcedSelection &&
        announcedSelection.id === selectedId &&
        announcedSelection.historyNavigation === historyNavigation &&
        announcedSelection.overviewId === overviewId
            ? announcedSelection.label
            : undefined);
    const renderResultsStatus = useReceptionResultsStatus(
        traffic,
        inline ? "workspace" : filterDrawerOpen ? "filters" : selectedId ? "details" : "workspace",
    );
    const showActiveFilterCount = activeFilterCount > 0;
    const filterToggleDescription = showActiveFilterCount
        ? range
            ? `${activeFilterStatus} ${rangeStatus}`
            : activeFilterStatus
        : undefined;

    useLayoutEffect(() => {
        const target = resizeFocus.current;
        resizeFocus.current = null;
        const owner = workspace.current?.ownerDocument;
        if (!target || !owner || owner.activeElement !== owner.body) return;
        if (target.area === "filters") {
            if (inline) {
                (filterRailBody.current ?? filtersToggle.current)?.focus({ preventScroll: true });
            } else {
                // The controller-backed trigger is upgraded after the layout commit.
                const frame = window.requestAnimationFrame(() => {
                    if (owner.activeElement === owner.body)
                        filtersToggle.current?.focus({ preventScroll: true });
                });
                return () => window.cancelAnimationFrame(frame);
            }
            return;
        }
        if (target.area === "details-splitter") {
            const fallback = inline
                ? inspector.current
                : workspace.current?.querySelector<HTMLElement>(
                      "[data-packet-table-scroll], [data-packet-cards-scroll]",
                  );
            fallback?.focus({ preventScroll: true });
            return;
        }
        const replacement =
            target.area === "list"
                ? receptionReturnTarget(workspace.current, target.id)
                : inspector.current;
        replacement?.focus({ preventScroll: true });
    }, [layout, inline]);

    useLayoutEffect(() => {
        if (!inline || !filterDrawerOpen) return;
        setRailVisible(true);
        setFilterDrawerOpen(false);
    }, [inline, filterDrawerOpen]);

    useLayoutEffect(() => {
        setEditorOpen(false);
    }, [inline]);

    useLayoutEffect(() => {
        if (!detailsFocus.current) return;
        const owner = workspace.current?.ownerDocument;
        if (owner && owner.activeElement === owner.body) {
            const target = selectedId
                ? inline
                    ? inspector.current
                    : receptionDrawer.current
                : inline
                  ? receptionReturnTarget(workspace.current)
                  : null;
            target?.focus({ preventScroll: true });
        }
        if (!selectedId) detailsFocus.current = false;
    }, [inline, selectedId, selected, overviewId, selection?.unresolvedDetails]);

    useEffect(() => {
        if (!selectedId) {
            announcementContext.current = null;
            setAnnouncedSelection(undefined);
            return;
        }
        const previous = announcementContext.current;
        const sameReception = previous?.id === selectedId;
        const restoredByFilter =
            sameReception &&
            previous.excluded &&
            previous.resetKey !== resetKey &&
            historyReady &&
            !outsideCurrentFilter;
        if (outsideCurrentFilter || !sameReception || historyReady) {
            announcementContext.current = {
                id: selectedId,
                resetKey,
                excluded: Boolean(outsideCurrentFilter),
            };
        }
        if (!selected || filterNote || (overviewId && sameReception && !restoredByFilter)) return;
        setAnnouncedSelection((current) => {
            if (
                current?.id === selectedId &&
                current.historyNavigation === historyNavigation &&
                current.overviewId === overviewId &&
                !restoredByFilter
            )
                return current;
            return {
                id: selectedId,
                historyNavigation,
                overviewId,
                label: receptionSelectionLabel(selected, selectedIndex, receptions.length),
            };
        });
    }, [
        filterNote,
        historyNavigation,
        historyReady,
        outsideCurrentFilter,
        overviewId,
        receptions.length,
        resetKey,
        selected,
        selectedId,
        selectedIndex,
    ]);

    function updateDraft(bound: keyof HistogramRange, value: string) {
        setEdits((current) => ({ ...current, [bound]: value }));
    }

    function updateDraftDates(from: string, to: string) {
        setEdits((current) => {
            const draft = { ...appliedValues, ...current };
            return {
                from: withArrivalDate(draft.from, from, "00:00"),
                to: withArrivalDate(draft.to, to, "23:59:59"),
            };
        });
    }

    function resetDraft() {
        setEdits({});
        setSubmitted(false);
    }

    function applyRange(event: FormEvent<HTMLFormElement>) {
        event.preventDefault();
        if (!validation.range) {
            flushSync(() => setSubmitted(true));
            const invalid = validation.fromError ? fromInput : toInput;
            invalid.current?.focus();
            return;
        }
        if (validation.range.from === range?.from && validation.range.to === range?.to) {
            resetDraft();
            setEditorOpen(false);
        } else {
            commitRange(validation.range);
        }
    }

    function commitRange(next: HistogramRange | null) {
        setRange(next);
        resetDraft();
        setEditorOpen(false);
    }

    function clearFilters() {
        setFilterValidationRevision((revision) => revision + 1);
        if (traffic.resetFilters) traffic.resetFilters();
        else {
            for (const group of filterGroups) setFilterValues(group.key, []);
            setRange(null);
        }
        resetDraft();
        setEditorOpen(false);
    }

    function commitReception(row: PacketTableRow, replace: boolean) {
        if (selection) {
            if (row.id !== receptionId) selection.onChange(row, replace);
        } else {
            setFixtureRow(row);
        }
    }

    function selectReception(row: PacketTableRow) {
        detailsOpener.current = { id: row.id, historyNavigation };
        overviewNavigation.current = null;
        setPresentation((current) => ({ ...current, dismissed: false, overview: false }));
        commitReception(row, false);
    }

    function browseReception(row: PacketTableRow, replace: boolean) {
        commitReception(row, replace);
    }

    function reopenDetails() {
        const opener = detailsOpener.current;
        detailsOpener.current = {
            id: opener?.historyNavigation === historyNavigation ? opener.id : receptionId,
            toolbar: true,
            historyNavigation,
        };
        setPresentation((current) => ({ ...current, dismissed: false }));
    }

    function hideDetails() {
        setPresentation((current) => ({ ...current, dismissed: true }));
    }

    function clearReception() {
        if (selection) selection.onClear();
        else setFixtureRow(undefined);
    }

    function openOverview() {
        setPresentation((current) => ({ ...current, overview: true }));
    }

    function selectOverviewHearing(row: PacketTableRow) {
        overviewNavigation.current = row.id;
        commitReception(row, false);
    }

    function backToReception() {
        setPresentation((current) => ({ ...current, overview: false }));
    }

    function detailsReturnTarget() {
        const opener = detailsOpener.current;
        const currentOpener = opener?.historyNavigation === historyNavigation ? opener : null;
        const reopen = currentOpener?.toolbar ? detailsButton.current : null;
        if (reopen && !reopen.hidden) return reopen;
        return receptionReturnTarget(workspace.current, currentOpener?.id);
    }

    const trackDetailsFocus = {
        onFocusCapture: () => {
            detailsFocus.current = true;
        },
        onBlurCapture: (event: FocusEvent<HTMLElement>) => {
            if (
                event.relatedTarget instanceof Node &&
                !event.currentTarget.contains(event.relatedTarget)
            )
                detailsFocus.current = false;
        },
    };

    function closeDetails(clearSelection: boolean) {
        if (clearSelection) {
            const opener = detailsOpener.current;
            if (opener?.historyNavigation === historyNavigation) opener.toolbar = false;
        }
        const owner = inspector.current?.ownerDocument;
        if (
            owner &&
            (owner.activeElement === owner.body || inspector.current?.contains(owner.activeElement))
        ) {
            const target = detailsReturnTarget();
            target?.focus({ preventScroll: target.hasAttribute("data-reception-id") });
        }
        if (clearSelection) clearReception();
        else hideDetails();
    }

    function onDetailsKeys(event: KeyboardEvent<HTMLElement>) {
        if (!selectedId || !isPlainKey(event)) return;
        if (
            event.key === " " &&
            (event.target === event.currentTarget ||
                (event.target instanceof HTMLElement && event.target.id === title))
        ) {
            event.preventDefault();
            if (!event.repeat) closeDetails(false);
            return;
        }
        if (inline && event.key === "Escape" && !isOpenTooltipTrigger(event.target)) {
            event.preventDefault();
            closeDetails(false);
            return;
        }
        if (overviewId) return;
        const row =
            event.key === "ArrowUp" ? previous : event.key === "ArrowDown" ? next : undefined;
        if (row) {
            event.preventDefault();
            browseReception(row, true);
        }
    }

    function onReceptionSpace(event: KeyboardEvent<HTMLDivElement>) {
        if (
            !inline ||
            !selectedId ||
            event.key !== " " ||
            !isPlainKey(event) ||
            !(event.target instanceof HTMLTableRowElement) ||
            event.target.dataset.receptionId !== selectedId
        )
            return;
        event.preventDefault();
        if (!event.repeat) hideDetails();
    }

    function onListKeys(event: KeyboardEvent<HTMLDivElement>) {
        if (
            !inline ||
            !selectedId ||
            event.key !== "Escape" ||
            !isPlainKey(event) ||
            isOpenTooltipTrigger(event.target)
        )
            return;
        if (
            !(event.target instanceof Element) ||
            !event.target.closest("[data-packet-table-scroll]")
        )
            return;
        event.preventDefault();
        hideDetails();
    }

    const filterIcon = (
        <svg
            aria-hidden="true"
            focusable="false"
            viewBox="0 0 16 16"
            fill="none"
            stroke="currentColor"
            strokeWidth="1.25"
            strokeLinecap="round"
            strokeLinejoin="round"
        >
            <rect x="1.5" y="2.5" width="13" height="11" rx="2" />
            <path d="M5.5 2.5v11" />
            <path d={filtersVisible ? "m10.5 6-2 2 2 2" : "m8.5 6 2 2-2 2"} />
        </svg>
    );
    const filterToggleLabel = (
        <>
            {filterIcon} Filters
            {showActiveFilterCount && (
                <span className="packets-filter-count" aria-hidden="true">
                    {count.format(activeFilterCount)}
                </span>
            )}
        </>
    );
    const filterToggle = inline ? (
        <Button
            className="ks-traffic-filter-toggle"
            ref={filtersToggle}
            aria-expanded={filtersVisible}
            aria-label={filtersVisible ? "Hide filters" : "Show filters"}
            aria-controls={filtersVisible ? filtersId : undefined}
            aria-describedby={filterToggleDescription}
            onClick={() => {
                setRailVisible(!railVisible);
                if (railVisible) {
                    setEditorOpen(false);
                    resetDraft();
                }
            }}
        >
            {filterToggleLabel}
        </Button>
    ) : (
        <DrawerTrigger
            controller={filterDrawer}
            className="ks-traffic-filter-toggle"
            ref={filtersToggle}
            aria-label="Show filters"
            aria-describedby={filterToggleDescription}
        >
            {filterToggleLabel}
        </DrawerTrigger>
    );

    const packetSearch = (
        <InputGroup className="ks-traffic-hash-control">
            <svg
                aria-hidden="true"
                focusable="false"
                viewBox="0 0 16 16"
                fill="none"
                stroke="currentColor"
                strokeWidth="1.5"
                strokeLinecap="round"
            >
                <circle cx="7" cy="7" r="4.25" />
                <path d="m10.25 10.25 3 3" />
            </svg>
            <Input
                type="search"
                placeholder={
                    commitHashQuery
                        ? "Search code, key, name, or message…"
                        : "Search packet by code…"
                }
                value={hashQuery}
                onValueChange={setHashQuery}
                onInput={(event) => event.currentTarget.setCustomValidity("")}
                onKeyDown={(event) => {
                    if (!commitHashQuery || event.key !== "Enter" || event.nativeEvent.isComposing)
                        return;
                    event.preventDefault();
                    event.stopPropagation();
                    const input = event.currentTarget;
                    input.setCustomValidity("");
                    try {
                        commitHashQuery(input.value);
                    } catch (error) {
                        input.setCustomValidity(
                            error instanceof Error ? error.message : "Invalid search.",
                        );
                        input.reportValidity();
                    }
                }}
                autoComplete="off"
                autoCapitalize="none"
                spellCheck={false}
            />
            <InputClear
                className="ks-traffic-search-clear"
                aria-label={commitHashQuery ? "Clear packet search" : "Clear packet code search"}
            >
                {closeIcon}
            </InputClear>
        </InputGroup>
    );

    const filterFields = (
        <>
            <div className="ks-arrival-filter">
                <div className="ks-arrival-field packets-arrival-field">
                    <Popover
                        presentation="auto"
                        open={editorOpen}
                        onOpenChange={(open, { reason }) => {
                            setEditorOpen(open);
                            if (
                                !open &&
                                (reason === "close-press" ||
                                    reason === "escape-key" ||
                                    reason === "trigger-press")
                            )
                                resetDraft();
                        }}
                    >
                        <PopoverTrigger className="ks-arrival-trigger" ref={editTrigger}>
                            <span className="ks-arrival-label">
                                <svg
                                    className="packets-arrival-edit-icon"
                                    aria-hidden="true"
                                    focusable="false"
                                    viewBox="0 0 24 24"
                                    fill="none"
                                    stroke="currentColor"
                                    strokeWidth="2"
                                    strokeLinecap="round"
                                    strokeLinejoin="round"
                                >
                                    <rect x="3" y="5" width="18" height="16" rx="2" />
                                    <path d="M8 3v4m8-4v4M3 10h18m-12 5h6" />
                                </svg>
                                <span className="packets-arrival-caption">
                                    <span className="ks-visually-hidden">Edit </span>Arrival time{" "}
                                    <span className="packets-arrival-zone">· {timeZoneLabel}</span>
                                </span>
                            </span>
                            <ArrivalRangeSummary range={range} />
                        </PopoverTrigger>
                        <PopoverContent
                            className="ks-arrival-editor"
                            align="start"
                            side={filterRail ? "end" : "bottom"}
                            sideOffset={5}
                            collisionPadding={8}
                            initialFocus={() => fromInput.current}
                        >
                            <PopoverTitle>Arrival time</PopoverTitle>
                            <PopoverDescription className="ks-arrival-note">
                                {timeZone} · YYYY-MM-DD HH:mm (24-hour; seconds optional). The
                                calendar fills missing times. You can edit them.
                            </PopoverDescription>
                            <form className="ks-arrival-form" onSubmit={applyRange} noValidate>
                                <Field
                                    name="from"
                                    className="ks-arrival-bound"
                                    invalid={fromError ? true : undefined}
                                >
                                    <FieldLabel>From</FieldLabel>
                                    <Input
                                        ref={fromInput}
                                        required
                                        spellCheck={false}
                                        autoComplete="off"
                                        value={values.from}
                                        onValueChange={(value) => updateDraft("from", value)}
                                    />
                                    {fromError && (
                                        <FieldError className="ks-arrival-error" match>
                                            {fromError}
                                        </FieldError>
                                    )}
                                </Field>
                                <Field
                                    name="to"
                                    className="ks-arrival-bound"
                                    invalid={toError ? true : undefined}
                                >
                                    <FieldLabel>To</FieldLabel>
                                    <Input
                                        ref={toInput}
                                        required
                                        spellCheck={false}
                                        autoComplete="off"
                                        value={values.to}
                                        onValueChange={(value) => updateDraft("to", value)}
                                    />
                                    <FieldDescription className="ks-arrival-note">
                                        Receptions at the To time are excluded.
                                    </FieldDescription>
                                    {toError && (
                                        <FieldError className="ks-arrival-error" match>
                                            {toError}
                                        </FieldError>
                                    )}
                                </Field>
                                <ArrivalCalendar
                                    dates={calendarDates}
                                    month={(fromDate ?? toDate)?.slice(0, 7) ?? referenceMonth}
                                    onDatesChange={updateDraftDates}
                                />
                                <div className="ks-arrival-actions">
                                    <PopoverClose className="ks-traffic-clear">Cancel</PopoverClose>
                                    <Button className="ks-arrival-apply" type="submit">
                                        Apply range
                                    </Button>
                                </div>
                            </form>
                        </PopoverContent>
                    </Popover>
                    <Button
                        className="ks-arrival-clear"
                        aria-label="Clear arrival time"
                        disabled={!range}
                        onClick={() => {
                            commitRange(null);
                            editTrigger.current?.focus();
                        }}
                    >
                        {closeIcon}
                    </Button>
                </div>
            </div>
            {filterGroups.map((group) => (
                <TrafficFilterSection
                    key={group.key}
                    group={group}
                    values={filterValues[group.key] ?? []}
                    onValuesChange={(values) => setFilterValues(group.key, values)}
                    validationRevision={filterValidationRevision}
                />
            ))}
        </>
    );

    const period = histogramState && !range && (
        <div className="packets-toolbar-period">
            <div role="group" aria-label="Histogram period" className="packets-histogram-presets">
                {histogramPeriods.map(({ value, label }) => (
                    <Button
                        key={value}
                        className="ks-traffic-filter-toggle"
                        aria-label={label}
                        aria-pressed={value === histogramState.preset}
                        onClick={() => histogramState.setPreset(value)}
                    >
                        {label.slice(5)}
                    </Button>
                ))}
            </div>
            <div className="packets-period-select">
                <Select<PacketHistogramPreset>
                    items={histogramPeriods}
                    value={histogramState.preset}
                    onValueChange={(value) => {
                        if (value) histogramState.setPreset(value);
                    }}
                >
                    <SelectLabel className="ks-visually-hidden">Histogram period</SelectLabel>
                    <SelectTrigger className="ks-traffic-filter-toggle">
                        <SelectValue />
                        <svg
                            aria-hidden="true"
                            viewBox="0 0 16 16"
                            fill="none"
                            stroke="currentColor"
                            strokeWidth="1.5"
                        >
                            <path d="m4 6 4 4 4-4" />
                        </svg>
                    </SelectTrigger>
                    <SelectContent className="packets-period-options" align="end" sideOffset={4}>
                        {histogramPeriods.map(({ value, label }) => (
                            <SelectItem key={value} value={value}>
                                {label}
                            </SelectItem>
                        ))}
                    </SelectContent>
                </Select>
            </div>
        </div>
    );

    const histogram = (
        <>
            {searchActive && (
                <p className="ks-traffic-brush-hint">Histogram is not filtered by packet search.</p>
            )}
            <TimeHistogram
                buckets={buckets}
                series={series}
                measure={
                    histogramState ? "Receptions over time" : "All sample receptions over time"
                }
                unit="receptions"
                timeZone={timeZone}
                timeZoneLabel={timeZoneLabel}
                floatingInspection
                sampledAt={histogramState?.sampledAt}
                loading={histogramState?.loading}
                emptyContent={histogramState?.failed ? null : undefined}
                draftRange={
                    editorOpen && (edits.from !== undefined || edits.to !== undefined)
                        ? validation.range
                        : null
                }
                appliedRange={range}
                onRangeZoom={commitRange}
                renderRangeSummary={(selection) => <RangeSummary range={selection} />}
                rangeFocusFallback={() => editTrigger.current ?? filtersToggle.current}
            />
            {histogramState?.failed && (
                <div className="packets-histogram-error">
                    <span role="status">Histogram could not be loaded.</span>
                    <Button
                        className="ks-traffic-filter-toggle"
                        disabled={!histogramState.canRetry}
                        onClick={histogramState.retry}
                    >
                        Retry histogram
                    </Button>
                </div>
            )}
        </>
    );

    const detailsAction = receptionId && (
        <Button
            className="ks-traffic-filter-toggle packets-details-reopen"
            ref={detailsButton}
            aria-haspopup={inline ? undefined : "dialog"}
            aria-expanded={Boolean(selectedId)}
            aria-controls={selectedId ? detailsId : undefined}
            onClick={selectedId ? hideDetails : reopenDetails}
        >
            {selectedId ? "Hide details" : "Show details"}
            <svg
                aria-hidden="true"
                focusable="false"
                viewBox="0 0 16 16"
                fill="none"
                stroke="currentColor"
                strokeWidth="1.25"
                strokeLinecap="round"
                strokeLinejoin="round"
            >
                <rect x="1.5" y="2.5" width="13" height="11" rx="2" />
                <path
                    d={selectedId ? "M10.5 2.5v11M5.5 6l2 2-2 2" : "M10.5 2.5v11M7.5 6l-2 2 2 2"}
                />
            </svg>
        </Button>
    );

    const pageFilterRail = filterRail ? (
        <Panel
            className="packets-filter-rail"
            id={filtersId}
            ref={filterPanel}
            aria-labelledby={`${filtersId}-heading`}
        >
            <PanelHeader title={<h3 id={`${filtersId}-heading`}>Packet filters</h3>} />
            <div
                className="packets-panel-scroll packets-filter-scroll"
                ref={filterRailBody}
                tabIndex={0}
                role="group"
                aria-label="Filter options"
            >
                {filterFields}
            </div>
        </Panel>
    ) : undefined;

    const pageFilterDrawer = !inline && (
        <Drawer
            controller={filterDrawer}
            side="left"
            modal
            closeOnOutsidePress
            physics={packetsDrawerPhysics}
            open={filterDrawerOpen}
            onOpenChange={(open) => {
                setFilterDrawerOpen(open);
                if (!open) {
                    setEditorOpen(false);
                    resetDraft();
                }
            }}
        >
            <DrawerBackdrop className="ks-reception-drawer-backdrop" />
            <DrawerContent
                className="ks-reception-details ks-reception-drawer packets-drawer packets-filters-drawer"
                render={<Panel />}
                initialFocus="content"
                finalFocus={() => filtersToggle.current}
            >
                <PanelHeader
                    title={<DrawerTitle>Packet filters</DrawerTitle>}
                    trailing={
                        <DrawerClose
                            className="ks-reception-header-action"
                            aria-label="Close filters"
                            data-drawer-no-drag=""
                        >
                            {closeIcon}
                        </DrawerClose>
                    }
                />
                {renderResultsStatus("filters")}
                <div
                    className="packets-panel-scroll packets-drawer-scroll"
                    ref={filterDrawerBody}
                    data-drawer-no-drag=""
                >
                    {filterFields}
                </div>
            </DrawerContent>
        </Drawer>
    );

    const receptionList = (
        <div className="ks-traffic-list" onKeyDownCapture={onReceptionSpace} onKeyDown={onListKeys}>
            <div className="ks-traffic-overview">
                <HistogramControls
                    visible={histogramVisible}
                    onVisibilityChange={setHistogramVisible}
                    search={
                        <Field
                            name="packetCode"
                            className="packets-search-field"
                            disabled={searchUnavailable}
                        >
                            <FieldLabel className="ks-visually-hidden">
                                {commitHashQuery
                                    ? "Search packets by code, public key, name, or message. Press Enter to search."
                                    : "Search by packet code"}
                            </FieldLabel>
                            {packetSearch}
                        </Field>
                    }
                    period={period}
                    histogram={histogram}
                    showBrushHint={!histogramState}
                    detailsAction={detailsAction}
                >
                    <div className="packets-toolbar-filters">
                        {filterToggle}
                        {showActiveFilterCount && (
                            <Button
                                className="ks-traffic-clear"
                                ref={trackResetButton}
                                onClick={clearFilters}
                            >
                                Clear filters
                            </Button>
                        )}
                    </div>
                    {showActiveFilterCount && (
                        <span id={activeFilterStatus} hidden>
                            {count.format(activeFilterCount)} active{" "}
                            {activeFilterCount === 1 ? "filter" : "filters"}
                        </span>
                    )}
                    <p className="ks-visually-hidden" role="status" aria-label="Active time range">
                        <span id={rangeStatus}>
                            {range ? <RangeSummary range={range} /> : "All times"}
                        </span>
                    </p>
                </HistogramControls>
            </div>
            <h2 className="ks-visually-hidden" id={resultsHeading}>
                Packet receptions
            </h2>
            <p className="packets-results-count ks-traffic-count">
                {receptionCountLabel(loadedReceptions)}
            </p>
            <PacketTrafficReceptions
                traffic={traffic}
                selectedId={receptionId}
                onActivate={selectReception}
                heading={cards ? resultsHeading : undefined}
                opensDialog={!inline}
                passiveCells
                preserveScroll
                onNavigate={inline && selectedId ? (row) => browseReception(row, true) : undefined}
                selectionControls={inline && selectedId ? detailsId : undefined}
            />
        </div>
    );

    const receptionDetails = (
        <ReceptionDetails
            drawer={!inline}
            open={Boolean(selectedId)}
            title={title}
            hint={hint}
            row={selected}
            filterNote={filterNote}
            previous={previous && (() => browseReception(previous, false))}
            next={next && (() => browseReception(next, false))}
            overviewId={overviewId}
            unresolvedDetails={selection?.unresolvedDetails}
            renderOverview={renderOverview}
            onOverview={openOverview}
            onHearing={selectOverviewHearing}
            onBack={backToReception}
            hide={() => closeDetails(false)}
            close={() => closeDetails(true)}
        />
    );
    const selectedReceptionStatus = (
        <div
            className="ks-visually-hidden"
            role="status"
            aria-label="Selected reception"
            aria-atomic="true"
        >
            {selectionAnnouncement && (
                <span key={overviewId && !filterNote ? `overview:${overviewId}` : selectedId}>
                    {selectionAnnouncement}
                </span>
            )}
        </div>
    );

    const receptionInspector =
        inline && selectedId ? (
            <Panel
                className="ks-reception-details ks-reception-inspector"
                id={detailsId}
                ref={inspector}
                tabIndex={-1}
                aria-label={overviewId ? "Reception inspector" : undefined}
                aria-labelledby={overviewId ? undefined : title}
                aria-describedby={hint}
                onKeyDown={onDetailsKeys}
                {...trackDetailsFocus}
            >
                {receptionDetails}
            </Panel>
        ) : undefined;

    return (
        <section className="ks-packet-traffic" aria-labelledby={heading}>
            <h2 className="ks-visually-hidden" id={heading}>
                Packet traffic
            </h2>
            <PacketSplitLayout filters={pageFilterRail} details={receptionInspector}>
                <div className="ks-traffic-workspace" ref={workspace}>
                    {receptionList}
                </div>
            </PacketSplitLayout>
            {pageFilterDrawer}
            {inline && selectedReceptionStatus}
            {renderResultsStatus("workspace")}
            {!inline && (
                <Drawer
                    side="right"
                    modal
                    closeOnOutsidePress
                    physics={packetsDrawerPhysics}
                    open={Boolean(selectedId)}
                    onOpenChange={(open, { returnValue }) => {
                        if (!open) closeDetails(returnValue === "clear-reception");
                    }}
                >
                    <DrawerBackdrop className="ks-reception-drawer-backdrop" />
                    <DrawerContent
                        className="ks-reception-details ks-reception-drawer packets-drawer packets-details-drawer"
                        id={detailsId}
                        render={<Panel />}
                        ref={receptionDrawer}
                        initialFocus="content"
                        finalFocus={detailsReturnTarget}
                        onKeyDown={onDetailsKeys}
                        {...trackDetailsFocus}
                    >
                        {renderResultsStatus("details")}
                        {selectedReceptionStatus}
                        {receptionDetails}
                    </DrawerContent>
                </Drawer>
            )}
        </section>
    );
}

function isPlainKey(event: KeyboardEvent<HTMLElement>) {
    return (
        !event.defaultPrevented &&
        !event.altKey &&
        !event.ctrlKey &&
        !event.metaKey &&
        !event.shiftKey
    );
}

function isOpenTooltipTrigger(target: EventTarget) {
    return (
        target instanceof Element &&
        target.closest('[data-slot="tooltip-trigger"][data-open]') !== null
    );
}
