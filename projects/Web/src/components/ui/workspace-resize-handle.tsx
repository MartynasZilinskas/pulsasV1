import { ResizableHandle } from "@ui-sdk/react/resizable";
import type { ComponentProps } from "react";
import "./workspace-resize-handle.css";

export const workspaceGripWidth = 8;

export function WorkspaceResizeHandle({
    className = "",
    ...props
}: Omit<ComponentProps<typeof ResizableHandle>, "children" | "className"> & {
    className?: string;
}) {
    return (
        <ResizableHandle {...props} className={`workspace-resize-handle ${className}`}>
            <svg viewBox="0 0 6 18" aria-hidden="true" focusable="false" fill="currentColor">
                <circle cx="1.35" cy="4" r="1.1" />
                <circle cx="4.65" cy="4" r="1.1" />
                <circle cx="1.35" cy="9" r="1.1" />
                <circle cx="4.65" cy="9" r="1.1" />
                <circle cx="1.35" cy="14" r="1.1" />
                <circle cx="4.65" cy="14" r="1.1" />
            </svg>
        </ResizableHandle>
    );
}
