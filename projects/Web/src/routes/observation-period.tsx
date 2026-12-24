import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import "./packets/packet-traffic-workspace.css";
import "./observation-period.css";

const days = { "24h": 1, "7d": 7, "30d": 30 };
export type Period = keyof typeof days;

export function observationRange(period: Period) {
    const end = Date.now();
    return {
        from: new Date(end - days[period] * 86_400_000).toISOString(),
        to: new Date(end).toISOString(),
    };
}

export function ObservationPeriod({
    label,
    value,
    onChange,
}: {
    label: string;
    value: Period;
    onChange: (value: Period) => void;
}) {
    return (
        <SegmentedControl<Period>
            className="packets-segments observation-period"
            aria-label={label}
            value={value}
            onValueChange={(next) => {
                if (next) onChange(next);
            }}
        >
            {Object.keys(days).map((period) => (
                <SegmentedControlItem key={period} value={period}>
                    {period}
                </SegmentedControlItem>
            ))}
        </SegmentedControl>
    );
}
