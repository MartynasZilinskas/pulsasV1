import { PacketReceptionCards } from "../../components/packets/packet-reception-cards";
import {
    PacketTable,
    type PacketTableRow,
    type PacketTableStatusRow,
} from "../../components/packets/packet-table";

export const trafficTimeZone = "Europe/Vilnius";
export const trafficTimeZoneLabel = "Vilnius";
const sampleStatusLabels = {
    live: "Sample receptions",
    resumed: "Fixture resumed",
    "lost-connection": "Fixture connection gap",
};

export type TrafficList = {
    mode?: "groups" | "receptions";
    rows: readonly (PacketTableRow | PacketTableStatusRow)[];
    onProtectedRows?: (ids: ReadonlySet<string>) => void;
    onJumpToStart?: () => void;
    referenceTime: string;
    resetKey: string;
    paginationKey?: number;
    historyReady?: boolean;
    hasMore: boolean;
    isLoadingMore: boolean;
    isLoading?: boolean;
    error?: string;
    retry?: () => void;
    loadMore: (() => void) | undefined;
    loadNewer?: () => void;
    isLoadingNewer?: boolean;
    anchorState?: "probing" | "miss" | "ready";
    statusLabels?: Partial<Record<PacketTableStatusRow["status"], string>>;
};

export function PacketTrafficReceptions({
    traffic,
    selectedId,
    onActivate,
    heading,
    compact,
    opensDialog,
    passiveCells,
    onNavigate,
    selectionControls,
    preserveScroll,
}: {
    traffic: TrafficList;
    selectedId?: string;
    onActivate: (row: PacketTableRow) => void;
    heading?: string;
    compact?: boolean;
    opensDialog?: boolean;
    passiveCells?: boolean;
    onNavigate?: (row: PacketTableRow) => void;
    selectionControls?: string;
    preserveScroll?: boolean;
}) {
    const list = {
        groups: traffic.mode === "groups",
        rows: traffic.rows,
        onProtectedRows: traffic.onProtectedRows,
        onJumpToStart: traffic.onJumpToStart,
        referenceTime: traffic.referenceTime,
        resetKey: traffic.resetKey,
        historyReady: traffic.historyReady,
        hasMore: traffic.hasMore,
        isLoadingMore: traffic.isLoadingMore,
        isLoading: traffic.isLoading,
        error: traffic.error,
        retry: traffic.retry,
        loadMore: traffic.loadMore,
        loadNewer: traffic.loadNewer,
        isLoadingNewer: traffic.isLoadingNewer,
        preserveTop: traffic.anchorState === "ready",
        selectedId,
        onActivate,
        preserveScroll,
        statusLabels:
            traffic.mode === "groups"
                ? {
                      ...traffic.statusLabels,
                      live: "Live groups",
                      "history-gap": "Earlier live groups not retained",
                  }
                : (traffic.statusLabels ?? sampleStatusLabels),
        timeZone: trafficTimeZone,
        timeZoneLabel: trafficTimeZoneLabel,
    };
    return heading ? (
        <PacketReceptionCards {...list} heading={heading} />
    ) : (
        <PacketTable
            {...list}
            paginationKey={traffic.paginationKey}
            compact={compact}
            opensDialog={opensDialog}
            passiveCells={passiveCells}
            onNavigate={onNavigate}
            selectionControls={selectionControls}
        />
    );
}
