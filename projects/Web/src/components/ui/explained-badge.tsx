import { Tooltip, TooltipContent, TooltipTrigger, type TooltipProps } from "@ui-sdk/react/tooltip";
import type { ComponentProps } from "react";
import { tooltipHoverDelay } from "./tooltip-delay";
import "./badge.css";

export function ExplainedBadge({
    explanation,
    className,
    tooltip,
    ...props
}: ComponentProps<typeof TooltipTrigger> & {
    explanation: string;
    className?: string;
    tooltip?: Pick<TooltipProps, "open" | "onOpenChange" | "delay">;
}) {
    return (
        <Tooltip type="description" delay={tooltipHoverDelay} toggleable {...tooltip}>
            <TooltipTrigger
                className={`ks-badge ks-explained-badge${className ? ` ${className}` : ""}`}
                {...props}
            />
            <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                {explanation}
            </TooltipContent>
        </Tooltip>
    );
}
