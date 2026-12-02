import { PacketTrafficWorkspace } from "./packet-traffic-workspace";
import "./page.css";

export default function PacketsPage() {
    return (
        <section className="packets-page" aria-label="Packets workspace">
            <h1 className="ks-visually-hidden">Packets</h1>
            <PacketTrafficWorkspace />
        </section>
    );
}
