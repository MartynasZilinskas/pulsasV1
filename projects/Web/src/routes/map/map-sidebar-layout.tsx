import { Collapsible } from "@ui-sdk/react/collapsible";
import { Resizable, ResizablePanel } from "@ui-sdk/react/resizable";
import { useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { WorkspaceResizeHandle } from "../../components/ui/workspace-resize-handle";

const sidebarGripWidth = 24;
const splitStyle = { "--workspace-grip-width": `${sidebarGripWidth}px` } as CSSProperties;

export function MapSidebarLayout({
    desktop,
    open,
    onOpenChange,
    children,
}: {
    desktop: boolean;
    open: boolean;
    onOpenChange: (open: boolean) => void;
    children: ReactNode;
}) {
    const group = useRef<HTMLDivElement>(null);
    const [preferredWidth, setPreferredWidth] = useState(320);
    const [available, setAvailable] = useState(1024);

    useLayoutEffect(() => {
        const root = group.current;
        if (!desktop || !root) return;
        const measure = () => {
            const width = root.getBoundingClientRect().width - sidebarGripWidth;
            if (width > 0 && width !== available) setAvailable(width);
        };
        const observer = new ResizeObserver(measure);
        observer.observe(root);
        measure();
        return () => observer.disconnect();
    }, [desktop, available]);

    // Keep the map center clear even when the sidebar is fully extended.
    const maximum = Math.min(480, available * 0.45);
    const percent = (size: number) => (size * 100) / available;
    const sidebar = percent(Math.min(preferredWidth, maximum));

    return (
        <Resizable
            className="map-sidebar-layout"
            aria-label="Map sidebar layout"
            ref={group}
            style={splitStyle}
            disabled={!desktop || !open}
            layout={desktop ? [sidebar, 100 - sidebar] : [100, 0]}
            step={percent(16)}
            largeStep={percent(48)}
            onLayoutChange={([next], { reason }) => {
                if (reason !== "resize") setPreferredWidth((next * available) / 100);
            }}
        >
            <ResizablePanel
                className="map-sidebar-pane"
                minSize={desktop ? "272px" : 0}
                maxSize={desktop ? percent(maximum) : 100}
            >
                <Collapsible
                    className="map-workspace-nodes"
                    open={open}
                    onOpenChange={onOpenChange}
                >
                    {children}
                </Collapsible>
            </ResizablePanel>
            {desktop && (
                <WorkspaceResizeHandle
                    className="map-sidebar-resize"
                    aria-label="Resize map sidebar"
                />
            )}
            <ResizablePanel aria-hidden="true" />
        </Resizable>
    );
}
