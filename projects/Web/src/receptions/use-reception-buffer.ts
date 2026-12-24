import { startTransition, useEffect, useState } from "react";
import { useStore } from "zustand";
import { packetTimeline } from "./live-packet-receptions";
import { packetFeed, type liveReceptions } from "./live-receptions";

// The tables and rolling histogram share a render window. Map playback is immediate.
const pending = new Set<() => void>();
let timer: number | undefined;

function scheduleReceptionUpdate(publish: () => void) {
    pending.add(publish);
    timer ??= window.setTimeout(() => {
        timer = undefined;
        startTransition(() => {
            for (const update of pending) update();
        });
        pending.clear();
    }, 125);
}

function cancelReceptionUpdate(publish: () => void) {
    pending.delete(publish);
    if (!pending.size) {
        window.clearTimeout(timer);
        timer = undefined;
    }
}

export function usePacketFeed(enabled: boolean) {
    const markers = useStore(packetTimeline, (state) => (enabled ? state : null));
    const live = useReceptionBuffer(packetFeed, enabled, markers);
    return { markers, live };
}

export function useReceptionBuffer(
    buffer: typeof liveReceptions,
    enabled: boolean,
    boundary?: ReturnType<typeof packetTimeline.getState> | null,
) {
    const source = enabled ? buffer : null;
    const [snapshot, setSnapshot] = useState(() => ({
        source,
        boundary,
        value: source?.getState(),
    }));
    // A pause or disconnect must include every event up to the marker, even mid-batch.
    if (source !== snapshot.source || boundary !== snapshot.boundary)
        setSnapshot({ source, boundary, value: source?.getState() });

    useEffect(() => {
        if (!source) return;
        // Publish the snapshot itself, so unrelated renders cannot pull in a newer
        // batch synchronously while the user is dragging or scrolling.
        const publish = () => {
            const value = source.getState();
            setSnapshot((previous) =>
                previous.value === value ? previous : { ...previous, value },
            );
        };
        const stop = source.subscribe(() => scheduleReceptionUpdate(publish));
        publish();
        return () => {
            stop();
            cancelReceptionUpdate(publish);
        };
    }, [source]);
    return snapshot.value ?? null;
}
