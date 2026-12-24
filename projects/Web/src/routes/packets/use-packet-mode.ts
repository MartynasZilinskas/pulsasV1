import { useLocation } from "@tanstack/react-router";
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import {
    clearGroup,
    investigationSearchParams,
    packetMode,
    useInvestigationSearch,
} from "../../receptions/investigation-search";
import { useSelectedReception } from "./use-group-evidence";
import type { useGroupHistory } from "./use-group-history";
import type { TrafficList } from "./packet-traffic-receptions";
import type { PacketTrafficWorkspaceData } from "./packet-traffic-workspace";

type PacketList = TrafficList & { mode: "groups" | "receptions"; loadedReceptions: number };
type Chart = Pick<PacketTrafficWorkspaceData, "histogram" | "buckets">;

function staticList({
    mode,
    rows,
    resetKey,
    referenceTime,
    hasMore,
    statusLabels,
    loadedReceptions,
}: PacketList): PacketList {
    return {
        mode,
        rows,
        resetKey,
        referenceTime,
        hasMore,
        statusLabels,
        loadedReceptions,
        historyReady: true,
        isLoadingMore: false,
        loadMore: () => {},
    };
}

export function usePacketPresentation(
    list: PacketList,
    scope: string,
    selectedId?: string,
    chart?: Chart,
) {
    // Capture the last committed presentation, not just clicks on the mode switch:
    // a parent link or history navigation can change modes without calling setMode.
    const last = useRef<{
        scope: string;
        mode: PacketList["mode"];
        switching: boolean;
        switchingChart: boolean;
        view?: { list: PacketList; selectedId?: string };
        preset?: string;
        histogram?: PacketTrafficWorkspaceData["previousHistogram"];
    }>(null);
    const outgoing = last.current?.scope === scope ? last.current : undefined;
    const changed = outgoing?.mode !== list.mode;
    const previousView =
        !list.historyReady && !list.error && (changed || outgoing?.switching)
            ? outgoing?.view
            : undefined;
    const histogram = chart?.histogram;
    const previousHistogram =
        histogram &&
        (previousView || histogram.loading) &&
        outgoing?.preset === histogram.preset &&
        (changed || outgoing.switchingChart)
            ? outgoing.histogram
            : undefined;
    useLayoutEffect(() => {
        last.current = {
            scope,
            mode: list.mode,
            switching: !!previousView,
            switchingChart: !!previousHistogram,
            view:
                previousView ??
                (list.historyReady ? { list: staticList(list), selectedId } : undefined),
            preset: histogram?.preset,
            histogram:
                previousHistogram ??
                (chart && histogram && !histogram.loading && !histogram.failed
                    ? { mode: list.mode, buckets: chart.buckets, sampledAt: histogram.sampledAt }
                    : undefined),
        };
    });
    return { previousView, previousHistogram };
}

export function usePacketMode(
    row: PacketTableRow | undefined,
    detail: ReturnType<typeof useGroupHistory>["detail"],
    completeGroup = false,
) {
    const { search, updateSearch } = useInvestigationSearch();
    const mode = packetMode(search);
    const location = useLocation();
    const inspected = search.reception ?? location.state.inspectedReception;
    // Removing an unavailable path replaces the history key, not the investigation or
    // the remembered reception whose membership is being checked.
    const key = JSON.stringify([
        location.state.__TSR_index,
        location.state.packetSearchSubmission,
        investigationSearchParams({
            ...search,
            reception: inspected,
            path: undefined,
            inspect: undefined,
        }),
    ]);
    const [requested, setRequested] = useState<{ key: string; path?: string }>();
    const waiting = requested?.key === key && (!search.path || requested.path === search.path);
    const remembered = useSelectedReception(
        search.group,
        completeGroup || search.evidence === "all",
        inspected,
    );
    const absent = detail.isSuccess && !detail.isFetching && detail.data === null;
    const verify = !absent && inspected;
    const checkingMembership = verify && (!remembered.isSuccess || remembered.isFetching);
    const membership = verify && remembered.data?.matchesSelection ? remembered.data : null;
    const check = checkingMembership ? remembered : detail;
    const checking =
        search.group &&
        (checkingMembership || (!membership && (!detail.isSuccess || detail.isFetching)));

    const reception = search.group
        ? (membership?.id ?? detail.data?.group?.firstReceptionId)
        : search.reception;
    const group = row?.sharedPayloadId ?? undefined;
    const setMode = useCallback(
        (next: "groups" | "receptions") => {
            if (next === mode) return;
            if (checking) {
                setRequested({ key, path: search.path });
                return;
            }
            setRequested(undefined);
            updateSearch((current) => ({
                ...current,
                ...clearGroup,
                packetMode: next,
                reception,
                group: next === "groups" ? group : undefined,
            }));
        },
        [mode, checking, key, search.path, updateSearch, group, reception],
    );
    useEffect(() => {
        if (requested && !waiting) setRequested(undefined);
        else if (waiting && !checking) setMode("receptions");
    });
    const modeCheck = waiting
        ? {
              failed: check.isError && !check.isFetching,
              retry: () => {
                  void check.refetch();
              },
              cancel: () => setRequested(undefined),
          }
        : undefined;
    return { setMode, modeCheck, remembered };
}
