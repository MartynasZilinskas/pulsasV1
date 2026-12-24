import { Button } from "@ui-sdk/react/button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@ui-sdk/react/tooltip";
import type { ComponentPropsWithRef, ReactElement, ReactNode } from "react";
import { tooltipHoverDelay } from "./tooltip-delay";
import "./badge.css";
import "./panel.css";

export function Panel({ className = "", ...props }: ComponentPropsWithRef<"section">) {
    return <section {...props} className={`panel ${className}`} />;
}

type PanelHeaderProps = Omit<ComponentPropsWithRef<"header">, "children" | "title"> & {
    title: ReactElement;
    leading?: ReactNode;
    middle?: ReactNode;
    trailing?: ReactNode;
};

export function PanelHeader({
    title,
    leading,
    middle,
    trailing,
    className = "",
    ...props
}: PanelHeaderProps) {
    return (
        <header {...props} className={`panel-header ${className}`}>
            {leading ? <div className="panel-header-edge">{leading}</div> : null}
            <div className="panel-header-main">
                <div className="panel-header-title">{title}</div>
                {middle ? <div className="panel-header-middle">{middle}</div> : null}
            </div>
            {trailing ? <div className="panel-header-edge">{trailing}</div> : null}
        </header>
    );
}

export function PanelActionBar({ className = "", ...props }: ComponentPropsWithRef<"div">) {
    return <div {...props} className={`panel-action-bar ${className}`} />;
}

export function PanelActionGroup({
    align = "start",
    className = "",
    ...props
}: ComponentPropsWithRef<"div"> & { align?: "start" | "end" }) {
    return (
        <div
            role="group"
            {...props}
            className={`panel-action-group ${className}`}
            data-align={align}
        />
    );
}

export function PanelBody({
    scrollable = true,
    inset = true,
    className = "",
    ...props
}: ComponentPropsWithRef<"div"> & { scrollable?: boolean; inset?: boolean }) {
    return (
        <div
            {...props}
            className={`panel-body ${className}`}
            data-scrollable={scrollable ? "" : undefined}
            data-inset={inset ? "" : undefined}
        />
    );
}

type PanelSectionProps = Omit<ComponentPropsWithRef<"section">, "title"> & {
    title?: ReactElement;
    trailing?: ReactNode;
};

export function PanelSection({
    title,
    trailing,
    children,
    className = "",
    ...props
}: PanelSectionProps) {
    const hasTrailing = trailing != null && typeof trailing !== "boolean";
    return (
        <section {...props} className={`panel-section ${className}`}>
            {title || hasTrailing ? (
                <div className="panel-section-heading">
                    {title && <div className="panel-section-title">{title}</div>}
                    {hasTrailing && <div className="panel-section-trailing">{trailing}</div>}
                </div>
            ) : null}
            {children}
        </section>
    );
}

type PanelIconButtonProps = Omit<
    ComponentPropsWithRef<typeof Button>,
    "aria-label" | "children" | "className" | "title"
> & {
    label: string;
    tooltip?: string;
    showLabel?: boolean;
    children: ReactNode;
    className?: string;
};

export function PanelIconButton({
    label,
    tooltip,
    showLabel,
    children,
    className = "",
    ...props
}: PanelIconButtonProps) {
    return (
        <Tooltip type={tooltip ? "description" : "label"} delay={tooltipHoverDelay}>
            <TooltipTrigger
                render={
                    <Button
                        focusableWhenDisabled
                        {...props}
                        aria-label={label}
                        className={`panel-icon-button ${className}`}
                    >
                        {showLabel && <span className="panel-icon-button-label">{label}</span>}
                        <span className="panel-icon" aria-hidden="true">
                            {children}
                        </span>
                    </Button>
                }
            />
            <TooltipContent className="ks-badge-tooltip" collisionPadding={8}>
                {tooltip ?? label}
            </TooltipContent>
        </Tooltip>
    );
}
