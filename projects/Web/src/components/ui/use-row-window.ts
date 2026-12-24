import { useCallback, useRef, useState, type RefObject } from "react";

export function useRowWindow(
    scroller: RefObject<HTMLElement | null>,
    rowHeight: number,
    overscan: number,
    count: number,
    initialHeight = 0,
) {
    const [window, setWindow] = useState({
        start: 0,
        end: Math.ceil(initialHeight / rowHeight) + overscan,
        scrolled: false,
    });
    const requested = useRef(window);
    const readViewport = useCallback(() => {
        const element = scroller.current;
        if (!element) return;
        const { scrollTop, clientHeight } = element;
        const start = Math.max(0, Math.floor(scrollTop / rowHeight) - overscan);
        const end = Math.ceil((scrollTop + clientHeight) / rowHeight) + overscan;
        const scrolled = scrollTop > 0;
        // Even a no-op state update can interrupt a pending live render during a drag.
        const previous = requested.current;
        if (previous.start === start && previous.end === end && previous.scrolled === scrolled)
            return;
        requested.current = { start, end, scrolled };
        setWindow(requested.current);
    }, [scroller, rowHeight, overscan]);
    return {
        start: Math.min(count, window.start),
        end: Math.min(count, window.end),
        scrolled: window.scrolled,
        readViewport,
    };
}
