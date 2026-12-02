import { Toggle } from "@ui-sdk/react/toggle";
import { useId } from "react";
import type { PreviewFlow } from "../../src/components/map/map-preview-flow";
import { regionalMapAnchors } from "../../src/routes/map/regional-map-fixture";

const regionalStops = regionalMapAnchors.flatMap(({ id, coordinates }) =>
    coordinates ? [{ id, coordinates }] : [],
);

export function createRegionalFlow() {
    let seed = 41078;
    const index = () => {
        seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
        return Math.floor((seed / 2 ** 32) * regionalStops.length);
    };
    return (id: string): PreviewFlow => {
        const stops = [regionalStops[index()]];
        while (stops.length < 3) {
            let next = index();
            // Colocated fixture nodes must not turn a packet hop into a zero-length trail.
            while (
                stops.some(
                    ({ coordinates: [longitude, latitude] }) =>
                        longitude === regionalStops[next].coordinates[0] &&
                        latitude === regionalStops[next].coordinates[1],
                )
            ) {
                next = (next + 1) % regionalStops.length;
            }
            stops.push(regionalStops[next]);
        }
        return { id, stops };
    };
}

type Props = {
    ready: boolean;
    running: boolean;
    reduced: boolean;
    onToggle: () => void;
};

export function RegionalTrafficControl({ ready, running, reduced, onToggle }: Props) {
    const motionHint = useId();

    return (
        <div className="ks-map-traffic-control">
            <Toggle
                className="map-preview-button"
                pressed={running}
                disabled={!ready}
                onPressedChange={onToggle}
                aria-describedby={reduced ? motionHint : undefined}
            >
                Simulated traffic
            </Toggle>
            {reduced && <span id={motionHint}>Routes shown without animation.</span>}
        </div>
    );
}
