import type { ReactNode } from "react";
import "./callout.css";

export function Callout({ title, children }: { title?: string; children: ReactNode }) {
    return (
        <div className="ks-callout" data-tone="amber" role="note" aria-label="Warning">
            <svg
                className="ks-glyph"
                aria-hidden="true"
                focusable="false"
                viewBox="0 0 16 16"
                fill="none"
                stroke="currentColor"
                strokeWidth="1.5"
                strokeLinecap="round"
                strokeLinejoin="round"
            >
                <path d="M8 1.5 15 14H1Z M8 6v3.5 M8 12h.01" />
            </svg>
            <div>
                {title && <strong className="ks-callout-title">{title}</strong>}
                {children}
            </div>
        </div>
    );
}
