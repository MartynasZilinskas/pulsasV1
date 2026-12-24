"use client";

import {
    Popover,
    PopoverClose,
    PopoverContent,
    PopoverTitle,
    PopoverTrigger,
} from "@ui-sdk/react/popover";
import { Radio, RadioGroup } from "@ui-sdk/react/radio";
import { Toggle } from "@ui-sdk/react/toggle";
import { useId } from "react";
import { useStore } from "zustand";
import { liveActivityStore } from "../../live-activity";
import type { Appearance } from "../ui/appearance";
import { LucideGlyph } from "../ui/lucide-glyph";

const liveStates = {
    Live: { label: "Live", tone: "green" },
    Paused: { label: "Paused", tone: "neutral" },
    Connecting: { label: "Waiting", tone: "amber" },
    Disconnected: { label: "Offline", tone: "red" },
};

function LiveUpdates() {
    const { packetLivePaused, setPacketLivePaused, transportStatus, socketClient } =
        useStore(liveActivityStore);
    const statusId = useId();
    const disconnected =
        transportStatus === "disconnected" ||
        (transportStatus === "idle" && !socketClient && !import.meta.env.PULSAS_GRAPHQL_SOCKET_URL);
    const connected = transportStatus === "connected";
    const transport = disconnected ? "Disconnected" : connected ? "Live" : "Connecting";
    const state = connected && packetLivePaused ? "Paused" : transport;
    const label = liveStates[packetLivePaused ? "Paused" : state].label;
    const status = connected ? label : `${label} — ${transport}`;
    const action = packetLivePaused ? "Resume" : "Pause";

    return (
        <>
            <Toggle
                className="app-live-updates"
                aria-label={status === "Live" ? "Live updates" : `Live updates: ${status}`}
                aria-describedby={statusId}
                title={`${status}. ${action} live updates on Packets and Map`}
                pressed={!packetLivePaused}
                onPressedChange={(enabled) => setPacketLivePaused(!enabled)}
                data-tone={liveStates[state].tone}
            >
                <span className="app-live-badge">
                    {packetLivePaused && disconnected && (
                        <svg
                            aria-hidden="true"
                            width="12"
                            height="12"
                            viewBox="0 0 24 24"
                            fill="none"
                            stroke="currentColor"
                            strokeWidth="2"
                            strokeLinecap="round"
                        >
                            <path d="M2 2l20 20M2 9a16 16 0 0 1 4-2.5M10 5a16 16 0 0 1 12 4M5 13a11 11 0 0 1 5-2.5M15 11a11 11 0 0 1 4 2M8.5 16.5a5 5 0 0 1 7 0M12 20h.01" />
                        </svg>
                    )}
                    {packetLivePaused && state === "Connecting" && (
                        <LucideGlyph name="circle-dashed" size={12} />
                    )}
                    {label}
                </span>
            </Toggle>
            <span className="ks-visually-hidden" id={statusId} role="status">
                Packets and Map: {status}
            </span>
        </>
    );
}

interface HeaderControlsProps {
    appearance: Appearance;
    setAppearance: (value: Appearance) => void;
}

export function HeaderControls({ appearance, setAppearance }: HeaderControlsProps) {
    const legend = useId();
    return (
        <div className="app-header-controls">
            <LiveUpdates />
            <Popover>
                <PopoverTrigger
                    className="app-appearance-trigger"
                    aria-label="Personalization"
                    title="Personalization"
                >
                    <svg
                        aria-hidden="true"
                        width="20"
                        height="20"
                        viewBox="0 0 24 24"
                        stroke="currentColor"
                        strokeWidth="1.75"
                        strokeLinejoin="round"
                        fill="none"
                    >
                        <path d="M10.5 2H13.5L14 4.5 15.9 5.3 18 3.9 20.1 6 18.7 8.1 19.5 10 22 10.5V13.5L19.5 14 18.7 15.9 20.1 18 18 20.1 15.9 18.7 14 19.5 13.5 22H10.5L10 19.5 8.1 18.7 6 20.1 3.9 18 5.3 15.9 4.5 14 2 13.5V10.5L4.5 10 5.3 8.1 3.9 6 6 3.9 8.1 5.3 10 4.5Z" />
                        <circle cx="12" cy="12" r="3.25" />
                    </svg>
                </PopoverTrigger>
                <PopoverContent
                    className="app-personalization"
                    align="end"
                    sideOffset={8}
                    collisionPadding={8}
                    initialFocus="[data-checked]"
                >
                    <div className="app-personalization-header">
                        <PopoverTitle>Personalization</PopoverTitle>
                        <PopoverClose aria-label="Close personalization">
                            <svg
                                aria-hidden="true"
                                width="20"
                                height="20"
                                viewBox="0 0 24 24"
                                stroke="currentColor"
                                strokeWidth="1.75"
                                strokeLinecap="round"
                            >
                                <path d="m6 6 12 12M6 18 18 6" />
                            </svg>
                        </PopoverClose>
                    </div>
                    <fieldset>
                        <legend id={legend}>Theme</legend>
                        <RadioGroup<Appearance>
                            className="app-theme-options"
                            aria-labelledby={legend}
                            value={appearance}
                            onValueChange={(next) => {
                                if (next !== null) setAppearance(next);
                            }}
                        >
                            <Radio value="system">System</Radio>
                            <Radio value="light">Light</Radio>
                            <Radio value="dark">Dark</Radio>
                        </RadioGroup>
                    </fieldset>
                </PopoverContent>
            </Popover>
        </div>
    );
}
