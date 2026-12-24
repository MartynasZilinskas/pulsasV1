import type { Client } from "graphql-ws";
import { createStore } from "zustand/vanilla";

type LiveActivityState = {
    packetLivePaused: boolean;
    setPacketLivePaused: (paused: boolean) => void;
    activityPaused: boolean;
    setActivityPaused: (paused: boolean) => void;
    transportStatus: "idle" | "connecting" | "connected" | "disconnected";
    disconnectedAt?: number;
    socketClient: Client | undefined;
};

export const liveActivityStore = createStore<LiveActivityState>((set) => ({
    packetLivePaused: false,
    setPacketLivePaused: (packetLivePaused) => set({ packetLivePaused }),
    activityPaused: false,
    setActivityPaused: (activityPaused) => set({ activityPaused }),
    transportStatus: "idle",
    socketClient: undefined,
}));
