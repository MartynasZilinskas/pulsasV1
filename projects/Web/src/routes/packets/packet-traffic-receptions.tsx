import { PacketReceptionCards } from "../../components/packets/packet-reception-cards";
import { PacketTable, type PacketTableRow } from "../../components/packets/packet-table";
import type { usePacketTrafficDemo } from "./use-packet-traffic-demo";

export const trafficTimeZone = "Europe/Vilnius";
export const trafficTimeZoneLabel = "Vilnius";
const sampleStatusLabels = {
    live: "Sample receptions",
    resumed: "Fixture resumed",
    "lost-connection": "Fixture connection gap",
};

type TrafficList = Pick<
    ReturnType<typeof usePacketTrafficDemo>,
    "rows" | "referenceTime" | "resetKey" | "hasMore" | "isLoadingMore" | "loadMore"
>;

export function PacketTrafficReceptions({
    traffic: { rows, referenceTime, resetKey, hasMore, isLoadingMore, loadMore },
    selectedId,
    onActivate,
    heading,
    compact,
    opensDialog,
    passiveCells,
    onNavigate,
    selectionControls,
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
}) {
    const list = {
        rows,
        referenceTime,
        resetKey,
        hasMore,
        isLoadingMore,
        loadMore,
        selectedId,
        onActivate,
        timeZone: trafficTimeZone,
        timeZoneLabel: trafficTimeZoneLabel,
    };
    return heading ? (
        <PacketReceptionCards {...list} heading={heading} statusLabels={sampleStatusLabels} />
    ) : (
        <PacketTable
            {...list}
            compact={compact}
            opensDialog={opensDialog}
            passiveCells={passiveCells}
            onNavigate={onNavigate}
            selectionControls={selectionControls}
            statusLabels={sampleStatusLabels}
        />
    );
}
