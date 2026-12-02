import { Resizable, ResizablePanel } from "@ui-sdk/react/resizable";
import { useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import {
    WorkspaceResizeHandle,
    workspaceGripWidth,
} from "../../components/ui/workspace-resize-handle";

const splitStyle = { "--workspace-grip-width": `${workspaceGripWidth}px` } as CSSProperties;

export function ChannelsSplitLayout({
    phone,
    directory,
    evidence,
    children,
}: {
    phone: boolean;
    directory: ReactNode;
    evidence?: ReactNode;
    children: ReactNode;
}) {
    const group = useRef<HTMLDivElement>(null);
    const unit = useRef<HTMLSpanElement>(null);
    const [{ width, rem }, setGeometry] = useState({ width: 1024, rem: 16 });
    const [preferred, setPreferred] = useState({ directory: 16, evidence: 18 });
    const [draft, setDraft] = useState<{ key: string; layout: number[] }>();
    const hasEvidence = evidence != null;

    useLayoutEffect(() => {
        const root = group.current;
        const probe = unit.current;
        if (!root || !probe) return;
        const measure = () => {
            const width = root.getBoundingClientRect().width;
            const rem = probe.getBoundingClientRect().width;
            setGeometry((current) =>
                current.width === width && current.rem === rem ? current : { width, rem },
            );
        };
        const observer = new ResizeObserver(measure);
        observer.observe(root);
        observer.observe(probe);
        measure();
        return () => observer.disconnect();
    }, []);

    const available = Math.max(1, width - workspaceGripWidth * (hasEvidence ? 2 : 1));
    // Divide the room left after the timeline and each side's minimum so one grip does not resize the opposite side.
    const directoryMin = 12;
    const evidenceMin = 16;
    const minimumTimeline = 24 * Math.min(rem, 16);
    const headroom = Math.max(
        0,
        (available - minimumTimeline) / rem - directoryMin - (hasEvidence ? evidenceMin : 0),
    );
    const maxDirectory = directoryMin + Math.min(8, hasEvidence ? (headroom * 8) / 19 : headroom);
    const maxEvidence = evidenceMin + Math.min(11, (headroom * 11) / 19);
    const directoryWidth = Math.min(preferred.directory, maxDirectory) * rem;
    const evidenceWidth = hasEvidence ? Math.min(preferred.evidence, maxEvidence) * rem : 0;
    const percent = (size: number) => (size * 100) / available;
    const layoutKey = `${available}/${rem}/${phone}/${hasEvidence}`;
    const layout =
        draft?.key === layoutKey
            ? draft.layout
            : [
                  percent(directoryWidth),
                  percent(available - directoryWidth - evidenceWidth),
                  percent(evidenceWidth),
              ];

    return (
        <Resizable
            className="channels-split"
            ref={group}
            layout={phone ? [0, 100, 0] : layout}
            style={splitStyle}
            disabled={phone}
            render={(props) =>
                phone ? (
                    <div className="channels-split" ref={group}>
                        {props.children}
                    </div>
                ) : (
                    <div {...props} />
                )
            }
            step={percent(rem)}
            largeStep={percent(3 * rem)}
            onLayoutChange={(next, { reason }) => {
                if (reason !== "resize") setDraft({ key: layoutKey, layout: next });
            }}
            onLayoutCommit={(next) => {
                setPreferred((current) => ({
                    directory:
                        Math.abs(next[0] - percent(directoryWidth)) > 0.05
                            ? (next[0] * available) / (100 * rem)
                            : current.directory,
                    evidence:
                        hasEvidence && Math.abs(next[2] - percent(evidenceWidth)) > 0.05
                            ? (next[2] * available) / (100 * rem)
                            : current.evidence,
                }));
                setDraft(undefined);
            }}
        >
            <span className="channels-split-unit" ref={unit} aria-hidden="true" />
            <ResizablePanel
                className="channels-split-pane channels-directory-pane"
                minSize={phone ? 0 : percent(directoryMin * rem)}
                maxSize={phone ? 100 : percent(maxDirectory * rem)}
                render={(props) =>
                    phone ? (
                        <div className="channels-split-pane channels-directory-pane">
                            {props.children}
                        </div>
                    ) : (
                        <div {...props} />
                    )
                }
            >
                {directory}
            </ResizablePanel>
            {!phone && <WorkspaceResizeHandle aria-label="Resize channel directory" />}
            <ResizablePanel
                className="channels-split-pane channels-thread-pane"
                render={(props) =>
                    phone ? (
                        <div className="channels-split-pane channels-thread-pane">
                            {props.children}
                        </div>
                    ) : (
                        <div {...props} />
                    )
                }
            >
                {children}
            </ResizablePanel>
            {hasEvidence && <WorkspaceResizeHandle aria-label="Resize packet evidence" />}
            <ResizablePanel
                className="channels-split-pane"
                minSize={hasEvidence ? percent(evidenceMin * rem) : 0}
                maxSize={hasEvidence ? percent(maxEvidence * rem) : 0}
                hidden={!hasEvidence}
            >
                {evidence}
            </ResizablePanel>
        </Resizable>
    );
}
