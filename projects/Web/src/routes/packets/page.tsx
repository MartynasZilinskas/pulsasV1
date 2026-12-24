import { useNavigate, useRouter } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import {
    clearGroup,
    packetMode,
    useInvestigationSearch,
} from "../../receptions/investigation-search";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { GroupOverview } from "./group-overview";
import { useReopenGroup } from "./use-group-evidence";
import { usePathBrowse } from "./use-path-browse";
import { useGroupHistory } from "./use-group-history";
import { usePacketMode, usePacketPresentation } from "./use-packet-mode";
import { receptionRow } from "../../receptions/packet-data";
import { PacketOverview, ReceptionDetailStatus, useReceptionDetail } from "./packet-overview";
import { PacketTrafficWorkspace } from "./packet-traffic-workspace";
import type { TrafficList } from "./packet-traffic-receptions";
import { useAnchoredReceptions } from "./use-anchored-receptions";
import { usePacketTraffic } from "./use-packet-traffic";
import "./page.css";

export default function PacketsPage() {
    const { search, updateSearch } = useInvestigationSearch();
    const { history } = useRouter();
    const [historyNavigation, setHistoryNavigation] = useState(0);
    useEffect(
        () =>
            history.subscribe(({ action }) => {
                if (action.type === "BACK" || action.type === "FORWARD" || action.type === "GO")
                    setHistoryNavigation((current) => current + 1);
            }),
        [history],
    );
    const navigate = useNavigate();
    const mode = packetMode(search);
    const groups = mode === "groups";
    const base = usePacketTraffic(groups);
    const traffic = useAnchoredReceptions(base, search, historyNavigation);
    const grouped = useGroupHistory(search);
    const reopenGroup = useReopenGroup(search.group);
    const list = { ...traffic, ...(groups ? grouped.traffic : {}), mode };
    const rows: TrafficList["rows"] = list.rows;
    const presentation = usePacketPresentation(
        list,
        base.resetKey,
        search.group ?? search.reception,
        base,
    );
    const listed = rows.find(
        (row): row is PacketTableRow => !("status" in row) && row.id === search.reception,
    );
    // Keep summary facts when the selected reception leaves the filtered or loaded list.
    const lastKnownFacts = useRef<PacketTableRow>(null);
    const known =
        listed ?? (lastKnownFacts.current?.id === search.reception ? lastKnownFacts.current : null);
    const detail = useReceptionDetail(search.reception, !known && !search.group);
    const resolved = useMemo(() => detail.data && receptionRow(detail.data), [detail.data]);
    const unresolvedStatus = detail.isFetching || detail.isPending ? "loading" : detail.status;
    const row: PacketTableRow | undefined = search.group
        ? grouped.selected
        : (known ?? resolved ?? undefined);
    // A legacy reception link can be switched to Groups before its lookup finishes.
    // Resolve the parent once known instead of treating a valid reception as standalone.
    useEffect(() => {
        if (groups && !search.group && row?.sharedPayloadId)
            updateSearch((current) => ({ ...current, group: row.sharedPayloadId ?? undefined }), {
                replace: true,
            });
    }, [groups, search.group, row, updateSearch]);
    useEffect(() => {
        if (row && !row.group) lastKnownFacts.current = row;
        else if (lastKnownFacts.current?.id !== search.reception) lastKnownFacts.current = null;
    }, [row, search.reception]);
    const { setMode, modeCheck, remembered } = usePacketMode(row, grouped.detail);
    const pathBrowse = usePathBrowse(
        search.inspect && row?.group ? remembered.data?.pathKey : undefined,
    );
    const clearSelection = () =>
        updateSearch(
            (current) => ({ ...current, ...clearGroup, packetMode: mode, reception: undefined }),
            { replace: true },
        );
    const backToGroup = () =>
        updateSearch((current) => ({ ...current, inspect: undefined }), { replace: true });
    const unresolvedDetails = (
        <ReceptionDetailStatus
            status={unresolvedStatus}
            retry={detail.refetch}
            onClear={clearSelection}
        />
    );
    const unresolvedGroup = grouped.detail.isPending ? (
        <LoadingState label="Loading packet group" />
    ) : (
        <SectionError
            title="Group unavailable"
            description={
                grouped.detail.isError
                    ? "Couldn’t load the packet group."
                    : "No group matches this selection."
            }
            onRetry={grouped.detail.isError ? grouped.detail.refetch : clearSelection}
            retryLabel={grouped.detail.isError ? "Try again" : "Clear selection"}
        />
    );
    return (
        <section className="packets-page" aria-label="Packets workspace">
            <h1 className="ks-visually-hidden">Packets</h1>
            <PacketTrafficWorkspace
                traffic={{
                    ...list,
                    ...presentation,
                    setMode,
                    modeCheck,
                    retryRefresh: groups && grouped.refreshError ? grouped.retryRefresh : undefined,
                }}
                selection={{
                    id: search.group ?? search.reception,
                    groupId: search.group,
                    inspectedReceptionId: search.inspect ? search.reception : undefined,
                    receptionPreview: search.inspect ? (remembered.data ?? undefined) : undefined,
                    detailReception: search.inspect === "reception",
                    pathBrowse,
                    onReopen: reopenGroup,
                    onBackToGroup: backToGroup,
                    row,
                    unresolvedDetails: search.group ? unresolvedGroup : unresolvedDetails,
                    historyNavigation,
                    onClear: clearSelection,
                    onChange: (next, replace) => {
                        if (!next.group) lastKnownFacts.current = next;
                        updateSearch(
                            (current) => ({
                                ...current,
                                ...clearGroup,
                                packetMode: mode,
                                group: next.group?.id,
                                reception: next.group ? undefined : next.id,
                                node: undefined,
                            }),
                            {
                                replace,
                            },
                        );
                    },
                }}
                renderOverview={(
                    row,
                    onHearing,
                    fallback,
                    onFallbackFocusLost,
                    onInspectNode,
                    scrollRef,
                ) =>
                    row.group && !search.inspect ? (
                        <GroupOverview
                            completeGroup
                            row={row}
                            now={list.referenceTime}
                            refreshing={grouped.detail.isRefetching}
                            retryRefresh={grouped.refreshError ? grouped.retryRefresh : undefined}
                            onReception={(reception, key) =>
                                updateSearch((current) => ({
                                    ...current,
                                    reception,
                                    path: key || undefined,
                                    inspect: "reception",
                                }))
                            }
                            onMap={() =>
                                void navigate({
                                    to: "/map",
                                    state: true,
                                    search: search.forwarding
                                        ? search
                                        : { ...search, evidence: "all" },
                                    resetScroll: false,
                                })
                            }
                        />
                    ) : row.group && !remembered.data ? (
                        fallback(
                            null,
                            <ReceptionDetailStatus
                                status={remembered.isPending ? "loading" : remembered.status}
                                retry={remembered.refetch}
                                onBack={backToGroup}
                            />,
                        )
                    ) : (
                        <PacketOverview
                            id={row.group ? search.reception! : row.id}
                            scrollRef={scrollRef}
                            now={list.referenceTime}
                            onInspectNode={onInspectNode}
                            onViewMap={() =>
                                void navigate({
                                    to: "/map",
                                    state: true,
                                    search: {
                                        ...search,
                                        ...clearGroup,
                                        packetMode: "receptions",
                                        reception: row.group ? search.reception : row.id,
                                    },
                                    resetScroll: false,
                                })
                            }
                            onClear={clearSelection}
                            onBack={row.group ? backToGroup : undefined}
                            groupContext={
                                row.group && remembered.data
                                    ? {
                                          matchesWire: remembered.data.matchesWire,
                                          outside: !remembered.data.matchesSelection,
                                          possibleRepeat: remembered.data.possibleRepeat,
                                      }
                                    : undefined
                            }
                            onSelectReception={onHearing}
                            fallback={fallback}
                            onFallbackFocusLost={onFallbackFocusLost}
                        />
                    )
                }
            />
        </section>
    );
}
