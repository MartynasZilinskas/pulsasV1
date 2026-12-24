import { Button } from "@ui-sdk/react/button";
import { DrawerClose, DrawerDescription, DrawerTitle } from "@ui-sdk/react/drawer";
import {
    useCallback,
    useId,
    useLayoutEffect,
    useRef,
    useState,
    type KeyboardEvent,
    type ReactNode,
    type Ref,
} from "react";
import { useStore } from "zustand";
import type { PacketTableRow } from "../../components/packets/packet-table";
import type { Coordinates } from "../../components/packets/path-investigation";
import { ReceptionFacts } from "../../components/packets/reception-facts";
import {
    PanelActionBar,
    PanelActionGroup,
    PanelBody,
    PanelHeader,
    PanelIconButton,
} from "../../components/ui/panel";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { showFullGroup, useInvestigationSearch } from "../../receptions/investigation-search";
import { CopyButton, NodeOverview } from "../nodes/node-overview";
import { mapCoordinates } from "../map/map-data";
import { GroupOverview } from "./group-overview";
import { PacketOverview, ReceptionDetailStatus, type ReceptionPreview } from "./packet-overview";
import { useSelectedReception } from "./use-group-evidence";
import { usePathBrowse } from "./use-path-browse";
import "./packet-inspector.css";

const detailsTitle = "Reception details";
const detailsHint = "Use the Up and Down arrow keys to browse loaded receptions.";

export type RenderOverview = (
    row: PacketTableRow,
    onHearing: (row: PacketTableRow) => void,
    fallback: (ref: Ref<HTMLDivElement>, status?: ReactNode, loading?: boolean) => ReactNode,
    onFallbackFocusLost: () => void,
    onInspectNode: (nodeId: string, hopId: string) => void,
    scrollRef: ReceptionScrollRef,
) => ReactNode;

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

export type NodeInspection = { nodeId: string; hopId: string };
export type PathReception = ReceptionPreview & { pathKey: string };

export type ReceptionBrowse = {
    previous?: () => void;
    next?: () => void;
    position?: string;
    loading?: boolean;
    direction?: "previous" | "next";
    retry?: () => void;
    loadMore?: () => void;
};

export function resultBrowse(
    rows: readonly PacketTableRow[],
    index: number,
    select: (row: PacketTableRow) => void,
): ReceptionBrowse {
    if (index < 0) return {};
    return {
        previous: index > 0 ? () => select(rows[index - 1]) : undefined,
        next: index + 1 < rows.length ? () => select(rows[index + 1]) : undefined,
        position: `${index + 1} of ${rows.length}`,
    };
}

export function browseWithArrows(event: KeyboardEvent<HTMLElement>, browse: ReceptionBrowse) {
    if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey)
        return;
    const action =
        event.key === "ArrowUp"
            ? browse.previous
            : event.key === "ArrowDown"
              ? browse.next
              : undefined;
    if (action) {
        event.preventDefault();
        action();
    }
}

export function HideDetails({ drawer, hide }: { drawer?: boolean; hide: () => void }) {
    return (
        <PanelIconButton
            label="Hide details"
            tooltip="Hide details and keep selection"
            data-drawer-no-drag=""
            render={drawer ? <DrawerClose /> : undefined}
            onClick={drawer ? undefined : hide}
        >
            −
        </PanelIconButton>
    );
}

export function CandidateOverview({
    nodeId,
    onSelect,
    onBack,
    close,
    hide,
    headerRef,
    onFocusPoints,
    backOnly,
}: {
    nodeId: string;
    onSelect: (id: string) => void;
    onBack: () => void;
    close?: () => void;
    hide?: () => void;
    headerRef?: Ref<HTMLElement>;
    onFocusPoints?: (points: readonly Coordinates[]) => void;
    backOnly?: boolean;
}) {
    const node = useStore(nodeRegistryStore, (state) => state.nodesById.get(nodeId));
    return (
        <NodeOverview
            nodeId={nodeId}
            node={node}
            onSelect={onSelect}
            close={close}
            receptionActions={{
                headerRef,
                copyNodeLink: true,
                backOnly,
                onFocusLocation:
                    onFocusPoints &&
                    ((node) => {
                        const coordinates = mapCoordinates(node.location);
                        if (coordinates) onFocusPoints([coordinates]);
                    }),
                back: (
                    <PanelIconButton
                        className="packets-reception-back"
                        label="Back to reception"
                        data-drawer-no-drag=""
                        onClick={onBack}
                    >
                        ←
                    </PanelIconButton>
                ),
                hide: hide && <HideDetails drawer={!close} hide={hide} />,
            }}
        />
    );
}

export type ReceptionScrollRef = (element: HTMLElement | null) => void | (() => void);

export function ReceptionDetails({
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
    receptionOverviewRef,
    unresolvedDetails,
    renderOverview,
    onHearing,
    onBack,
    hide,
    close,
    headerRef,
    focusHeading,
    onBrowseKey,
    pendingGroup,
    backOnly,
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
    receptionOverviewRef: ReceptionScrollRef;
    unresolvedDetails?: ReactNode;
    renderOverview: RenderOverview;
    onHearing: (row: PacketTableRow) => void;
    onBack: () => void;
    hide?: () => void;
    close: () => void;
    headerRef?: Ref<HTMLElement>;
    focusHeading?: boolean;
    onBrowseKey?: (event: KeyboardEvent<HTMLElement>) => void;
    pendingGroup?: boolean;
    backOnly?: boolean;
}) {
    const Hint = drawer ? DrawerDescription : "p";
    const groupOverview =
        groups && !detailReception && Boolean(groupId || row?.group || pendingGroup);
    const showBrowse =
        browse.previous || browse.next || browse.loading || browse.retry || browse.loadMore;
    const loadingPrevious = browse.loading && browse.direction === "previous";
    const loadingNext = browse.loading && browse.direction === "next";
    const browseTarget = detailReception
        ? "reception on this path"
        : groups
          ? "result"
          : "reception";
    const previousDetailReception = useRef(detailReception);
    const heading = useRef<HTMLHeadingElement>(null);
    const headingProps = {
        id: title,
        ref: heading,
        tabIndex: -1,
        "data-group-title": groupOverview ? "" : undefined,
        children: groupOverview ? "Packet group overview" : detailsTitle,
    };
    const focusOverviewHeading = useCallback(() => {
        heading.current?.focus({ preventScroll: true });
    }, []);
    useLayoutEffect(() => {
        if (focusHeading) focusOverviewHeading();
    }, [focusHeading, focusOverviewHeading]);

    useLayoutEffect(() => {
        if (previousDetailReception.current === detailReception) return;
        previousDetailReception.current = detailReception;
        if (!open || !groups) return;
        const active = heading.current?.ownerDocument.activeElement;
        if (active?.closest(".packets-segments, [data-region-code]")) return;
        if (active?.closest("[data-packet-table-scroll]")) return;
        focusOverviewHeading();
    }, [focusOverviewHeading, open, detailReception, groups]);

    return (
        <>
            <PanelHeader
                ref={headerRef}
                className={
                    headerRef
                        ? "packets-reception-header map-active-header"
                        : "packets-reception-header"
                }
                onKeyDown={onBrowseKey}
                data-reception-drilldown={detailReception ? "" : undefined}
                leading={
                    (detailReception || backOnly) && (
                        <PanelIconButton
                            className="packets-reception-back"
                            label={detailReception ? "Back to group overview" : "Back to node list"}
                            tooltip={
                                detailReception && row?.group
                                    ? `Back to group ${row.group.displayAlias}`
                                    : undefined
                            }
                            onClick={detailReception ? onBack : close}
                            data-drawer-no-drag=""
                        >
                            ←
                        </PanelIconButton>
                    )
                }
                title={
                    drawer ? (
                        <DrawerTitle render={<h3 />} {...headingProps} />
                    ) : (
                        <h3 {...headingProps} />
                    )
                }
                trailing={
                    <div className="packets-details-header-actions" data-drawer-no-drag="">
                        <CopyButton key={inspectedReceptionId ?? row?.id ?? groupId} />
                        {hide && <HideDetails drawer={drawer} hide={hide} />}
                        {!backOnly && (
                            <PanelIconButton
                                label={
                                    groupOverview
                                        ? "Close group overview"
                                        : "Close reception details"
                                }
                                tooltip="Close and clear selection"
                                render={
                                    drawer ? <DrawerClose value="clear-reception" /> : undefined
                                }
                                onClick={drawer ? undefined : close}
                            >
                                ×
                            </PanelIconButton>
                        )}
                    </div>
                }
            />
            <Hint id={hint} className="ks-visually-hidden">
                {showBrowse &&
                    (detailReception
                        ? "Use the Up and Down arrow keys to browse receptions on this path. "
                        : groups
                          ? "Use the Up and Down arrow keys on the browse controls to browse loaded groups and standalone receptions."
                          : detailsHint)}
                {detailReception && "Use Back to group overview to return to the selected group."}
            </Hint>
            {showBrowse && (
                <PanelActionBar
                    onKeyDown={onBrowseKey}
                    className={
                        detailReception
                            ? "ks-reception-browse packets-path-browse"
                            : "ks-reception-browse"
                    }
                    data-drawer-no-drag=""
                >
                    <PanelActionGroup
                        aria-label={
                            detailReception
                                ? "Browse receptions on this path"
                                : groups
                                  ? "Browse results"
                                  : "Browse receptions"
                        }
                    >
                        <PanelIconButton
                            className="packets-reception-arrow"
                            label="Previous"
                            aria-keyshortcuts="ArrowUp"
                            aria-busy={loadingPrevious || undefined}
                            tooltip={`Previous ${browseTarget} (↑)`}
                            disabled={!browse.previous}
                            onClick={browse.previous}
                        >
                            {loadingPrevious ? browseSpinner : browseArrow}
                        </PanelIconButton>
                        <PanelIconButton
                            className="packets-reception-arrow packets-reception-arrow-down"
                            label="Next"
                            aria-keyshortcuts="ArrowDown"
                            aria-busy={loadingNext || undefined}
                            tooltip={`Next ${browseTarget} (↓)`}
                            disabled={!browse.next}
                            onClick={browse.next}
                        >
                            {loadingNext ? browseSpinner : browseArrow}
                        </PanelIconButton>
                        {browse.position && (
                            <span
                                className={
                                    detailReception
                                        ? "group-meta packets-path-position"
                                        : "group-meta"
                                }
                            >
                                <span>{browse.position}</span>
                                {detailReception && " on this path"}
                            </span>
                        )}
                        {detailReception && (
                            <span className="packets-path-loading" role="status">
                                {browse.loading && !browse.direction && browseSpinner}
                                <span className="ks-visually-hidden">
                                    {browse.loading && "Loading path receptions…"}
                                </span>
                                {browse.retry && "Couldn’t load path receptions."}
                            </span>
                        )}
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
                    </PanelActionGroup>
                </PanelActionBar>
            )}
            {filterNote && <p className="ks-reception-filter-note">{filterNote}</p>}
            <PanelBody
                className="packets-reception-overview"
                inset={false}
                scrollable={false}
                key={inspectedReceptionId ?? row?.id}
                ref={groupOverview ? groupOverviewRef : undefined}
                data-drawer-no-drag=""
            >
                {row
                    ? renderOverview(
                          row,
                          (hearing) => {
                              focusOverviewHeading();
                              onHearing(hearing);
                          },
                          (ref, status, loading) => (
                              <div
                                  className="ks-reception-details-scroll"
                                  ref={ref}
                                  data-drawer-no-drag=""
                              >
                                  {row.group ? (
                                      receptionPreview && (
                                          <ReceptionFacts
                                              row={receptionPreview}
                                              loading={loading}
                                              now={now}
                                              inspector
                                          />
                                      )
                                  ) : (
                                      <ReceptionFacts
                                          row={row}
                                          now={now}
                                          inspector
                                          loading={loading}
                                      />
                                  )}
                                  {status}
                              </div>
                          ),
                          focusOverviewHeading,
                          onInspectNode,
                          receptionOverviewRef,
                      )
                    : unresolvedDetails}
            </PanelBody>
        </>
    );
}

export function useInspectorScroll(groupId?: string, receptionId?: string, pathKey?: string) {
    const receptionScroll = useRef<{ groupId?: string; pathKey?: string; top: number }>(null);
    const groupScroll = useRef<{ id: string; top: number; origin?: string }>(null);
    const groupOverviewRef = useCallback((container: HTMLDivElement | null) => {
        const group = container?.querySelector<HTMLElement>("[data-overview-group]");
        const id = group?.dataset.overviewGroup;
        if (!group || !id) return;
        receptionScroll.current = null;
        // Restore before PathReceptions brings the current card into view, if needed.
        const previous = groupScroll.current;
        if (previous) {
            group.scrollTop = previous.top;
            if (previous.id === id && previous.origin) {
                const button = group.querySelector<HTMLElement>(previous.origin);
                button?.focus({ preventScroll: true });
                button?.scrollIntoView({ block: "nearest" });
            }
        }
        return () => {
            const active = group.querySelector<HTMLElement>(":focus")?.dataset;
            const origin = active?.regionCode
                ? `[data-region-code="${CSS.escape(active.regionCode)}"]`
                : undefined;
            groupScroll.current = { id, top: group.scrollTop, origin };
        };
    }, []);
    const receptionOverviewRef = useCallback(
        (element: HTMLElement | null) => {
            if (!element || (groupId && !pathKey)) return;
            const previous = receptionScroll.current;
            receptionScroll.current = null;
            if (previous?.top && previous.groupId === groupId && previous.pathKey === pathKey) {
                if (groupId || element.classList.contains("ks-reception-details-scroll"))
                    element.style.setProperty("--path-scroll-top", `${previous.top}px`);
                element.scrollTop = previous.top;
            }
            return () => {
                receptionScroll.current = { groupId, pathKey, top: element.scrollTop };
            };
        },
        [groupId, pathKey],
    );
    useLayoutEffect(() => {
        if (!receptionId) receptionScroll.current = null;
        if (!groupId || groupScroll.current?.id !== groupId) groupScroll.current = null;
    }, [groupId, receptionId]);
    return { groupOverviewRef, receptionOverviewRef };
}

export function focusInspectorHop(panel: HTMLElement, hopId: string) {
    const target = panel.hasAttribute("tabindex")
        ? panel
        : panel.querySelector<HTMLElement>(".panel-header-title > *");
    target?.focus({ preventScroll: true });
    // The SDK replaces the initial trigger as it connects the popover controller.
    const frame = window.requestAnimationFrame(() => {
        const { activeElement, body } = panel.ownerDocument;
        if (!panel.isConnected || (activeElement !== target && activeElement !== body)) return;
        const hop = panel.querySelector<HTMLElement>(`[data-hop-id="${CSS.escape(hopId)}"]`);
        hop?.focus({ preventScroll: true });
        hop?.scrollIntoView({ block: "nearest" });
    });
    return () => window.cancelAnimationFrame(frame);
}

type PacketInspectorProps = {
    row?: PacketTableRow;
    unresolvedDetails?: ReactNode;
    now: string;
    onClose: () => void;
    onViewMap?: () => void;
    onViewGroupMap?: () => void;
    messageContext?: ReactNode;
    drawer?: boolean;
    onTitleIdChange?: (id: string | undefined) => void;
    focusHeading?: boolean;
    browse?: ReceptionBrowse;
    backOnly?: boolean;
    headerRef?: Ref<HTMLElement>;
    onFocusPoints?: (points: readonly Coordinates[]) => void;
    onSelectReception?: (row: PacketTableRow) => void;
    groupAction?: ReactNode;
    refreshing?: boolean;
    retryRefresh?: () => void;
};

export function PacketInspector({
    row,
    unresolvedDetails,
    now,
    onClose,
    onViewMap,
    onViewGroupMap,
    messageContext,
    drawer = false,
    onTitleIdChange,
    focusHeading,
    browse,
    backOnly,
    headerRef,
    onFocusPoints,
    onSelectReception,
    groupAction,
    refreshing = false,
    retryRefresh,
}: PacketInspectorProps) {
    const { search, updateSearch } = useInvestigationSearch();
    const groupId = row?.group?.id ?? search.group;
    const child = groupId && search.inspect === "reception" ? search.reception : undefined;
    const membership = useSelectedReception(
        child && row?.group ? groupId : undefined,
        showFullGroup(search),
    );
    const member =
        child &&
        membership.isSuccess &&
        !membership.isStale &&
        membership.fetchStatus === "idle" &&
        membership.data?.id === child
            ? membership.data
            : undefined;
    const pathBrowse = usePathBrowse(member?.pathKey);
    const navigation = child ? (pathBrowse ?? {}) : (browse ?? {});
    const receptionId = groupId ? child : row?.id;
    const scroll = useInspectorScroll(groupId, receptionId, member?.pathKey);
    const title = useId();
    const hint = useId();
    const [inspection, setInspection] = useState<NodeInspection & { receptionId: string }>();
    const nodePanel = useRef<HTMLElement>(null);
    const returning = useRef<{ panel: HTMLElement; hopId: string }>(null);
    if (inspection && inspection.receptionId !== receptionId) setInspection(undefined);
    // The nested node owns its region; the packet heading is unmounted while it is open.
    const titleId = inspection ? undefined : title;
    useLayoutEffect(() => {
        if (!onTitleIdChange || !titleId) return;
        onTitleIdChange(titleId);
        return () => onTitleIdChange(undefined);
    }, [onTitleIdChange, titleId]);
    useLayoutEffect(() => {
        if (inspection) nodePanel.current?.focus({ preventScroll: true });
        else if (returning.current) {
            const { panel, hopId } = returning.current;
            returning.current = null;
            return focusInspectorHop(panel, hopId);
        }
    }, [inspection]);

    function open(reception: string, key?: string) {
        updateSearch((current) => ({
            ...current,
            reception,
            path: key || undefined,
            inspect: "reception",
        }));
    }
    function back() {
        updateSearch((current) => ({ ...current, inspect: undefined }), { replace: true });
    }
    if (inspection && inspection.receptionId === receptionId)
        return (
            <section
                className="packet-inspector-node nodes-overview panel-inspector"
                aria-label="Node overview"
                ref={nodePanel}
                tabIndex={-1}
            >
                <CandidateOverview
                    nodeId={inspection.nodeId}
                    headerRef={headerRef}
                    onFocusPoints={onFocusPoints}
                    onSelect={(nodeId) => setInspection({ ...inspection, nodeId })}
                    onBack={() => {
                        const panel = nodePanel.current?.parentElement;
                        if (panel) returning.current = { panel, hopId: inspection.hopId };
                        setInspection(undefined);
                    }}
                    close={drawer ? undefined : onClose}
                    backOnly={backOnly}
                />
            </section>
        );

    return (
        <>
            <ReceptionDetails
                {...scroll}
                title={title}
                hint={hint}
                headerRef={headerRef}
                focusHeading={focusHeading}
                drawer={drawer}
                groups={Boolean(groupId || messageContext != null)}
                pendingGroup={!row && messageContext != null}
                groupId={groupId}
                detailReception={Boolean(child)}
                inspectedReceptionId={child}
                receptionPreview={member}
                open
                now={now}
                row={row}
                unresolvedDetails={unresolvedDetails}
                browse={navigation}
                onBrowseKey={(event) => browseWithArrows(event, navigation)}
                onInspectNode={(nodeId, hopId) => {
                    if (receptionId) setInspection({ nodeId, hopId, receptionId });
                }}
                onHearing={onSelectReception ?? ((hearing) => open(hearing.id))}
                onBack={back}
                backOnly={backOnly}
                close={onClose}
                renderOverview={(
                    resolved,
                    onHearing,
                    fallback,
                    onFallbackFocusLost,
                    onInspectNode,
                    scrollRef,
                ) => {
                    if (resolved.group && !child)
                        return (
                            <GroupOverview
                                completeGroup
                                row={resolved}
                                now={now}
                                messageContext={messageContext}
                                onMap={onViewGroupMap}
                                refreshing={refreshing}
                                retryRefresh={retryRefresh}
                                onReception={open}
                                groupAction={groupAction}
                            />
                        );
                    if (child && !member)
                        return fallback(
                            null,
                            <ReceptionDetailStatus
                                status={
                                    membership.isPending || membership.fetchStatus !== "idle"
                                        ? "loading"
                                        : membership.status
                                }
                                retry={membership.refetch}
                                onBack={back}
                            />,
                        );
                    return (
                        <PacketOverview
                            id={child ?? resolved.id}
                            scrollRef={scrollRef}
                            now={now}
                            onSelectReception={onHearing}
                            fallback={fallback}
                            onFallbackFocusLost={onFallbackFocusLost}
                            onInspectNode={onInspectNode}
                            onViewMap={onViewMap}
                            onFocusPoints={onFocusPoints}
                            groupAction={member && groupAction}
                            onClear={onClose}
                            onBack={child ? back : undefined}
                            groupContext={
                                member && {
                                    matchesWire: member.matchesWire,
                                    outside: !member.matchesSelection,
                                    possibleRepeat: member.possibleRepeat,
                                }
                            }
                        />
                    );
                }}
            />
            <span className="ks-visually-hidden" role="status">
                {navigation.position &&
                    `${child ? "Reception" : "Result"} ${navigation.position}${child ? " on this path" : ""}.`}
            </span>
        </>
    );
}
