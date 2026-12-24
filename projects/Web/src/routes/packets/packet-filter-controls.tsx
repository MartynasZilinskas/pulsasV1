"use client";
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
    DrawerTitle,
    DrawerTrigger,
    createDrawerController,
} from "@ui-sdk/react/drawer";
import { Field, FieldDescription, FieldError, FieldLabel } from "@ui-sdk/react/field";
import { Input } from "@ui-sdk/react/input";
import {
    Popover,
    PopoverClose,
    PopoverContent,
    PopoverDescription,
    PopoverTitle,
    PopoverTrigger,
} from "@ui-sdk/react/popover";
import {
    useCallback,
    useId,
    useLayoutEffect,
    useMemo,
    useRef,
    useState,
    type FormEvent,
    type ReactNode,
    type RefObject,
} from "react";
import { flushSync } from "react-dom";
import { PacketTypeBadge, type PacketTypeCode } from "../../components/packets/packet-type-badge";
import { Panel, PanelHeader } from "../../components/ui/panel";
import { SearchableMultiSelect } from "../../components/ui/searchable-multi-select";
import type { HistogramRange } from "../../components/ui/time-histogram";
import {
    trafficTimeZone as timeZone,
    trafficTimeZoneLabel as timeZoneLabel,
} from "./packet-traffic-receptions";
import {
    formatArrivalDateTime,
    isIncreasingArrivalRange,
    parseArrivalTime,
    withArrivalDate,
} from "./arrival-time-range";
import type { TrafficFilterGroup } from "./use-packet-traffic";

export type PacketFilterData = {
    forwarding?: { name: string; kind: string; scopeKey?: string; clear: () => void };
    range: HistogramRange | null;
    setRange: (range: HistogramRange | null) => void;
    filterGroups: readonly TrafficFilterGroup[];
    filterValues: Readonly<Record<TrafficFilterGroup["key"], readonly string[]>>;
    setFilterValues: (key: TrafficFilterGroup["key"], values: readonly string[]) => false | void;
    activeFilterCount: number;
    resetFilters?: () => void;
};

const count = new Intl.NumberFormat();
const offsetFormatter = new Intl.DateTimeFormat("en", { timeZone, timeZoneName: "shortOffset" });
export const packetsDrawerPhysics = { response: 0.07 };
export const closeIcon = (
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

export function RangeSummary({ range }: { range: HistogramRange }) {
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

export function usePacketFilterControls(
    filters: PacketFilterData,
    referenceTime: string,
    {
        layout,
        hideIcon = false,
        open,
        setOpen,
        status,
        triggerRef,
        drawerBodyRef,
        railId,
    }: {
        layout: "inline" | "compact" | "map";
        hideIcon?: boolean;
        open: boolean;
        setOpen: (open: boolean) => void;
        status?: ReactNode;
        triggerRef?: RefObject<HTMLButtonElement | null>;
        drawerBodyRef?: RefObject<HTMLDivElement | null>;
        railId?: string;
    },
) {
    const inline = layout === "inline";
    const onMap = layout === "map";
    const {
        range,
        setRange,
        forwarding,
        filterGroups,
        filterValues,
        setFilterValues,
        activeFilterCount,
    } = filters;
    const rangeStatus = useId();
    const activeFilterStatus = useId();
    const editTrigger = useRef<HTMLButtonElement>(null);
    const fromInput = useRef<HTMLInputElement>(null);
    const toInput = useRef<HTMLInputElement>(null);
    const localTrigger = useRef<HTMLButtonElement>(null);
    const filtersToggle = triggerRef ?? localTrigger;
    const resetButton = useRef<HTMLButtonElement>(null);
    const trackResetButton = useCallback(
        (button: HTMLButtonElement | null) => {
            const previous = resetButton.current;
            resetButton.current = button;
            if (!button && previous?.ownerDocument.activeElement === previous) {
                (onMap ? editTrigger : filtersToggle).current?.focus({ preventScroll: true });
            }
        },
        [onMap, filtersToggle],
    );
    const [railVisible, setRailVisible] = useState(true);
    const [filterDrawer] = useState(() => createDrawerController());
    const filtersVisible = inline ? railVisible : open;
    const [editorOpen, setEditorOpen] = useState(false);
    const [filterValidationRevision, setFilterValidationRevision] = useState(0);
    const [edits, setEdits] = useState<Partial<HistogramRange>>({});
    const [submitted, setSubmitted] = useState(false);
    const appliedValues = useMemo(() => rangeValues(range), [range]);
    const values = useMemo(() => ({ ...appliedValues, ...edits }), [appliedValues, edits]);
    const fromDate = arrivalDate(values.from);
    const toDate = arrivalDate(values.to);
    const calendarDates: CalendarValue<"range"> =
        fromDate && toDate && fromDate <= toDate ? [fromDate, toDate] : null;
    const validation = useMemo(
        () => validateArrivalRange(edits, range, appliedValues),
        [edits, range, appliedValues],
    );
    const fromError = submitted ? validation.fromError : undefined;
    const toError = submitted ? validation.toError : undefined;
    const showActiveFilterCount = activeFilterCount > 0;
    const filterToggleDescription = showActiveFilterCount
        ? range
            ? `${activeFilterStatus} ${rangeStatus}`
            : activeFilterStatus
        : undefined;

    useLayoutEffect(() => {
        if (!inline || !open) return;
        setRailVisible(true);
        setOpen(false);
    }, [inline, open, setOpen]);

    useLayoutEffect(() => {
        if (onMap && !open) {
            setEditorOpen(false);
            resetDraft();
        }
    }, [onMap, open]);

    useLayoutEffect(() => {
        setEditorOpen(false);
    }, [inline]);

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
        if (filters.resetFilters) filters.resetFilters();
        else {
            for (const group of filterGroups) setFilterValues(group.key, []);
            setRange(null);
        }
        resetDraft();
        setEditorOpen(false);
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
            {!hideIcon && filterIcon} Filters
            {showActiveFilterCount && (
                <span className="packets-filter-count" aria-hidden="true">
                    {count.format(activeFilterCount)}
                </span>
            )}
        </>
    );
    const filterToggle =
        inline || onMap ? (
            <Button
                className="ks-traffic-filter-toggle"
                ref={filtersToggle}
                aria-expanded={filtersVisible}
                aria-label={filtersVisible ? "Hide filters" : "Show filters"}
                aria-controls={filtersVisible ? railId : undefined}
                aria-describedby={filterToggleDescription}
                onClick={() => {
                    if (onMap) {
                        setOpen(!open);
                        return;
                    }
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

    const reset = showActiveFilterCount && (
        <Button className="ks-traffic-clear" ref={trackResetButton} onClick={clearFilters}>
            Clear filters
        </Button>
    );
    const toolbar = (
        <>
            <div className="packets-toolbar-filters">
                {filterToggle}
                {!onMap && reset}
            </div>
            {showActiveFilterCount && (
                <span id={activeFilterStatus} hidden>
                    {count.format(activeFilterCount)} active{" "}
                    {activeFilterCount === 1 ? "filter" : "filters"}
                </span>
            )}
            <p className="ks-visually-hidden" role="status" aria-label="Active time range">
                <span id={rangeStatus}>{range ? <RangeSummary range={range} /> : "All times"}</span>
            </p>
        </>
    );
    const forwardingSummary = forwarding && (
        <span>
            Forwarded by{" "}
            <strong>
                <bdi>{forwarding.name}</bdi>
            </strong>{" "}
            · {forwarding.kind}
            {forwarding.scopeKey && (
                <>
                    {" "}
                    · Scope: <bdi>{forwarding.scopeKey}</bdi>
                </>
            )}
        </span>
    );
    const filterFields = (!onMap || filtersVisible) && (
        <>
            {forwarding && (
                <div className="packets-forwarding-filter">
                    {forwardingSummary}
                    <span>Forwarding requires an arrival range.</span>
                    <Button
                        className="ks-traffic-clear"
                        onClick={() => {
                            forwarding.clear();
                            editTrigger.current?.focus();
                        }}
                    >
                        Clear forwarding filter
                    </Button>
                </div>
            )}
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
                            side={inline || onMap ? "end" : "bottom"}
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
                                    month={
                                        (fromDate ?? toDate)?.slice(0, 7) ??
                                        formatArrivalDateTime(referenceTime, timeZone).slice(0, 7)
                                    }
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
                        disabled={!range || !!forwarding}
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

    const pageFilterDrawer = layout === "compact" && (
        <Drawer
            controller={filterDrawer}
            side="left"
            modal
            closeOnOutsidePress
            physics={packetsDrawerPhysics}
            open={open}
            onOpenChange={(next) => {
                setOpen(next);
                if (!next) {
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
                {status}
                <div
                    className="packets-panel-scroll packets-drawer-scroll"
                    ref={drawerBodyRef}
                    data-drawer-no-drag=""
                >
                    {filterFields}
                </div>
            </DrawerContent>
        </Drawer>
    );
    return {
        toolbar,
        forwardingSummary: !filtersVisible && forwardingSummary,
        railFields: (inline || onMap) && filtersVisible ? filterFields : null,
        reset,
        drawer: pageFilterDrawer,
        draftRange:
            editorOpen && (edits.from !== undefined || edits.to !== undefined)
                ? validation.range
                : null,
        commitRange,
        rangeFocusFallback: () => editTrigger.current ?? filtersToggle.current,
    };
}
