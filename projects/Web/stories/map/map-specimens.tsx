import { Button } from "@ui-sdk/react/button";
import { Checkbox, CheckboxIndicator } from "@ui-sdk/react/checkbox";
import { Collapsible, CollapsiblePanel, CollapsibleTrigger } from "@ui-sdk/react/collapsible";
import { useEffect, useId, useMemo, useRef, useState } from "react";
import {
    evidenceCandidateKey,
    pathScene,
    type EvidenceAnchor,
} from "../../src/components/map/map-path-evidence";
import { MapPreview } from "../../src/components/map/map-preview";
import type { FlowPlayback } from "../../src/components/map/map-preview-flow";
import { NodeAvatar } from "../../src/components/nodes/node-avatar";
import { nodeRoles } from "../../src/components/nodes/node-role";
import { PacketPathChain } from "../../src/components/packets/packet-path-chain";
import { LucideGlyph } from "../../src/components/ui/lucide-glyph";
import { MapNodeFinder } from "../../src/routes/map/map-node-finder";
import { MapVisibleNodes } from "../../src/routes/map/map-visible-nodes";
import { regionalMapCenter } from "../../src/routes/map/regional-map-fixture";
import { mapCatalogue, type MapExample } from "./map-catalogue";
import { mapAnchors, mapShowcaseCenter } from "./map-fixtures";
import { createRegionalFlow, RegionalTrafficControl } from "./regional-traffic-control";
import "./map-specimens.css";

type MapCategory = keyof typeof mapCatalogue;
export const defaultFlowSettings = { hopMs: 1400, forceReduced: false };
export const hopTiming = { min: 300, max: 3000, step: 100 };
type FlowSettings = typeof defaultFlowSettings;
type MapScenarioProps = { category: MapCategory; scenario: string } & Partial<FlowSettings>;

export function MapScenario({
    category,
    scenario,
    hopMs = defaultFlowSettings.hopMs,
    forceReduced = defaultFlowSettings.forceReduced,
}: MapScenarioProps) {
    const example = mapCatalogue[category].find(({ id }) => id === scenario);
    if (!example) throw new Error(`Unknown map scenario: ${category}/${scenario}`);
    const { min, max, step } = hopTiming;
    const timePerHop = Number.isFinite(hopMs)
        ? Math.min(max, Math.max(min, Math.round(hopMs / step) * step))
        : defaultFlowSettings.hopMs;
    const hasSnapshotAnchors = example.anchors.some(({ id }) =>
        mapAnchors.some((anchor) => anchor.id === id),
    );
    const fixture =
        category === "flow"
            ? "Simulated packets"
            : category === "paths"
              ? "Generated path"
              : hasSnapshotAnchors
                ? "Beacon snapshot"
                : "Synthetic nodes";
    return (
        <main className="map-catalogue-fixture">
            <section className="ks-map-workspace" aria-label="Map scenario">
                <header className="ks-map-example-heading">
                    <div className="ks-map-example-title">
                        <h1>{example.label}</h1>
                        <span className="ks-map-fixture-label">Fixture data · {fixture}</span>
                    </div>
                    <p>
                        {example.description}
                        {category !== "nodes" &&
                            hasSnapshotAnchors &&
                            " Located anchors use a Beacon snapshot near Kaunas."}
                    </p>
                </header>
                <MapSpecimens
                    key={`${category}:${scenario}`}
                    category={category}
                    example={example}
                    hopMs={timePerHop}
                    forceReduced={forceReduced}
                />
            </section>
        </main>
    );
}

function MapSpecimens({
    category,
    example,
    hopMs,
    forceReduced,
}: { category: MapCategory; example: MapExample } & FlowSettings) {
    const candidateHelpId = useId();
    const [selectedId, setSelectedId] = useState<string | null>(example.selectedId ?? null);
    const [focusRequest, setFocusRequest] = useState(0);
    const [overlap, setOverlap] = useState<readonly string[]>([]);
    const [nodeQuery, setNodeQuery] = useState("");
    const [viewportNodes, setViewportNodes] = useState<readonly string[] | null>(null);
    const nodeSearch = useRef<HTMLInputElement>(null);
    const overlapOrigin = useRef<HTMLCanvasElement | null>(null);
    const [hidden, setHidden] = useState<ReadonlySet<string>>(() => new Set());
    const [clusterOverride, setClusterOverride] = useState<boolean | undefined>(undefined);
    const [playback, setPlayback] = useState<FlowPlayback | null>(null);
    const [regionalFlow, setRegionalFlow] = useState(createRegionalFlow);
    const [systemReduced, setSystemReduced] = useState(
        () => matchMedia("(prefers-reduced-motion: reduce)").matches,
    );
    const isRegional = example.id === "regional-nodes";
    const selected = isRegional ? undefined : example.anchors.find(({ id }) => id === selectedId);
    const reduced = systemReduced || forceReduced;
    const pathId = example.id === "strong" ? "single-strong" : example.id;
    const scene = useMemo(() => {
        const current =
            hidden.size && example.evidence
                ? pathScene(example.evidence, hidden, pathId)
                : example.scene;
        return clusterOverride === undefined ? current : { ...current, clustered: clusterOverride };
    }, [clusterOverride, example, hidden, pathId]);
    const candidateFilters =
        example.evidence?.flatMap(({ matches, prefix }, index) => {
            const located = matches.filter(({ anchor }) => anchor.coordinates !== null);
            return located.length > 1 ? [{ index, prefix, located }] : [];
        }) ?? [];

    useEffect(() => {
        const media = matchMedia("(prefers-reduced-motion: reduce)");
        const motion = () => {
            setSystemReduced(media.matches);
            setPlayback(null);
        };
        const visibility = () => {
            if (document.hidden) setPlayback(null);
        };
        media.addEventListener("change", motion);
        document.addEventListener("visibilitychange", visibility);
        return () => {
            media.removeEventListener("change", motion);
            document.removeEventListener("visibilitychange", visibility);
        };
    }, []);

    useEffect(() => {
        setPlayback(null);
    }, [hopMs, forceReduced]);

    useEffect(() => {
        if (isRegional && overlap.length) nodeSearch.current?.focus();
    }, [isRegional, overlap]);

    function select(id: string, focus: boolean) {
        if (isRegional && overlap.length) setNodeQuery("");
        overlapOrigin.current = null;
        setOverlap([]);
        setSelectedId(id);
        if (focus) setFocusRequest((value) => value + 1);
    }

    function pickOnMap(ids: readonly string[]) {
        if (ids.length === 1) select(ids[0], true);
        else {
            if (isRegional) {
                const origin = document.activeElement;
                overlapOrigin.current = origin instanceof HTMLCanvasElement ? origin : null;
                setNodeQuery("");
            }
            setOverlap(ids);
        }
    }

    function exitRegionalOverlap(restoreCanvasFocus: boolean) {
        const origin = overlapOrigin.current;
        const target = restoreCanvasFocus && origin?.isConnected ? origin : nodeSearch.current;
        setOverlap([]);
        setNodeQuery("");
        overlapOrigin.current = null;
        target?.focus();
    }

    function clearMapSelection() {
        if (isRegional && overlap.length) setNodeQuery("");
        setSelectedId(null);
        setOverlap([]);
        overlapOrigin.current = null;
    }

    function focusAnchor(anchor: EvidenceAnchor, hopIndex?: number) {
        if (!anchor.coordinates) {
            select(anchor.id, false);
            return;
        }
        const matches = example.evidence?.flatMap(({ matches }, index) =>
            (hopIndex === undefined || hopIndex === index) &&
            matches.some((match) => match.anchor.id === anchor.id)
                ? [evidenceCandidateKey(index, anchor.id)]
                : [],
        );
        if (matches?.some((key) => hidden.has(key))) {
            const next = new Set(hidden);
            for (const key of matches) next.delete(key);
            setHidden(next);
        }
        select(anchor.id, true);
    }

    function changeCandidate(hopIndex: number, anchorId: string, visible: boolean) {
        const key = evidenceCandidateKey(hopIndex, anchorId);
        const next = new Set(hidden);
        if (visible) next.delete(key);
        else {
            next.add(key);
            const hasLocatedChoice = example.evidence?.[hopIndex].matches.some(
                ({ anchor }) =>
                    anchor.coordinates !== null &&
                    !next.has(evidenceCandidateKey(hopIndex, anchor.id)),
            );
            if (!hasLocatedChoice) return;
            if (
                selectedId === anchorId &&
                !example.evidence?.some(
                    ({ matches }, index) =>
                        !next.has(evidenceCandidateKey(index, anchorId)) &&
                        matches.some(({ anchor }) => anchor.id === anchorId),
                )
            )
                setSelectedId(null);
        }
        setHidden(next);
        setOverlap([]);
    }

    return (
        <>
            <MapPreview
                sceneId={example.id}
                label={`${example.label} fixture map`}
                center={isRegional ? regionalMapCenter : mapShowcaseCenter}
                scene={scene}
                selectedId={selectedId}
                focusRequest={focusRequest}
                regional={isRegional}
                onPick={pickOnMap}
                onClearSelection={clearMapSelection}
                onViewportNodesChange={isRegional ? setViewportNodes : undefined}
                onClusterToggle={category === "nodes" ? setClusterOverride : undefined}
                flow={isRegional ? regionalFlow : example.flows}
                playback={playback}
                onFlowFinish={() => setPlayback(null)}
                renderControls={
                    isRegional
                        ? (ready) => (
                              <RegionalTrafficControl
                                  ready={ready}
                                  running={playback !== null}
                                  reduced={systemReduced}
                                  onToggle={() => {
                                      if (!playback) setRegionalFlow(createRegionalFlow);
                                      setPlayback(
                                          playback
                                              ? null
                                              : {
                                                    mode: "loop",
                                                    hopMs: 950,
                                                    reduced: systemReduced,
                                                },
                                      );
                                  }}
                              />
                          )
                        : category !== "flow"
                          ? undefined
                          : (ready) => (
                                <div className="ks-map-playback">
                                    <div className="ks-map-playback-actions">
                                        <Button
                                            className="map-preview-button"
                                            disabled={!ready}
                                            onClick={() =>
                                                setPlayback({ mode: "once", hopMs, reduced })
                                            }
                                        >
                                            Play once
                                        </Button>
                                        <Button
                                            className="map-preview-button ks-map-loop"
                                            disabled={!ready}
                                            onClick={() =>
                                                setPlayback(
                                                    playback?.mode === "loop"
                                                        ? null
                                                        : { mode: "loop", hopMs, reduced },
                                                )
                                            }
                                        >
                                            {playback?.mode === "loop"
                                                ? "Pause & clear"
                                                : "Loop preview"}
                                        </Button>
                                        <Button
                                            className="map-preview-button"
                                            disabled={!ready || playback === null}
                                            onClick={() => setPlayback(null)}
                                        >
                                            Clear
                                        </Button>
                                    </div>
                                    <p className="ks-map-playback-status" role="status">
                                        {!playback
                                            ? "No preview running."
                                            : `${playback.mode === "loop" ? "Looping preview" : "Playing once"}${playback.reduced ? " · static marks" : " · animated packet"}.`}
                                    </p>
                                    {systemReduced && (
                                        <p className="ks-map-inspector-note">
                                            Your system requests reduced motion. Playback uses
                                            static marks.
                                        </p>
                                    )}
                                </div>
                            )
                }
            />
            {isRegional ? (
                <>
                    <h2 className="ks-map-node-tools-heading">Regional node tools</h2>
                    <h3 className="ks-visually-hidden">Find and inspect nodes</h3>
                    <MapNodeFinder
                        anchors={example.anchors}
                        overlap={overlap}
                        selectedId={selectedId}
                        input={nodeSearch}
                        query={nodeQuery}
                        onQueryChange={setNodeQuery}
                        onSelect={(id) => {
                            if (overlap.length) nodeSearch.current?.focus();
                            select(id, true);
                        }}
                        onClearSelection={() => {
                            nodeSearch.current?.focus();
                            clearMapSelection();
                        }}
                        onExitOverlap={exitRegionalOverlap}
                    />
                    <div className="ks-map-visible-specimen">
                        <MapVisibleNodes
                            anchors={example.anchors}
                            ids={viewportNodes}
                            selectedId={selectedId}
                            onSelect={(id) => select(id, true)}
                        />
                    </div>
                </>
            ) : (
                <div className="ks-map-inspector">
                    {example.hops && (
                        <div className="ks-map-path">
                            <h2>Raw hop chain</h2>
                            <p className="ks-map-inspector-note">
                                Generated evidence. Map filters do not change the reported
                                candidates.
                            </p>
                            {example.hops.length ? (
                                <PacketPathChain
                                    key={`hops-${example.id}`}
                                    hops={example.hops}
                                    label={`${example.label} hop chain`}
                                    onSelect={({ hopNumber, candidate }) => {
                                        const match = example.evidence?.[
                                            hopNumber - 1
                                        ]?.matches.find(
                                            ({ anchor }) =>
                                                anchor.publicKey === candidate.publicKey,
                                        );
                                        if (match) focusAnchor(match.anchor, hopNumber - 1);
                                    }}
                                />
                            ) : (
                                <p className="ks-map-inspector-note">No hops recorded.</p>
                            )}
                            {(scene.paths.length > 0 ||
                                scene.markers.some(
                                    ({ ambiguous, presentation }) =>
                                        ambiguous || presentation === "gap",
                                )) && (
                                <ul className="ks-map-path-key" aria-label="Path map key">
                                    {scene.paths.some(
                                        ({ confidence }) => confidence !== "weak",
                                    ) && (
                                        <li>
                                            <span aria-hidden="true" />
                                            Strong connection
                                        </li>
                                    )}
                                    {scene.paths.some(
                                        ({ confidence }) => confidence === "weak",
                                    ) && (
                                        <li>
                                            <span
                                                className="ks-map-possible-line"
                                                aria-hidden="true"
                                            />
                                            Uncertain connection
                                        </li>
                                    )}
                                    {scene.markers.some(
                                        ({ presentation }) => presentation === "gap",
                                    ) && (
                                        <li>
                                            <span
                                                className="ks-map-gap-symbol"
                                                aria-hidden="true"
                                            />
                                            Schematic gap (not a node location)
                                        </li>
                                    )}
                                    {scene.markers.some(({ ambiguous }) => ambiguous) && (
                                        <li>
                                            <span
                                                className="ks-map-ambiguity-symbol"
                                                aria-hidden="true"
                                            >
                                                ?
                                            </span>
                                            Multiple candidates for a hop
                                        </li>
                                    )}
                                </ul>
                            )}
                            {candidateFilters.length > 0 && (
                                <Collapsible
                                    className="ks-map-filters"
                                    key={`filters-${example.id}`}
                                >
                                    <CollapsibleTrigger className="map-preview-button">
                                        Show candidates on map
                                    </CollapsibleTrigger>
                                    <CollapsiblePanel className="ks-map-filters-panel">
                                        <p id={candidateHelpId} className="ks-map-inspector-note">
                                            Keep at least one located candidate visible per hop. To
                                            hide the last visible candidate, show another first.
                                        </p>
                                        {candidateFilters.map(({ index, prefix, located }) => {
                                            const visibleCount = located.filter(
                                                ({ anchor }) =>
                                                    !hidden.has(
                                                        evidenceCandidateKey(index, anchor.id),
                                                    ),
                                            ).length;
                                            return (
                                                <fieldset
                                                    key={`${index}:${prefix}`}
                                                    aria-describedby={candidateHelpId}
                                                >
                                                    <legend>
                                                        Hop {index + 1} · <code>{prefix}</code>
                                                    </legend>
                                                    {located.map(({ anchor, confidence }) => {
                                                        const key = evidenceCandidateKey(
                                                            index,
                                                            anchor.id,
                                                        );
                                                        const checked = !hidden.has(key);
                                                        return (
                                                            <label
                                                                className="ks-checkbox-row"
                                                                key={key}
                                                            >
                                                                <Checkbox
                                                                    className="ks-checkbox"
                                                                    checked={checked}
                                                                    disabled={
                                                                        checked &&
                                                                        visibleCount === 1
                                                                    }
                                                                    onCheckedChange={(value) =>
                                                                        changeCandidate(
                                                                            index,
                                                                            anchor.id,
                                                                            value === true,
                                                                        )
                                                                    }
                                                                >
                                                                    <CheckboxIndicator aria-hidden="true">
                                                                        <LucideGlyph name="check" />
                                                                    </CheckboxIndicator>
                                                                </Checkbox>
                                                                <span>
                                                                    {anchor.name} · {confidence}
                                                                </span>
                                                            </label>
                                                        );
                                                    })}
                                                </fieldset>
                                            );
                                        })}
                                        <Button
                                            className="map-preview-button"
                                            disabled={!hidden.size}
                                            onClick={() => setHidden(new Set())}
                                        >
                                            Reset candidate visibility
                                        </Button>
                                    </CollapsiblePanel>
                                </Collapsible>
                            )}
                        </div>
                    )}
                    {example.flows && (
                        <div className="ks-map-flow-details">
                            <h2>Preview stops</h2>
                            <ol className="ks-map-flow-routes">
                                {example.flows.map(({ id, stops }, index) => (
                                    <li key={id}>
                                        {example.flows!.length > 1 && (
                                            <strong>Route {index + 1}</strong>
                                        )}
                                        <ol>
                                            {stops.map(({ id, name, schematic }, index) => (
                                                <li key={`${index}:${id}`}>
                                                    {name}
                                                    {schematic && " · not a node location"}
                                                </li>
                                            ))}
                                        </ol>
                                    </li>
                                ))}
                            </ol>
                        </div>
                    )}
                    {example.anchors.length > 0 && (
                        <div className="ks-map-anchor-panel">
                            <h2>{category === "paths" ? "Path candidates" : "Fixture anchors"}</h2>
                            <ul className="ks-map-anchors">
                                {example.anchors.map((anchor) => {
                                    const { id, name, role, coordinates } = anchor;
                                    const marker = scene.markers.find((marker) => marker.id === id);
                                    const content = (
                                        <>
                                            <NodeAvatar role={role} size="marker" />
                                            <span className="ks-map-anchor-details">
                                                <strong>{name}</strong>
                                                <span>
                                                    {nodeRoles[role].label} ·{" "}
                                                    {coordinates
                                                        ? `${coordinates[1].toFixed(5)}, ${coordinates[0].toFixed(5)}`
                                                        : "No map location"}
                                                </span>
                                                {category === "paths" && marker && (
                                                    <span>
                                                        Hop {marker.label} ·{" "}
                                                        {marker.ambiguous
                                                            ? "Ambiguous"
                                                            : marker.confidence === "weak"
                                                              ? "Tentative"
                                                              : "Resolved"}
                                                    </span>
                                                )}
                                                {category === "paths" && coordinates && !marker && (
                                                    <span>Hidden on map</span>
                                                )}
                                            </span>
                                        </>
                                    );
                                    return (
                                        <li key={id}>
                                            {coordinates ? (
                                                <Button
                                                    className="ks-map-anchor"
                                                    aria-current={
                                                        selectedId === id ? "true" : undefined
                                                    }
                                                    data-overlap={overlap.includes(id) || undefined}
                                                    onClick={() => focusAnchor(anchor)}
                                                >
                                                    {content}
                                                </Button>
                                            ) : (
                                                <div className="ks-map-anchor-static">
                                                    {content}
                                                </div>
                                            )}
                                        </li>
                                    );
                                })}
                            </ul>
                            <div className="ks-map-selection-row">
                                <p className="ks-map-selection" role="status" aria-atomic="true">
                                    {overlap.length
                                        ? `${overlap.length} markers overlap. Choose an anchor from the list.`
                                        : selected
                                          ? selected.coordinates
                                              ? `Selected on map: ${selected.name}`
                                              : `${selected.name} has no map location.`
                                          : "Choose an anchor on the map or in this list."}
                                </p>
                                {selected && (
                                    <Button
                                        className="map-preview-button"
                                        onClick={() => {
                                            setSelectedId(null);
                                            setOverlap([]);
                                        }}
                                    >
                                        Clear selection
                                    </Button>
                                )}
                            </div>
                        </div>
                    )}
                </div>
            )}
        </>
    );
}
