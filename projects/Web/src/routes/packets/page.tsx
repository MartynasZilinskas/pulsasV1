import { useRouter } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";
import type { PacketTableRow } from "../../components/packets/packet-table";
import { useInvestigationSearch } from "../../receptions/investigation-search";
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
    const traffic = useAnchoredReceptions(usePacketTraffic(), search, historyNavigation);
    const rows: TrafficList["rows"] = traffic.rows;
    const listed = rows.find(
        (row): row is PacketTableRow => !("status" in row) && row.id === search.reception,
    );
    // Keep summary facts when the selected reception leaves the filtered or loaded list.
    const lastKnownFacts = useRef<PacketTableRow>(null);
    const known =
        listed ?? (lastKnownFacts.current?.id === search.reception ? lastKnownFacts.current : null);
    const detail = useReceptionDetail(search.reception, !known);
    const resolved = useMemo(() => detail.data && receptionRow(detail.data), [detail.data]);
    const unresolvedStatus = detail.isFetching || detail.isPending ? "loading" : detail.status;
    const unresolvedDetails = useMemo(
        () => <ReceptionDetailStatus status={unresolvedStatus} retry={detail.refetch} />,
        [unresolvedStatus, detail.refetch],
    );
    const row = known ?? resolved ?? undefined;
    useEffect(() => {
        if (row) lastKnownFacts.current = row;
        else if (lastKnownFacts.current?.id !== search.reception) lastKnownFacts.current = null;
    }, [row, search.reception]);
    return (
        <section className="packets-page" aria-label="Packets workspace">
            <h1 className="ks-visually-hidden">Packets</h1>
            <PacketTrafficWorkspace
                traffic={traffic}
                selection={{
                    id: search.reception,
                    row,
                    unresolvedDetails,
                    historyNavigation,
                    onClear: () =>
                        updateSearch((current) => ({ ...current, reception: undefined }), {
                            replace: true,
                        }),
                    onChange: (next, replace) => {
                        lastKnownFacts.current = next;
                        const reception = next.id;
                        updateSearch((current) => ({ ...current, reception, node: undefined }), {
                            replace,
                        });
                    },
                }}
                renderOverview={(row, onHearing, fallback, onFallbackFocusLost) => (
                    <PacketOverview
                        id={row.id}
                        onSelectReception={onHearing}
                        fallback={fallback}
                        onFallbackFocusLost={onFallbackFocusLost}
                    />
                )}
            />
        </section>
    );
}
