import { PacketOverview } from "./packet-overview";
import { PacketTrafficWorkspace } from "./packet-traffic-workspace";
import { usePacketTraffic } from "./use-packet-traffic";
import "./page.css";

export default function PacketsPage() {
    const traffic = usePacketTraffic();
    return (
        <section className="packets-page" aria-label="Packets workspace">
            <h1 className="ks-visually-hidden">Packets</h1>
            <PacketTrafficWorkspace
                traffic={traffic}
                renderOverview={(row, onHearing, fallback, onFallbackFocusLost) => (
                    <PacketOverview
                        row={row}
                        onSelectReception={onHearing}
                        fallback={fallback}
                        onFallbackFocusLost={onFallbackFocusLost}
                    />
                )}
            />
        </section>
    );
}
