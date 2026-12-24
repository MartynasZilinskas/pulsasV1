import { Resizable, ResizablePanel } from "@ui-sdk/react/resizable";
import { useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import {
    WorkspaceResizeHandle,
    workspaceGripWidth,
} from "../../components/ui/workspace-resize-handle";
import "./packet-split-layout.css";

const splitLayoutStyle = { "--workspace-grip-width": `${workspaceGripWidth}px` } as CSSProperties;

function clamp(width: number, min: number, max: number) {
    return Math.min(Math.max(width, min), max);
}

export function PacketSplitLayout({
    filters,
    details,
    detailsResizeLabel = "Resize reception details",
    preferredDetailsWidth,
    nodeOverview = false,
    children,
}: {
    filters?: ReactNode;
    details?: ReactNode;
    detailsResizeLabel?: string;
    preferredDetailsWidth?: number;
    nodeOverview?: boolean;
    children: ReactNode;
}) {
    const group = useRef<HTMLDivElement>(null);
    const unit = useRef<HTMLSpanElement>(null);
    const [{ width, rem, touch }, setGeometry] = useState({ width: 1024, rem: 16, touch: false });
    const [preferred, setPreferred] = useState<{ filters?: number; details?: number }>({});
    const [draft, setDraft] = useState<{ key: string; layout: number[] }>();

    useLayoutEffect(() => {
        const root = group.current;
        const probe = unit.current;
        if (!root || !probe) return;
        const coarse = window.matchMedia("(any-pointer: coarse)");
        const measure = () => {
            const width = root.getBoundingClientRect().width;
            const rem = probe.getBoundingClientRect().width;
            const touch = coarse.matches;
            setGeometry((current) =>
                current.width === width && current.rem === rem && current.touch === touch
                    ? current
                    : { width, rem, touch },
            );
        };
        const observer = new ResizeObserver(measure);
        observer.observe(root);
        observer.observe(probe);
        coarse.addEventListener("change", measure);
        measure();
        return () => {
            coarse.removeEventListener("change", measure);
            observer.disconnect();
        };
    }, []);

    const hasFilters = filters != null;
    const hasDetails = details != null;
    const canResize = hasFilters || hasDetails;
    const available = Math.max(
        1,
        width - workspaceGripWidth * (Number(hasFilters) + Number(hasDetails)),
    );
    const filterMin = hasFilters ? 14 * rem : 0;
    // Reserve five touch targets and a readable title even before drilling into a node.
    const detailMin = !hasDetails
        ? 0
        : touch && !nodeOverview
          ? Math.max(288, 18 * rem)
          : 13.5 * rem;
    const filterHeadroom = hasFilters ? 6 * rem : 0;
    const detailHeadroom = hasDetails ? (nodeOverview ? 30.5 : 9.5) * rem : 0;
    // Reserve a 34rem table at standard text size; enlarged text can scroll inside the table.
    const defaultSideSpace = (hasFilters ? 14.5 * rem : 0) + (hasDetails ? detailMin + rem : 0);
    const centerMin = Math.max(0, Math.min(34 * Math.min(rem, 16), available - defaultSideSpace));
    const headroom = Math.max(
        0,
        Math.min(available - filterMin - detailMin - centerMin, filterHeadroom + detailHeadroom),
    );
    // Split scarce room up front so a separator never has to move the opposite pane.
    const filterMax =
        filterMin +
        (hasFilters ? (headroom * filterHeadroom) / (filterHeadroom + detailHeadroom) : 0);
    const detailMax =
        detailMin +
        (hasDetails ? (headroom * detailHeadroom) / (filterHeadroom + detailHeadroom) : 0);
    const defaultFilters = clamp(width * 0.2, 14.5 * rem, 15.5 * rem);
    const filterWidth = clamp(
        preferred.filters === undefined ? defaultFilters : preferred.filters * rem,
        filterMin,
        filterMax,
    );
    // Leave room for the packet summary and scrollbar at the default split. Ignore
    // manual filter resizing here so moving one grip never moves the other.
    const defaultDetails =
        preferredDetailsWidth !== undefined
            ? Math.min(
                  preferredDetailsWidth,
                  available - (hasFilters ? defaultFilters : 0) - 43 * rem,
              )
            : nodeOverview
              ? 400
              : clamp(width * 0.19, 14.5 * rem, 17 * rem);
    const detailWidth = clamp(
        preferred.details === undefined ? defaultDetails : preferred.details * rem,
        detailMin,
        detailMax,
    );
    const percent = (size: number) => (size * 100) / available;
    const layoutKey = `${width}/${rem}/${hasFilters}/${detailMin}`;
    const layout =
        draft?.key === layoutKey
            ? draft.layout
            : [
                  percent(filterWidth),
                  percent(available - filterWidth - detailWidth),
                  percent(detailWidth),
              ];

    // Disabled SDK parts still appear in the agent snapshot; bind them only when there is a handle.
    return (
        <Resizable
            className="packets-split-layout"
            ref={group}
            layout={layout}
            style={splitLayoutStyle}
            disabled={!canResize}
            render={(props) =>
                canResize ? (
                    <div {...props} />
                ) : (
                    <div className="packets-split-layout packets-single-pane" ref={group}>
                        {props.children}
                    </div>
                )
            }
            step={percent(16)}
            largeStep={percent(48)}
            onLayoutChange={(next, { reason }) => {
                if (reason !== "resize") setDraft({ key: layoutKey, layout: next });
            }}
            onLayoutCommit={(next) => {
                const resizedFilters = (next[0] * available) / 100;
                const resizedDetails = (next[2] * available) / 100;
                setPreferred((current) => ({
                    filters:
                        Math.abs(resizedFilters - filterWidth) > 0.5
                            ? resizedFilters / rem
                            : current.filters,
                    details:
                        Math.abs(resizedDetails - detailWidth) > 0.5
                            ? resizedDetails / rem
                            : current.details,
                }));
                setDraft(undefined);
            }}
        >
            <span className="packets-split-unit" ref={unit} aria-hidden="true" />
            {canResize && (
                <ResizablePanel
                    className="packets-split-pane"
                    minSize={percent(filterMin)}
                    maxSize={percent(filterMax)}
                    hidden={!hasFilters}
                >
                    {filters}
                </ResizablePanel>
            )}
            {hasFilters && (
                <WorkspaceResizeHandle
                    className="packets-split-handle"
                    data-packets-resize="filters"
                    aria-label="Resize packet filters"
                />
            )}
            <ResizablePanel
                className="packets-split-pane"
                minSize={percent(centerMin)}
                render={(props) =>
                    canResize ? (
                        <div {...props} />
                    ) : (
                        <div className="packets-split-pane">{props.children}</div>
                    )
                }
            >
                {children}
            </ResizablePanel>
            {hasDetails && (
                <WorkspaceResizeHandle
                    className="packets-split-handle"
                    data-packets-resize="details"
                    aria-label={detailsResizeLabel}
                />
            )}
            {canResize && (
                <ResizablePanel
                    className="packets-split-pane"
                    minSize={percent(detailMin)}
                    maxSize={percent(detailMax)}
                    hidden={!hasDetails}
                >
                    {details}
                </ResizablePanel>
            )}
        </Resizable>
    );
}
