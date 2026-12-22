import { Button } from "@ui-sdk/react/button";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import {
    Drawer,
    DrawerBackdrop,
    DrawerClose,
    DrawerContent,
    DrawerDescription,
    DrawerTitle,
} from "@ui-sdk/react/drawer";
import { Field, FieldLabel } from "@ui-sdk/react/field";
import { Input, InputClear, InputGroup } from "@ui-sdk/react/input";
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
    type KeyboardEvent,
    type ReactNode,
    type Ref,
} from "react";
import { useStore } from "zustand";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { CopyButton, NodeOverview } from "../nodes/node-overview";
import { NodeHint } from "../nodes/node-hint";
import { ReceptionFacts } from "../../components/packets/reception-facts";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { PacketViewSwitch } from "../../components/packets/packet-view-switch";
import { Panel, PanelActionBar, PanelHeader } from "../../components/ui/panel";
import {
    TimeHistogram,
    type HistogramBucket,
    type HistogramSeries,
} from "../../components/ui/time-histogram";
import { createTimestampFormatter } from "../../components/ui/timestamp-format";
import { PacketSplitLayout } from "./packet-split-layout";
import type { ReceptionPreview } from "./packet-overview";
import { GroupRefresh } from "./group-overview";
import {
    PacketTrafficReceptions,
    trafficTimeZone as timeZone,
    trafficTimeZoneLabel as timeZoneLabel,
    type TrafficList,
} from "./packet-traffic-receptions";
import {
    closeIcon,
    packetsDrawerPhysics,
    RangeSummary,
    usePacketFilterControls,
    type PacketFilterData,
} from "./packet-filter-controls";
import { packetHistogramPresets, type PacketHistogramPreset } from "./use-packet-histogram";
import "./packet-traffic-workspace.css";

const count = new Intl.NumberFormat();
const histogramPeriods = (Object.keys(packetHistogramPresets) as PacketHistogramPreset[]).map(
    (value) => ({ value, label: packetHistogramPresets[value] }),
);
const timestamp = createTimestampFormatter(timeZone);
const inlineDetailsQuery = "(min-width: 64rem)";
const phoneQuery = "(width < 48rem)";
const detailsTitle = "Reception details";
const detailsHint = "Use the Up and Down arrow keys to browse loaded receptions.";

export type PacketTrafficWorkspaceData = TrafficList &
    PacketFilterData & {
        setMode?: (mode: "groups" | "receptions") => void;
        modeCheck?: { failed: boolean; retry: () => void; cancel: () => void };
        retryRefresh?: () => void;
        previousView?: {
            list: TrafficList & { loadedReceptions: number };
            selectedId?: string;
        };
        previousHistogram?: {
            mode: "groups" | "receptions";
            buckets: readonly HistogramBucket[];
            sampledAt?: string;
        };
        buckets: readonly HistogramBucket[];
        series: readonly HistogramSeries[];
        loadedReceptions: number;
        histogram?: {
            preset: PacketHistogramPreset;
            setPreset: (preset: PacketHistogramPreset) => void;
            sampledAt?: string;
            loading: boolean;
            failed: boolean;
            canRetry: boolean;
            retry: () => void;
        };
        matchesReception: (row: PacketTableRow) => boolean;
        searchUnavailable?: boolean;
        searchActive?: boolean;
        hashQuery: string;
        setHashQuery: (query: string) => void;
        commitHashQuery?: (query: string) => void;
    };

type RenderOverview = (
    row: PacketTableRow,
    onHearing: (row: PacketTableRow) => void,
    fallback: (ref: Ref<HTMLDivElement>, status?: ReactNode) => ReactNode,
    onFallbackFocusLost: () => void,
    onInspectNode: (nodeId: string, hopId: string) => void,
) => ReactNode;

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
const browseSpinner = <span className="packets-path-spinner" aria-hidden="true" />;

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

type NodeInspection = { nodeId: string; hopId: string };
type PathReception = ReceptionPreview & { pathKey: string };

type ReceptionBrowse = {
    previous?: () => void;
    next?: () => void;
    position?: string;
    loading?: boolean;
    direction?: "previous" | "next";
    retry?: () => void;
    loadMore?: () => void;
};

function CandidateOverview({
    nodeId,
    onSelect,
    onBack,
    close,
    hide,
}: {
    nodeId: string;
    onSelect: (id: string) => void;
    onBack: () => void;
    close?: () => void;
    hide: () => void;
}) {
    const node = useStore(nodeRegistryStore, (state) => state.nodesById.get(nodeId));
    const Hide = close ? Button : DrawerClose;
    return (
        <NodeOverview
            nodeId={nodeId}
            node={node}
            onSelect={onSelect}
            close={close}
            receptionActions={{
                back: (
                    <Button
                        className="node-icon packets-reception-back"
                        aria-label="Back to reception"
                        title="Back to reception"
                        data-drawer-no-drag=""
                        onClick={onBack}
                    >
                        {browseArrow}
                    </Button>
                ),
                hide: (
                    <Hide
                        className="node-icon"
                        aria-label="Hide details"
                        title="Hide details"
                        data-drawer-no-drag=""
                        onClick={close ? hide : undefined}
                    >
                        {minimizeIcon}
                    </Hide>
                ),
            }}
        />
    );
}

function ReceptionDetails({
    drawer,
    groups,
    detailReception,
    inspectedReceptionId,
    receptionPreview,
    groupId,
    now,
    onInspectNode,
    open,
    title,
    hint,
    row,
    filterNote,
    browse,
    groupOverviewRef,
    unresolvedDetails,
    renderOverview,
    onHearing,
    onBack,
    hide,
    close,
}: {
    drawer: boolean;
    groups: boolean;
    detailReception?: boolean;
    inspectedReceptionId?: string;
    receptionPreview?: PathReception;
    groupId?: string;
    now: string;
    onInspectNode: (nodeId: string, hopId: string) => void;
    open: boolean;
    title: string;
    hint: string;
    row?: PacketTableRow;
    filterNote?: string;
    browse: ReceptionBrowse;
    groupOverviewRef: Ref<HTMLDivElement>;
    unresolvedDetails?: ReactNode;
    renderOverview: RenderOverview;
    onHearing: (row: PacketTableRow) => void;
    onBack: () => void;
    hide: () => void;
    close: () => void;
}) {
    const Title = drawer ? DrawerTitle : "h3";
    const Hint = drawer ? DrawerDescription : "p";
    const HeaderAction = drawer ? DrawerClose : Button;
    const groupOverview = groups && !detailReception && Boolean(groupId || row?.group);
    const loadingPrevious = browse.loading && browse.direction === "previous";
    const loadingNext = browse.loading && browse.direction === "next";
    const browseTarget = detailReception
        ? "reception on this path"
        : groups
          ? "result"
          : "reception";
    const hideAction = (
        <HeaderAction
            className="ks-reception-header-action"
            aria-label="Hide details"
            title={groupOverview ? "Hide details" : undefined}
            onClick={drawer ? undefined : hide}
        >
            {minimizeIcon}
        </HeaderAction>
    );
    const closeAction = (
        <HeaderAction
            className="ks-reception-header-action"
            aria-label={groupOverview ? "Close group overview" : "Close reception details"}
            onClick={drawer ? undefined : close}
            value={drawer ? "clear-reception" : undefined}
        >
            {closeIcon}
        </HeaderAction>
    );
    const previousDetailReception = useRef(detailReception);
    const pathKey = receptionPreview?.pathKey;
    const pathScroll = useRef<{ groupId: string; pathKey: string; top: number }>(null);
    const receptionOverviewRef = useCallback(
        (container: HTMLDivElement | null) => {
            const previous = pathScroll.current;
            pathScroll.current = null;
            if (!container || !groupId || !pathKey) return;
            // The first overview can replace a preview after the container ref attaches.
            const overview = () =>
                container.querySelector<HTMLElement>("[data-overview-reception]");
            if (previous?.groupId === groupId && previous.pathKey === pathKey && previous.top) {
                const element = overview();
                if (element) {
                    element.style.setProperty("--path-scroll-top", `${previous.top}px`);
                    element.scrollTop = previous.top;
                }
            }
            return () => {
                const element = overview();
                if (element) pathScroll.current = { groupId, pathKey, top: element.scrollTop };
            };
        },
        [groupId, pathKey],
    );
    const heading = useRef<HTMLHeadingElement>(null);
    const focusOverviewHeading = useCallback(() => {
        heading.current?.focus({ preventScroll: true });
    }, []);

    useLayoutEffect(() => {
        if (previousDetailReception.current === detailReception) return;
        previousDetailReception.current = detailReception;
        pathScroll.current = null;
        if (!open || !groups) return;
        const active = heading.current?.ownerDocument.activeElement;
        if (active?.closest(".packets-segments")) return;
        if (active?.closest("[data-packet-table-scroll]")) return;
        focusOverviewHeading();
    }, [focusOverviewHeading, open, detailReception, groups]);

    return (
        <>
            <PanelHeader
                className="packets-reception-header"
                data-reception-drilldown={detailReception ? "" : undefined}
                leading={
                    detailReception && (
                        <Button
                            className="ks-reception-step packets-reception-back"
                            aria-label="Back to group overview"
                            title="Back to group overview"
                            onClick={onBack}
                            data-drawer-no-drag=""
                        >
                            {browseArrow}
                        </Button>
                    )
                }
                title={
                    <Title
                        id={title}
                        ref={heading}
                        tabIndex={-1}
                        data-group-title={groupOverview ? "" : undefined}
                    >
                        {groupOverview ? "Group overview" : detailsTitle}
                    </Title>
                }
                trailing={
                    <div className="packets-details-header-actions" data-drawer-no-drag="">
                        {groupOverview ? (
                            hideAction
                        ) : (
                            <NodeHint text="Hide details and keep selection">{hideAction}</NodeHint>
                        )}
                        {groupOverview ? (
                            closeAction
                        ) : (
                            <NodeHint text="Close and clear selection">{closeAction}</NodeHint>
                        )}
                    </div>
                }
            />
            <Hint id={hint} className="ks-visually-hidden">
                {detailReception
                    ? "Use the Up and Down arrow keys to browse receptions on this path. Use Back to group overview to return to the selected group."
                    : groups
                      ? "Use the Up and Down arrow keys on the browse controls to browse loaded groups and standalone receptions."
                      : detailsHint}
            </Hint>
            <PanelActionBar className="ks-reception-browse" data-drawer-no-drag="">
                <Button
                    className="ks-reception-step packets-reception-arrow"
                    aria-label="Previous"
                    aria-keyshortcuts="ArrowUp"
                    aria-busy={loadingPrevious || undefined}
                    title={`Previous ${browseTarget} (↑)`}
                    disabled={!browse.previous}
                    focusableWhenDisabled
                    onClick={browse.previous}
                >
                    {loadingPrevious ? browseSpinner : browseArrow}
                </Button>
                <Button
                    className="ks-reception-step packets-reception-arrow packets-reception-arrow-down"
                    aria-label="Next"
                    aria-keyshortcuts="ArrowDown"
                    aria-busy={loadingNext || undefined}
                    title={`Next ${browseTarget} (↓)`}
                    disabled={!browse.next}
                    focusableWhenDisabled
                    onClick={browse.next}
                >
                    {loadingNext ? browseSpinner : browseArrow}
                </Button>
                {detailReception && (
                    <span className="packets-path-loading" role="status">
                        {browse.loading && !browse.direction && browseSpinner}
                        <span className="ks-visually-hidden">
                            {browse.loading && "Loading path receptions…"}
                        </span>
                    </span>
                )}
                <CopyButton key={inspectedReceptionId ?? row?.id ?? groupId} />
            </PanelActionBar>
            {detailReception && row?.group && (
                <div className="packets-path-browse" data-drawer-no-drag="">
                    <span>
                        Group <code>{row.group.displayAlias}</code>
                    </span>
                    {browse.position && (
                        <span className="packets-path-position">
                            <span>{browse.position}</span> on this path
                        </span>
                    )}
                    <span role="status">{browse.retry && "Couldn’t load path receptions."}</span>
                    {(browse.retry || browse.loadMore) && (
                        <Button
                            className="ks-reception-step"
                            disabled={browse.loading}
                            focusableWhenDisabled
                            onClick={browse.retry ?? browse.loadMore}
                        >
                            {browse.retry ? "Retry" : "Load more receptions"}
                        </Button>
                    )}
                </div>
            )}
            {filterNote && <p className="ks-reception-filter-note">{filterNote}</p>}
            <div
                className="packets-reception-overview"
                key={inspectedReceptionId ?? row?.id}
                ref={groupOverview ? groupOverviewRef : receptionOverviewRef}
                data-drawer-no-drag=""
            >
                {row
                    ? renderOverview(
                          row,
                          (hearing) => {
                              focusOverviewHeading();
                              onHearing(hearing);
                          },
                          (ref, status) => (
                              <div
                                  className="ks-reception-details-scroll"
                                  ref={ref}
                                  data-drawer-no-drag=""
                              >
                                  {row.group ? (
                                      receptionPreview && (
                                          <ReceptionFacts row={receptionPreview} now={now} />
                                      )
                                  ) : (
                                      <ReceptionFacts row={row} now={now} />
                                  )}
                                  {status}
                              </div>
                          ),
                          focusOverviewHeading,
                          onInspectNode,
                      )
                    : unresolvedDetails}
            </div>
        </>
    );
}

function HistogramControls({
    visible,
    onVisibilityChange,
    search,
    period,
    histogram,
    histogramPending,
    showBrushHint,
    children,
    detailsAction,
}: {
    visible: boolean;
    onVisibilityChange: (visible: boolean) => void;
    search: ReactNode;
    period: ReactNode;
    histogram: ReactNode;
    histogramPending: boolean;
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
            <CollapsiblePanel className="packets-histogram-panel" aria-busy={histogramPending}>
                <div
                    className="packets-histogram-body"
                    inert={histogramPending}
                    data-agent-hidden={histogramPending ? "" : undefined}
                >
                    {histogram}
                    {showBrushHint && (
                        <p className="ks-traffic-brush-hint">Click or drag to select a range</p>
                    )}
                </div>
            </CollapsiblePanel>
        </Collapsible>
    );
}

function receptionCountLabel(loaded: number, groups: boolean) {
    return `${count.format(loaded)} ${groups ? "group" : "reception"}${loaded === 1 ? "" : "s"} loaded`;
}

function receptionSelectionLabel(row: PacketTableRow, index: number, loaded: number) {
    if (index >= 0)
        return `${row.group ? "Group" : "Reception"} ${index + 1} of ${loaded}: ${row.code}, ${row.region}, ${timestamp.format(Date.parse(row.arrivedAt))}`;
}

type ResultsSurface = "workspace" | "filters" | "details";

function useReceptionResultsStatus(
    {
        mode,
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
        resetKey: string;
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
                resetKey,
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
            aria-label={mode === "groups" ? "Group results" : "Reception results"}
            aria-atomic="true"
        >
            {at === surface &&
                announcement?.surface === at &&
                announcement.resetKey === resetKey && (
                    <span key={announcement.revision}>
                        {receptionCountLabel(announcement.count, mode === "groups")}
                    </span>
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
        groupId?: string;
        inspectedReceptionId?: string;
        receptionPreview?: PathReception;
        detailReception?: boolean;
        pathBrowse?: ReceptionBrowse;
        onBackToGroup?: () => void;
        onReopen?: () => void;
        row?: PacketTableRow;
        unresolvedDetails?: ReactNode;
        historyNavigation: number;
        onClear: () => void;
        onChange: (row: PacketTableRow, replace: boolean) => void;
    };
}) {
    const heading = useId();
    const filtersId = useId();
    const resultsHeading = useId();
    const modeStatus = useId();
    const groupsOption = useRef<HTMLButtonElement>(null);
    const receptionsOption = useRef<HTMLButtonElement>(null);
    const detailsId = useId();
    const title = useId();
    const hint = useId();
    const workspace = useRef<HTMLDivElement>(null);
    const filterPanel = useRef<HTMLElement>(null);
    const filterRailBody = useRef<HTMLDivElement>(null);
    const filterDrawerBody = useRef<HTMLDivElement>(null);
    const inspector = useRef<HTMLElement>(null);
    const receptionDrawer = useRef<HTMLDivElement>(null);
    const groupScroll = useRef<{ id: string; top: number }>(null);
    const groupOverviewRef = useCallback((container: HTMLDivElement | null) => {
        const group = container?.querySelector<HTMLElement>("[data-overview-group]");
        const id = group?.dataset.overviewGroup;
        if (!group || !id) return;
        // Restore before PathReceptions brings the current card into view, if needed.
        if (groupScroll.current?.id === id) group.scrollTop = groupScroll.current.top;
        return () => {
            groupScroll.current = { id, top: group.scrollTop };
        };
    }, []);
    const filtersToggle = useRef<HTMLButtonElement>(null);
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
    const groups = traffic.mode === "groups";
    const detailsButton = useRef<HTMLButtonElement>(null);
    const {
        modeCheck,
        previousView,
        previousHistogram,
        buckets,
        series,
        loadedReceptions,
        rows,
        range,
        histogram: histogramState,
        matchesReception,
        searchUnavailable,
        searchActive,
        hashQuery,
        setHashQuery,
        commitHashQuery,
        resetKey,
        historyReady = true,
    } = traffic;
    const [filterDrawerOpen, setFilterDrawerOpen] = useState(false);
    const [histogramVisible, setHistogramVisible] = useState(true);
    const [fixtureRow, setFixtureRow] = useState<PacketTableRow>();
    const receptionId = selection ? selection.id : fixtureRow?.id;
    const historyNavigation = selection?.historyNavigation ?? 0;
    const [inspection, setInspection] = useState<NodeInspection>();
    const returningHop = useRef<string>(null);
    const [presentation, setPresentation] = useState({
        mode: traffic.mode,
        receptionId,
        childId: selection?.inspectedReceptionId,
        historyNavigation,
        dismissed: false,
    });
    const modeChanged = presentation.mode !== traffic.mode;
    if (
        modeChanged ||
        presentation.childId !== selection?.inspectedReceptionId ||
        presentation.receptionId !== receptionId ||
        presentation.historyNavigation !== historyNavigation
    ) {
        setInspection(undefined);
        setPresentation({
            mode: traffic.mode,
            receptionId,
            childId: selection?.inspectedReceptionId,
            historyNavigation,
            dismissed:
                modeChanged &&
                presentation.historyNavigation === historyNavigation &&
                presentation.dismissed,
        });
    }
    const detailsOpener = useRef<{ id?: string; toolbar?: boolean; historyNavigation: number }>(
        null,
    );
    const detailsFocus = useRef(false);
    const selectedId = presentation.dismissed ? undefined : receptionId;
    const nodeId = selectedId && inspection?.nodeId;
    const showGroup = Boolean(selection?.groupId && !selection.detailReception);
    useLayoutEffect(() => {
        const panel = inline ? inspector.current : receptionDrawer.current;
        if (!panel) return;
        if (nodeId) {
            panel.focus({ preventScroll: true });
        } else if (returningHop.current !== null) {
            const hopId = returningHop.current;
            returningHop.current = null;
            panel.focus({ preventScroll: true });
            // The SDK replaces the initial trigger as it connects the popover controller.
            const frame = window.requestAnimationFrame(() => {
                const { activeElement, body } = panel.ownerDocument;
                if (!panel.isConnected || (activeElement !== panel && activeElement !== body))
                    return;
                const hop = panel.querySelector<HTMLElement>(
                    `[data-hop-id="${CSS.escape(hopId)}"]`,
                );
                hop?.focus({ preventScroll: true });
                hop?.scrollIntoView({ block: "nearest" });
            });
            return () => window.cancelAnimationFrame(frame);
        }
    }, [inline, nodeId, selectedId, selection?.inspectedReceptionId, historyNavigation]);
    const receptions = useMemo(
        () => rows.filter((row): row is PacketTableRow => !("status" in row)),
        [rows],
    );
    const receptionIndex = receptionId ? receptions.findIndex(({ id }) => id === receptionId) : -1;
    const retainedReception = selection
        ? selection.row
        : (receptions[receptionIndex] ?? fixtureRow);
    const selectedIndex = selectedId ? receptionIndex : -1;
    const selected = selectedId ? retainedReception : undefined;
    const previous = selectedIndex > 0 ? receptions[selectedIndex - 1] : undefined;
    const next = selectedIndex >= 0 ? receptions[selectedIndex + 1] : undefined;
    const outsideCurrentFilter = !previousView && selected && !matchesReception(selected);
    const filterNote =
        outsideCurrentFilter && !traffic.anchorState
            ? "Outside the current filter"
            : selected && historyReady && selectedIndex < 0 && traffic.anchorState !== "probing"
              ? groups
                  ? "Not in the loaded groups"
                  : "Not in the loaded receptions"
              : undefined;
    // Keep the announced position fixed as live rows arrive or history is appended.
    const [announcedSelection, setAnnouncedSelection] = useState<{
        id: string;
        historyNavigation: number;
        label?: string;
    }>();
    const announcementContext = useRef<{ id: string; resetKey: string; excluded: boolean }>(null);
    const selectionAnnouncement =
        filterNote ??
        (announcedSelection &&
        announcedSelection.id === selectedId &&
        announcedSelection.historyNavigation === historyNavigation
            ? announcedSelection.label
            : undefined);
    const renderResultsStatus = useReceptionResultsStatus(
        traffic,
        inline ? "workspace" : filterDrawerOpen ? "filters" : selectedId ? "details" : "workspace",
    );
    const filters = usePacketFilterControls(traffic, traffic.referenceTime, {
        layout: inline ? "inline" : "compact",
        open: filterDrawerOpen,
        setOpen: setFilterDrawerOpen,
        status: renderResultsStatus("filters"),
        triggerRef: filtersToggle,
        drawerBodyRef: filterDrawerBody,
        railId: filtersId,
    });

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
    }, [
        inline,
        selectedId,
        selected,
        selection?.unresolvedDetails,
        selection?.inspectedReceptionId,
        selection?.pathBrowse?.loading,
    ]);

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
        if (!selected || filterNote) return;
        setAnnouncedSelection((current) => {
            if (
                current?.id === selectedId &&
                current.historyNavigation === historyNavigation &&
                !restoredByFilter
            )
                return current;
            return {
                id: selectedId,
                historyNavigation,
                label: receptionSelectionLabel(selected, selectedIndex, receptions.length),
            };
        });
    }, [
        filterNote,
        historyNavigation,
        historyReady,
        outsideCurrentFilter,
        receptions.length,
        resetKey,
        selected,
        selectedId,
        selectedIndex,
    ]);

    function commitReception(row: PacketTableRow, replace: boolean) {
        if (selection) {
            if (row.id !== receptionId || selection.detailReception)
                selection.onChange(row, replace);
        } else {
            setFixtureRow(row);
        }
    }

    function selectReception(row: PacketTableRow) {
        if (previousView) return;
        if (presentation.dismissed && row.id === receptionId) selection?.onReopen?.();
        detailsOpener.current = { id: row.id, historyNavigation };
        setInspection(undefined);
        setPresentation((current) => ({ ...current, dismissed: false }));
        commitReception(row, false);
    }

    function browseReception(row: PacketTableRow, replace: boolean) {
        commitReception(row, replace);
    }

    function receptionBrowse(replace: boolean): ReceptionBrowse {
        if (selection?.detailReception) return selection.pathBrowse ?? {};
        return {
            previous: previous && (() => browseReception(previous, replace)),
            next: next && (() => browseReception(next, replace)),
        };
    }

    function reopenDetails() {
        selection?.onReopen?.();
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

    function backToGroup() {
        if (selection?.onBackToGroup) selection.onBackToGroup();
        else if (selected) commitReception(selected, false);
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
        if (
            inline &&
            event.key === "Escape" &&
            !isOpenTooltipTrigger(event.target) &&
            !event.currentTarget.querySelector(
                '[data-slot="popover-content"][data-open], [data-slot="tooltip-content"][data-open]',
            )
        ) {
            event.preventDefault();
            closeDetails(false);
            return;
        }
        if (
            nodeId ||
            (event.target instanceof Element && event.target.closest(".packets-reception-overview"))
        )
            return;
        if (event.key !== "ArrowUp" && event.key !== "ArrowDown") return;
        const browse = receptionBrowse(true);
        const action = event.key === "ArrowUp" ? browse.previous : browse.next;
        if (action) {
            event.preventDefault();
            action();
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
            inline &&
            selectedId &&
            isPlainKey(event) &&
            event.key === "ArrowRight" &&
            event.target instanceof HTMLTableRowElement &&
            event.target.dataset.receptionId === selectedId
        ) {
            event.preventDefault();
            inspector.current?.focus({ preventScroll: true });
            return;
        }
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

    const displayedList = previousView?.list ?? traffic;
    const listGroups = displayedList.mode === "groups";
    const listCount = previousView?.list.loadedReceptions ?? loadedReceptions;
    const browseInPlace = inline && selectedId && !previousView;
    const histogramGroups = previousHistogram ? previousHistogram.mode === "groups" : groups;
    const histogramFailed = !previousHistogram && histogramState?.failed;
    const histogram = (
        <>
            {searchActive && (
                <p className="ks-traffic-brush-hint">Histogram is not filtered by packet search.</p>
            )}
            <TimeHistogram
                buckets={previousHistogram?.buckets ?? buckets}
                series={series}
                measure={
                    histogramGroups
                        ? "Groups over time"
                        : histogramState
                          ? "Receptions over time"
                          : "All sample receptions over time"
                }
                unit={histogramGroups ? "groups" : "receptions"}
                timeZone={timeZone}
                timeZoneLabel={timeZoneLabel}
                floatingInspection
                sampledAt={
                    previousHistogram ? previousHistogram.sampledAt : histogramState?.sampledAt
                }
                loading={histogramState?.loading}
                emptyContent={histogramFailed ? null : undefined}
                draftRange={filters.draftRange}
                appliedRange={range}
                onRangeZoom={(next) => {
                    if (!previousHistogram) filters.commitRange(next);
                }}
                renderRangeSummary={(selection) => <RangeSummary range={selection} />}
                rangeFocusFallback={filters.rangeFocusFallback}
            />
            {histogramFailed && (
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

    const pageFilterRail = filters.railFields ? (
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
                {filters.railFields}
            </div>
        </Panel>
    ) : undefined;

    const modeMessage = modeCheck
        ? modeCheck.failed
            ? "Couldn’t verify which reception to show."
            : "Checking which reception to show…"
        : previousView
          ? `Loading ${traffic.mode}…`
          : previousHistogram && histogramVisible
            ? "Updating histogram…"
            : null;
    const receptionList = (
        <div className="ks-traffic-list" onKeyDownCapture={onReceptionSpace} onKeyDown={onListKeys}>
            <div className="ks-traffic-overview">
                <HistogramControls
                    visible={histogramVisible}
                    onVisibilityChange={setHistogramVisible}
                    search={
                        <>
                            {traffic.mode && traffic.setMode && (
                                <PacketViewSwitch
                                    mode={traffic.mode}
                                    onModeChange={traffic.setMode}
                                    checkStatusId={modeCheck ? modeStatus : undefined}
                                    groupsRef={groupsOption}
                                    receptionsRef={receptionsOption}
                                />
                            )}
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
                        </>
                    }
                    period={period}
                    histogram={histogram}
                    histogramPending={Boolean(previousHistogram)}
                    showBrushHint={!histogramState}
                    detailsAction={detailsAction}
                >
                    {filters.toolbar}
                </HistogramControls>
            </div>
            <h2 className="ks-visually-hidden" id={resultsHeading}>
                Packet {listGroups ? "groups" : "receptions"}
            </h2>
            <p
                className="packets-results-count ks-traffic-count"
                data-mode-check={modeCheck || traffic.retryRefresh ? "" : undefined}
            >
                {receptionCountLabel(listCount, listGroups)}
                <span
                    id={modeStatus}
                    role="status"
                    aria-label="Packet view update"
                    className="packets-switch-status"
                >
                    {modeMessage}
                </span>
                {!modeCheck &&
                    !previousView &&
                    (!selected?.group || selection?.detailReception) && (
                        <GroupRefresh retry={traffic.retryRefresh} />
                    )}
                {modeCheck?.failed && (
                    <span className="packets-mode-check-actions">
                        <Button
                            className="ks-traffic-clear"
                            aria-label="Retry reception check"
                            aria-describedby={modeStatus}
                            onClick={() => {
                                receptionsOption.current?.focus({ preventScroll: true });
                                modeCheck.retry();
                            }}
                        >
                            Retry
                        </Button>
                        <Button
                            className="ks-traffic-clear"
                            aria-label="Cancel reception check"
                            aria-describedby={modeStatus}
                            onClick={() => {
                                groupsOption.current?.focus({ preventScroll: true });
                                modeCheck.cancel();
                            }}
                        >
                            Cancel
                        </Button>
                    </span>
                )}
            </p>
            <div className="packets-results" aria-busy={Boolean(previousView)}>
                <div
                    inert={Boolean(previousView)}
                    data-agent-hidden={previousView ? "" : undefined}
                >
                    <PacketTrafficReceptions
                        traffic={displayedList}
                        selectedId={previousView ? previousView.selectedId : receptionId}
                        onActivate={selectReception}
                        heading={cards ? resultsHeading : undefined}
                        opensDialog={!inline}
                        passiveCells
                        preserveScroll
                        onNavigate={browseInPlace ? (row) => browseReception(row, true) : undefined}
                        selectionControls={browseInPlace ? detailsId : undefined}
                    />
                </div>
            </div>
        </div>
    );

    const receptionDetails =
        nodeId && inspection ? (
            <CandidateOverview
                nodeId={nodeId}
                onSelect={(next) => setInspection({ ...inspection, nodeId: next })}
                onBack={() => {
                    returningHop.current = inspection.hopId;
                    setInspection(undefined);
                }}
                close={inline ? () => closeDetails(true) : undefined}
                hide={() => closeDetails(false)}
            />
        ) : (
            <ReceptionDetails
                drawer={!inline}
                groups={groups}
                groupId={selection?.groupId}
                now={traffic.referenceTime}
                onInspectNode={(nodeId, hopId) => setInspection({ nodeId, hopId })}
                detailReception={selection?.detailReception}
                inspectedReceptionId={selection?.inspectedReceptionId}
                receptionPreview={selection?.receptionPreview}
                open={Boolean(selectedId)}
                title={title}
                hint={hint}
                row={selected}
                filterNote={filterNote}
                browse={receptionBrowse(false)}
                groupOverviewRef={groupOverviewRef}
                unresolvedDetails={selection?.unresolvedDetails}
                renderOverview={renderOverview}
                onHearing={(row) => commitReception(row, false)}
                onBack={backToGroup}
                hide={() => closeDetails(false)}
                close={() => closeDetails(true)}
            />
        );
    const selectedReceptionStatus = (
        <div
            className="ks-visually-hidden"
            role="status"
            aria-label={showGroup ? "Selected group" : "Selected reception"}
            aria-atomic="true"
        >
            {selectedId &&
                !nodeId &&
                selection?.detailReception &&
                selection.pathBrowse?.position && (
                    <span>Reception {selection.pathBrowse.position} on this path.</span>
                )}
            {selectionAnnouncement && !nodeId && !selection?.detailReception && (
                <span key={selectedId}>{selectionAnnouncement}</span>
            )}
        </div>
    );

    const receptionInspector =
        inline && selectedId ? (
            <Panel
                className={`ks-reception-details ks-reception-inspector${nodeId ? " nodes-overview" : ""}`}
                id={detailsId}
                ref={inspector}
                tabIndex={-1}
                aria-label={nodeId ? "Node overview" : undefined}
                aria-labelledby={nodeId ? undefined : title}
                aria-describedby={nodeId ? undefined : hint}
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
            <PacketSplitLayout
                preferredDetailsWidth={320}
                filters={pageFilterRail}
                details={receptionInspector}
                detailsResizeLabel={
                    nodeId
                        ? "Resize node overview"
                        : showGroup
                          ? "Resize group overview"
                          : undefined
                }
            >
                <div className="ks-traffic-workspace" ref={workspace}>
                    {receptionList}
                </div>
            </PacketSplitLayout>
            {filters.drawer}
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
                        className={`ks-reception-details ks-reception-drawer packets-drawer packets-details-drawer${nodeId ? " nodes-overview" : ""}`}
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
