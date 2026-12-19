import { Tooltip, TooltipContent, TooltipTrigger } from "@ui-sdk/react/tooltip";
import type { ReactElement } from "react";
import { tooltipHoverDelay } from "../../components/ui/tooltip-delay";
import "../../components/ui/badge.css";

export function NodeHint({ text, children }: { text: string; children: ReactElement }) {
    return (
        <Tooltip type="description" delay={tooltipHoverDelay}>
            <TooltipTrigger render={children} />
            <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                {text}
            </TooltipContent>
        </Tooltip>
    );
}
