import { createStore } from "zustand/vanilla";
import type { LiveReceptionFragment } from "../generated/graphql.ts";

const capacity = 500;
export const liveReceptions = createStore<{
    receptions: readonly LiveReceptionFragment[];
    evicted: boolean;
}>(() => ({ receptions: [], evicted: false }));

export function retainLiveReception(reception: LiveReceptionFragment) {
    const { receptions, evicted } = liveReceptions.getState();
    if (receptions.some(({ id }) => id === reception.id)) return;
    liveReceptions.setState({
        receptions: [reception, ...receptions.slice(0, capacity - 1)],
        evicted: evicted || receptions.length === capacity,
    });
}
