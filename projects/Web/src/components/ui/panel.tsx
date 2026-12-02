import type { ComponentPropsWithRef, ReactElement, ReactNode } from "react";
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
