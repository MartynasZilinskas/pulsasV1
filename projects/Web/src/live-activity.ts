import type { Client } from "graphql-ws";
import { createStore } from "zustand/vanilla";

type LiveActivityState = {
    activityPaused: boolean;
    setActivityPaused: (paused: boolean) => void;
    transportStatus: "idle" | "connecting" | "connected" | "disconnected";
    disconnectedAt?: number;
    socketClient: Client | undefined;
};

export const liveActivityStore = createStore<LiveActivityState>((set) => ({
    activityPaused: false,
    setActivityPaused: (activityPaused) => set({ activityPaused }),
    transportStatus: "idle",
    socketClient: undefined,
}));
