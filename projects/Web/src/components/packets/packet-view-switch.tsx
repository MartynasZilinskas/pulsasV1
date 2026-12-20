import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import { Tooltip, TooltipContent, TooltipTrigger } from "@ui-sdk/react/tooltip";
import type { ReactElement, Ref } from "react";
import { tooltipHoverDelay } from "../ui/tooltip-delay";
import "../ui/badge.css";

type PacketMode = "groups" | "receptions";

export function PacketViewSwitch({
    mode,
    onModeChange,
    checkStatusId,
    groupsRef,
    receptionsRef,
}: {
    mode: PacketMode;
    onModeChange: (mode: PacketMode) => void;
    checkStatusId?: string;
    groupsRef: Ref<HTMLButtonElement>;
    receptionsRef: Ref<HTMLButtonElement>;
}) {
    return (
        <SegmentedControl
            className="packets-segments packets-view-switch"
            aria-label="Packet view"
            value={checkStatusId ? "groups" : mode}
            readOnly={Boolean(checkStatusId)}
            aria-describedby={checkStatusId}
            onValueChange={(next) => {
                if (next === "groups" || next === "receptions") onModeChange(next);
            }}
        >
            <PacketViewHint text="Group receptions by packet">
                <SegmentedControlItem value="groups" ref={groupsRef}>
                    {groupIcon}
                    <span className="ks-visually-hidden">Groups</span>
                </SegmentedControlItem>
            </PacketViewHint>
            <PacketViewHint text="Show each reception separately">
                <SegmentedControlItem value="receptions" ref={receptionsRef}>
                    {ungroupIcon}
                    <span className="ks-visually-hidden">Receptions</span>
                </SegmentedControlItem>
            </PacketViewHint>
        </SegmentedControl>
    );
}

function PacketViewHint({ text, children }: { text: string; children: ReactElement }) {
    return (
        <Tooltip type="description" delay={tooltipHoverDelay}>
            <TooltipTrigger render={children} />
            <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                {text}
            </TooltipContent>
        </Tooltip>
    );
}

const groupIcon = (
    <svg aria-hidden="true" focusable="false" viewBox="0 0 24 24" fill="currentColor">
        <path d="M6 4H2v16h4M18 4h4v16h-4" fill="none" stroke="currentColor" strokeWidth="2" />
        <circle cx="7" cy="12" r="1.75" />
        <circle cx="12" cy="12" r="1.75" />
        <circle cx="17" cy="12" r="1.75" />
    </svg>
);
const ungroupIcon = (
    <svg aria-hidden="true" focusable="false" viewBox="0 0 24 24" fill="currentColor">
        <circle cx="4" cy="12" r="2" />
        <circle cx="12" cy="12" r="2" />
        <circle cx="20" cy="12" r="2" />
    </svg>
);
