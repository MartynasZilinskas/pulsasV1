import { Link } from "@tanstack/react-router";
import { Button } from "@ui-sdk/react/button";
import { DrawerClose, DrawerTitle } from "@ui-sdk/react/drawer";
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode, type Ref } from "react";
import { useStore } from "zustand";
import { NavigationIcon } from "../../components/layout/navigation-icon";
import { NodeNameAvatar } from "../../components/nodes/node-reference";
import { NodeModifierIcon } from "../../components/nodes/node-role";
import { fitNodeRole, NodeRoleBadge } from "../../components/nodes/node-role-badge";
import { NodeSourceLabel } from "../../components/nodes/node-source-label";
import { PublicKey } from "../../components/public-key";
import { ExplainedBadge } from "../../components/ui/explained-badge";
import { LucideGlyph } from "../../components/ui/lucide-glyph";
import { PanelHeader } from "../../components/ui/panel";
import { nodeRegistryStore, type MeshNodeRecord } from "../../nodes/node-registry";
import { reconnectNodeRegistry } from "../../nodes/node-registry-sync";
import type { ObserverRecord } from "../../nodes/use-node-observers";
import { useNodeDetails } from "./node-details";
import {
    NodeActivity,
    NodeObserverInfo,
    NodeReceptions,
    type EvidenceLayout,
} from "./node-evidence";
import { NodeHint } from "./node-hint";
import { NodeLifecycle } from "./node-lifecycle";
import { hasPrefixWarning, nodeName, nodePrefix, nodeRole } from "./node-list";
import { observerName } from "./observer-values";
import { RepeaterTraffic } from "./repeater-traffic";
import { NodeNeighbours } from "./node-neighbours";
import { NodeTelemetry } from "./node-telemetry";
import "./node-overview.css";

export function Prefix({
    value,
    minimum,
    name,
    warningOnly = false,
}: {
    value?: string;
    minimum: number | null;
    name: string;
    warningOnly?: boolean;
}) {
    if (!value) return <>—</>;
    const bytes = value.length / 2;
    const warning = hasPrefixWarning(value, minimum);
    if (warningOnly && !warning) return null;
    return (
        <span className="nodes-prefix">
            {!warningOnly && <code>{value}</code>}
            {warning && (
                <ExplainedBadge
                    className="nodes-prefix-warning"
                    aria-label={`Prefix warning for ${name}`}
                    explanation={`This advert used a ${bytes}-byte prefix. The community minimum is ${minimum} bytes.`}
                >
                    <NodeModifierIcon modifier="warning" />
                </ExplainedBadge>
            )}
        </span>
    );
}

export function NodeLocation({
    node,
    hint = false,
    onFocusLocation,
}: {
    node: MeshNodeRecord;
    hint?: boolean;
    onFocusLocation?: (node: MeshNodeRecord) => void;
}) {
    if (!node.location) return <>—</>;
    const { latitude, longitude } = node.location;
    const location = (
        <Link
            className="nodes-location"
            to="/map"
            search={{ node: node.id }}
            onClick={(event) => {
                event.stopPropagation();
                if (
                    !onFocusLocation ||
                    event.ctrlKey ||
                    event.metaKey ||
                    event.shiftKey ||
                    event.altKey
                )
                    return;
                event.preventDefault();
                onFocusLocation(node);
            }}
        >
            <span className="ks-visually-hidden">Show {nodeName(node)} on map at </span>
            {`${latitude.toFixed(5)}, ${longitude.toFixed(5)}`}
            <NavigationIcon name="map" />
        </Link>
    );
    return hint ? <NodeHint text="Show on map">{location}</NodeHint> : location;
}

export function CopyButton({ publicKey, nodeId }: { publicKey?: string; nodeId?: string }) {
    const [feedback, setFeedback] = useState<"copied" | "failed" | null>(null);
    useEffect(() => {
        if (!feedback) return;
        const timer = window.setTimeout(
            () => setFeedback(null),
            feedback === "copied" ? 1800 : 4000,
        );
        return () => window.clearTimeout(timer);
    }, [feedback]);
    const link = publicKey === undefined;
    const label = link ? "Copy link" : "Copy public key";
    const copied = feedback === "copied";
    async function copy() {
        setFeedback(null);
        try {
            const url = nodeId
                ? new URL(`/nodes?node=${encodeURIComponent(nodeId)}`, window.location.href).href
                : window.location.href;
            await navigator.clipboard.writeText(publicKey ?? url);
            setFeedback("copied");
        } catch {
            setFeedback("failed");
        }
    }
    return (
        <>
            <NodeHint text={label}>
                <Button
                    className="node-icon"
                    data-tone={copied ? "green" : undefined}
                    onClick={copy}
                    aria-label={label}
                    data-drawer-no-drag=""
                >
                    {copied ? (
                        <LucideGlyph name="check" size={16} />
                    ) : (
                        <svg
                            width="16"
                            height="16"
                            viewBox="0 0 16 16"
                            fill="none"
                            stroke="currentColor"
                            strokeWidth="1.4"
                            strokeLinecap="round"
                            strokeLinejoin="round"
                            aria-hidden="true"
                        >
                            {link ? (
                                <path d="M6 10l4-4M7 5l2-2a3 3 0 0 1 4 4l-2 2m-2 2-2 2a3 3 0 0 1-4-4l2-2" />
                            ) : (
                                <path d="M6 6h8v8H6zM10 3V2H2v8h1" />
                            )}
                        </svg>
                    )}
                </Button>
            </NodeHint>
            <output className={feedback === "failed" ? "node-copy-error" : "ks-visually-hidden"}>
                {copied && (link ? "Link copied." : "Public key copied.")}
                {feedback === "failed" &&
                    (nodeId
                        ? "Couldn’t copy the link. Open Full details to copy the node address."
                        : link
                          ? "Couldn’t copy the link. Copy the address from your browser."
                          : "Couldn’t copy the public key. Select and copy it manually.")}
            </output>
        </>
    );
}

export function MissingNode() {
    const status = useStore(nodeRegistryStore, (state) => state.loadStatus);
    const failed = status === "error" || status === "interrupted";
    return (
        <div className="node-missing">
            {failed ? (
                <>
                    <span role="alert">Couldn’t load the full node list.</span>{" "}
                    <Button className="node-action" onClick={reconnectNodeRegistry}>
                        Reload
                    </Button>
                </>
            ) : (
                <span role="status">
                    {status === "loading"
                        ? "Loading node…"
                        : status === "idle"
                          ? "Node registry not connected."
                          : "This node is not in the registry."}
                </span>
            )}
        </div>
    );
}

type ReceptionActions = {
    back?: ReactNode;
    hide?: ReactNode;
    headerRef?: Ref<HTMLElement>;
    backOnly?: boolean;
    copyNodeLink?: boolean;
    onFocusLocation?: (node: MeshNodeRecord) => void;
};

export function NodeOverview({
    nodeId,
    node,
    liveObserver,
    onSelect,
    close,
    receptionActions,
    unavailable,
}: {
    nodeId: string;
    node?: MeshNodeRecord;
    liveObserver?: ObserverRecord;
    onSelect: (id: string) => void;
    close?: () => void;
    receptionActions?: ReceptionActions;
    unavailable?: ReactNode;
}) {
    if (node)
        return (
            <NodeContent
                node={node}
                liveObserver={liveObserver}
                onSelect={onSelect}
                close={close}
                receptionActions={receptionActions}
            />
        );
    return (
        <>
            <OverviewHeader nodeId={nodeId} close={close} receptionActions={receptionActions} />
            {unavailable ?? <MissingNode />}
        </>
    );
}

function OverviewHeader({
    nodeId,
    close,
    switching,
    receptionActions,
}: {
    nodeId: string;
    close?: () => void;
    switching?: boolean;
    receptionActions?: ReceptionActions;
}) {
    const icon = (
        <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true">
            <path d="M3 3l10 10M13 3 3 13" stroke="currentColor" strokeWidth="1.5" />
        </svg>
    );
    return (
        <PanelHeader
            ref={receptionActions?.headerRef}
            className={receptionActions?.headerRef ? "map-active-header" : undefined}
            leading={receptionActions?.back}
            title={
                close ? (
                    <h2 tabIndex={-1}>Node overview</h2>
                ) : (
                    <DrawerTitle tabIndex={-1}>Node overview</DrawerTitle>
                )
            }
            trailing={
                <>
                    <div
                        className="node-header-actions"
                        inert={switching}
                        data-agent-hidden={switching ? "" : undefined}
                    >
                        <NodeHint text="Open full node details">
                            <Link
                                className="node-full-link"
                                to="/nodes/$nodeId"
                                params={{ nodeId }}
                                aria-label="Full details"
                            >
                                <span>Full details</span>
                                <LucideGlyph name="arrow-up-right" />
                            </Link>
                        </NodeHint>
                        <CopyButton
                            key={nodeId}
                            nodeId={receptionActions?.copyNodeLink ? nodeId : undefined}
                        />
                    </div>
                    {receptionActions?.hide}
                    {!receptionActions?.backOnly && (
                        <NodeHint
                            text={
                                receptionActions
                                    ? "Close and clear selection"
                                    : "Close node overview (Escape)"
                            }
                        >
                            {close ? (
                                <Button
                                    className="node-icon"
                                    aria-label="Close node overview"
                                    onClick={close}
                                >
                                    {icon}
                                </Button>
                            ) : (
                                <DrawerClose
                                    className="node-icon"
                                    aria-label="Close node overview"
                                    data-drawer-no-drag=""
                                    value={receptionActions ? "clear-reception" : undefined}
                                >
                                    {icon}
                                </DrawerClose>
                            )}
                        </NodeHint>
                    )}
                </>
            }
        />
    );
}

export function FullNodeHeader({ nodeId }: { nodeId: string }) {
    return (
        <PanelHeader
            leading={
                <Link className="node-back" to="/nodes" search={{ node: nodeId }}>
                    ← Back to nodes
                </Link>
            }
            title={<h1>Node details</h1>}
            trailing={<CopyButton key={nodeId} />}
        />
    );
}

export function NodeContent({
    node,
    liveObserver,
    onSelect,
    close,
    receptionActions,
}: {
    node: MeshNodeRecord;
    liveObserver?: ObserverRecord;
    onSelect?: (id: string) => void;
    close?: () => void;
    receptionActions?: ReceptionActions;
}) {
    const details = useNodeDetails(node, liveObserver);
    return (
        <NodePresentation
            current={{ node, details }}
            onSelect={onSelect}
            close={close}
            receptionActions={receptionActions}
        />
    );
}

type NodeSnapshot = { node: MeshNodeRecord; details: ReturnType<typeof useNodeDetails> };

function NodePresentation({
    current,
    onSelect,
    close,
    receptionActions,
}: {
    current: NodeSnapshot;
    onSelect?: (id: string) => void;
    close?: () => void;
    receptionActions?: ReceptionActions;
}) {
    const full = !onSelect;
    const [settled, setSettled] = useState<NodeSnapshot | null>(null);
    const pending = current.details.activityPending || current.details.receptionsPending;
    const retained = pending && settled?.node.id !== current.node.id ? settled : null;
    useLayoutEffect(() => {
        if (!full && !retained) setSettled(pending ? null : current);
    }, [current, full, pending, retained]);
    useLayoutEffect(() => {
        if (!retained) return;
        // Bound the entire switch, even when the selection changes again mid-request.
        const timer = window.setTimeout(() => setSettled(null), 150);
        return () => window.clearTimeout(timer);
    }, [retained]);
    const { node, details } = retained ?? current;
    const body = useRef<HTMLDivElement>(null);
    const [layout, setLayout] = useState<EvidenceLayout>({});
    const { activityPending, receptionsPending } = details;
    const receptionCount = details.receptions.length;
    useLayoutEffect(() => {
        const root = body.current;
        if (full || !root || (activityPending && receptionsPending)) return;
        // After the grace period, placeholders only reuse the previous layout.
        const heights = (selector: string) =>
            Array.from(
                root.querySelectorAll(selector),
                (row) => row.getBoundingClientRect().height,
            );
        const measure = () => {
            const activity = activityPending
                ? undefined
                : {
                      times: heights(".node-activity dd"),
                      regions: heights(".node-region"),
                      neighbors: heights(".node-neighbor-row"),
                  };
            const receptions = receptionsPending ? undefined : heights(".node-reception");
            setLayout((prior) => ({
                activity: activity ?? prior.activity,
                receptions: receptions ?? prior.receptions,
            }));
        };
        measure();
        let width = root.clientWidth;
        const observer = new ResizeObserver(() => {
            if (root.clientWidth === width) return;
            width = root.clientWidth;
            measure();
        });
        observer.observe(root);
        return () => observer.disconnect();
    }, [node.id, activityPending, receptionsPending, receptionCount, full]);
    const [now, setNow] = useState(() => new Date().toISOString());
    useEffect(() => {
        const timer = window.setInterval(() => setNow(new Date().toISOString()), 15000);
        return () => window.clearInterval(timer);
    }, []);
    const minimum = useStore(nodeRegistryStore, (state) => state.minimumAdvertPrefixBytes);
    const role = nodeRole(node);
    const fullRepeater = full && role === "REPEATER";
    const observerOnly = node.actsAsObserver && !node.hasAcceptedAdvert;
    const observer = observerOnly ? details.observer : null;
    const name = observerOnly
        ? observerName(observer?.name?.trim() || node.name, node.publicKey)
        : nodeName(node);
    const region = observer?.regionCode ?? observer?.packetStats?.lastRegionCode ?? node.regionCode;
    const prefix = observerOnly ? undefined : nodePrefix(node);
    return (
        <>
            {!full && (
                <OverviewHeader
                    nodeId={node.id}
                    close={close}
                    switching={!!retained}
                    receptionActions={receptionActions}
                />
            )}
            <div
                className="nodes-overview-body"
                key={node.id}
                ref={body}
                inert={!!retained}
                data-agent-hidden={retained ? "" : undefined}
            >
                <div className="node-summary">
                    <section className="node-identity">
                        {full ? (
                            <div className="node-identity-line">
                                <h2>{name}</h2>
                                <NodeRoleBadge role={role} observer={node.actsAsObserver} />
                                {prefix && (
                                    <>
                                        <span className="ks-visually-hidden">Prefix</span>
                                        <Prefix value={prefix} minimum={minimum} name={name} />
                                    </>
                                )}
                            </div>
                        ) : (
                            <div className="node-identity-line" ref={fitNodeRole}>
                                <h3>
                                    <NodeNameAvatar name={name} publicKey={node.publicKey} />
                                    <bdi data-node-name="" title={name}>
                                        {name}
                                    </bdi>
                                </h3>
                                <NodeRoleBadge
                                    role={role}
                                    observer={node.actsAsObserver}
                                    nodeName={name}
                                />
                                {prefix && (
                                    <Prefix
                                        value={prefix}
                                        minimum={minimum}
                                        name={name}
                                        warningOnly
                                    />
                                )}
                            </div>
                        )}
                        <div aria-live="polite" aria-atomic="true">
                            <NodeLifecycle node={node} />
                        </div>
                        <dl className="node-facts">
                            <dt>Public key</dt>
                            <dd className="node-key">
                                <span className="node-key-value">
                                    <code className="node-key-full">{node.publicKey}</code>
                                    {!full && <PublicKey value={node.publicKey} />}
                                </span>
                                <CopyButton key={node.publicKey} publicKey={node.publicKey} />
                            </dd>
                            {full && (
                                <>
                                    <dt>Node ID</dt>
                                    <dd>
                                        <code>{node.id}</code>
                                    </dd>
                                </>
                            )}
                            {!observerOnly && (
                                <>
                                    <dt>Location</dt>
                                    <dd>
                                        {node.location ? (
                                            <NodeLocation
                                                node={node}
                                                hint
                                                onFocusLocation={receptionActions?.onFocusLocation}
                                            />
                                        ) : (
                                            "Unknown"
                                        )}
                                    </dd>
                                </>
                            )}
                            <dt>Region</dt>
                            <dd>{region ?? "Unknown"}</dd>
                            <dt>Source</dt>
                            <dd>
                                <NodeSourceLabel source={node.sourceType} />
                            </dd>
                        </dl>
                    </section>
                    {!observerOnly && (
                        <NodeActivity
                            details={details}
                            showNeighbors={!fullRepeater}
                            onSelect={onSelect}
                            now={now}
                            layout={layout.activity}
                        />
                    )}
                    {fullRepeater && <NodeNeighbours nodeId={node.id} />}
                </div>
                <div className="node-evidence">
                    {full && <NodeTelemetry nodeId={node.id} now={now} />}
                    {fullRepeater && <RepeaterTraffic nodeId={node.id} />}
                    <NodeReceptions
                        node={node}
                        observerOnly={observerOnly}
                        details={details}
                        full={full}
                        now={now}
                        layout={layout.receptions}
                    />
                    {node.actsAsObserver && (
                        <NodeObserverInfo
                            details={details}
                            observerOnly={observerOnly}
                            full={full}
                            now={now}
                        />
                    )}
                </div>
            </div>
        </>
    );
}
