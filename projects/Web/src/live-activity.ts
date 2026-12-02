import { createStore } from "zustand/vanilla";

type LiveActivityState = {
    activityPaused: boolean;
    setActivityPaused: (paused: boolean) => void;
    transportStatus: "idle" | "connecting" | "connected" | "disconnected";
};

export const liveActivityStore = createStore<LiveActivityState>((set) => ({
    activityPaused: false,
    setActivityPaused: (activityPaused) => set({ activityPaused }),
    transportStatus: "idle",
}));
