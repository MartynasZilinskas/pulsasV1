import { ReceptionPacketOverview } from "../../src/components/packets/reception-packet-overview";
import { getPacketOverview } from "../../src/routes/packets/packet-overview-fixtures";
import { PacketTrafficWorkspace } from "../../src/routes/packets/packet-traffic-workspace";
import { usePacketTrafficDemo } from "../../src/routes/packets/use-packet-traffic-demo";
import "../../src/routes/packets/page.css";

export function PacketTrafficDemoWorkspace() {
    const traffic = usePacketTrafficDemo();
    return (
        <section className="packets-page" aria-label="Packets workspace">
            <h1 className="ks-visually-hidden">Packets</h1>
            <PacketTrafficWorkspace
                traffic={{
                    ...traffic,
                    matchesReception: (row) => traffic.matchesReception(row.id),
                }}
                renderOverview={(row, onHearing) => (
                    <ReceptionPacketOverview
                        overview={getPacketOverview(row)}
                        now={traffic.referenceTime}
                        onSelectReception={onHearing}
                        fixture
                    />
                )}
            />
        </section>
    );
}
