import { useSyncExternalStore } from "react";
import { lifecycleState, type MeshNodeRecord } from "./node-registry";

const listeners = new Set<() => void>();
let timer: number;

function subscribe(notify: () => void) {
    listeners.add(notify);
    if (listeners.size === 1) {
        timer = window.setInterval(() => listeners.forEach((listener) => listener()), 1000);
    }
    return () => {
        listeners.delete(notify);
        if (!listeners.size) window.clearInterval(timer);
    };
}

const idle = () => () => {};

export function useNodeLifecycle({ lifecycle }: MeshNodeRecord) {
    const state = useSyncExternalStore(lifecycle ? subscribe : idle, () =>
        lifecycle ? lifecycleState(lifecycle) : null,
    );
    return lifecycle && state ? { ...lifecycle, state } : null;
}
