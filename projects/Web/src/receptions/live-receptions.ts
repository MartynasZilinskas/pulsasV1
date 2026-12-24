import { createStore } from "zustand/vanilla";
import type { LivePacketReceptionsSubscription } from "../generated/graphql.ts";
import { liveActivityStore } from "../live-activity.ts";
import { mergeLastReceived } from "../nodes/use-last-received.ts";

export const liveCapacity = 500;
export type LivePacket = NonNullable<
    LivePacketReceptionsSubscription["meshPacketReceptionProcessed"]
>;
type Buffer = {
    receptions: readonly LivePacket[];
    evicted: boolean;
};
export const liveReceptions = createStore<Buffer>(() => ({ receptions: [], evicted: false }));
export const packetFeed = createStore<Buffer>(() => ({ receptions: [], evicted: false }));

function retain(buffer: typeof liveReceptions, reception: LivePacket) {
    const { receptions, evicted } = buffer.getState();
    if (receptions.some(({ id }) => id === reception.id)) return false;
    buffer.setState({
        receptions: [reception, ...receptions.slice(0, liveCapacity - 1)],
        evicted: evicted || receptions.length === liveCapacity,
    });
    return true;
}

export function retainLiveReception(reception: LivePacket) {
    if (!retain(liveReceptions, reception)) return;
    const { packet, arrivedAt } = reception;
    const payload = packet.__typename === "MeshPacket" ? packet.payload : null;
    if (
        payload?.__typename === "AdvertPayload" &&
        payload.signatureStatus === "VERIFIED" &&
        payload.publicKey &&
        /^[\da-f]{64}$/i.test(payload.publicKey)
    ) {
        mergeLastReceived([{ publicKey: payload.publicKey, lastReceivedAt: arrivedAt }]);
    }
    // Pausing the packet display does not pause the histogram or node arrivals.
    if (!liveActivityStore.getState().packetLivePaused) retain(packetFeed, reception);
}
