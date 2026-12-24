"use client";

import { Drawer, DrawerBackdrop, DrawerContent } from "@ui-sdk/react/drawer";
import { Input } from "@ui-sdk/react/input";
import { SegmentedControl, SegmentedControlItem } from "@ui-sdk/react/segmented-control";
import {
    useLayoutEffect,
    useRef,
    useState,
    useSyncExternalStore,
    type KeyboardEvent,
    type MouseEvent,
} from "react";
import { useStore } from "zustand";
import { nodeRoles, type NodeRole } from "../../components/nodes/node-role";
import { NodeRoleBadge } from "../../components/nodes/node-role-badge";
import { PublicKey } from "../../components/public-key";
import { Panel } from "../../components/ui/panel";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { reconnectNodeRegistry } from "../../nodes/node-registry-sync";
import { useNodeObservers } from "../../nodes/use-node-observers";
import { PacketSplitLayout } from "../packets/packet-split-layout";
import "../packets/packet-traffic-workspace.css";
import { ListFilter, RegionSelect, type RegionFilter } from "./list-filter";
import { ListColumns, ListMessage } from "./list-parts";
import { NodeLifecycle } from "./node-lifecycle";
import { listNodes, nodeName, nodePrefix, nodeRole, type NodeSort } from "./node-list";
import { NodeLocation, NodeOverview, Prefix } from "./node-overview";
import { searchNodes } from "./node-search";
import { ObserverTable, observerColumns, searchObservers } from "./observer-table";
import "./page.css";

const inlineQuery = "(min-width: 64rem)";
function subscribeToLayout(notify: () => void) {
    const query = window.matchMedia(inlineQuery);
    query.addEventListener("change", notify);
    return () => query.removeEventListener("change", notify);
}

const columns = [
    ["prefix", "Prefix"],
    ["role", "Type"],
    ["name", "Name"],
    ["publicKey", "Public key"],
    ["regionCode", "Region"],
    ["location", "Location"],
] as const;

type NodeView = "all" | "observers";
type RoleFilter = NodeRole | "all";
const types = [
    { value: "all" as const, label: "All" },
    ...(Object.keys(nodeRoles) as NodeRole[]).map((value) => ({
        value,
        label: nodeRoles[value].label,
    })),
];

export default function NodesPage({
    selectedId,
    onSelect,
    view,
    onViewChange,
    observerId,
}: {
    selectedId: string | null;
    onSelect: (id: string | null, replace?: boolean) => void;
    view: NodeView;
    onViewChange: (view: NodeView) => void;
    observerId: string | null;
}) {
    const [query, setQuery] = useState("");
    const [observerQuery, setObserverQuery] = useState("");
    const [role, setRole] = useState<RoleFilter>("all");
    const [nodeRegion, setNodeRegion] = useState<RegionFilter>();
    const [observerRegion, setObserverRegion] = useState<RegionFilter>();
    const [sort, setSort] = useState<NodeSort>({ column: "name", direction: "ascending" });
    const inline = useSyncExternalStore(
        subscribeToLayout,
        () => window.matchMedia(inlineQuery).matches,
    );
    const scroller = useRef<HTMLDivElement>(null);
    const opener = useRef<HTMLTableRowElement | null>(null);
    const inspector = useRef<HTMLElement>(null);
    const { nodesById, loadStatus, syncStatus, minimumAdvertPrefixBytes } =
        useStore(nodeRegistryStore);
    const { observers, now, isPending, isError, refetch } = useNodeObservers(view);
    const all = view === "all";
    const region = all ? nodeRegion : observerRegion;
    const regions = new Set<string | null>();
    if (all) {
        for (const node of nodesById.values()) {
            if (node.hasAcceptedAdvert) regions.add(node.regionCode);
        }
    } else {
        for (const observer of observers) regions.add(observer.regionCode);
    }
    const inRegion = ({ regionCode }: { regionCode: string | null }) =>
        region === undefined || regionCode === region;
    const matches = all ? listNodes(nodesById, query, role, sort).filter(inRegion) : [];
    const observerMatches = all ? [] : searchObservers(observers, observerQuery).filter(inRegion);
    const count = all ? matches.length : observerMatches.length;
    const selected = selectedId ? nodesById.get(selectedId) : undefined;
    const currentId = all
        ? selected?.id
        : observerMatches.find(({ id, nodeId }) =>
              selectedId ? nodeId === selectedId : id === observerId,
          )?.id;

    useLayoutEffect(() => {
        if (scroller.current) scroller.current.scrollTop = 0;
    }, [query, role, sort, observerQuery, region]);

    useLayoutEffect(() => {
        const viewport = scroller.current;
        if (!currentId || !viewport) return;
        const row = viewport.querySelector<HTMLTableRowElement>("tr[aria-current]");
        if (!row || row === opener.current) return;
        opener.current = row;
        if (selectedId) revealRow(row);
        else row.scrollIntoView({ block: "center", inline: "nearest" });
    }, [currentId, selectedId, view]);

    function revealRow(row: HTMLTableRowElement) {
        const viewport = scroller.current;
        if (!viewport) return;
        const bounds = viewport.getBoundingClientRect();
        const top = viewport.querySelector("thead")?.getBoundingClientRect().bottom ?? bounds.top;
        const bottom = bounds.top + viewport.clientHeight;
        const rect = row.getBoundingClientRect();
        if (rect.top < top) viewport.scrollTop += Math.floor(rect.top - top);
        else if (rect.bottom > bottom) viewport.scrollTop += Math.ceil(rect.bottom - bottom);
    }

    function returnTarget() {
        return opener.current?.isConnected ? opener.current : scroller.current;
    }

    function closeOverview() {
        onSelect(null);
        if (inline) returnTarget()?.focus();
    }

    function selectRow(row: HTMLTableRowElement, id: string) {
        opener.current = row;
        row.focus({ preventScroll: true });
        onSelect(id);
    }

    function onRowClick(event: MouseEvent<HTMLTableRowElement>) {
        const row = event.currentTarget;
        const id = row.dataset.nodeId;
        if (
            !id ||
            event.defaultPrevented ||
            (event.target as Element).closest(
                'button:not(.node-row-action), a, [data-slot="tooltip-content"]',
            ) ||
            event.metaKey ||
            event.ctrlKey ||
            event.shiftKey ||
            event.altKey
        )
            return;
        const selection = window.getSelection();
        if (selection && !selection.isCollapsed && selection.containsNode(row, true)) return;
        selectRow(row, id);
    }

    function onRowKeyDown(event: KeyboardEvent<HTMLTableRowElement>) {
        const row = event.currentTarget;
        if (
            event.target !== row ||
            event.defaultPrevented ||
            event.metaKey ||
            event.ctrlKey ||
            event.shiftKey ||
            event.altKey
        )
            return;

        if (event.key === "ArrowUp" || event.key === "ArrowDown") {
            event.preventDefault();
            const next =
                event.key === "ArrowUp" ? row.previousElementSibling : row.nextElementSibling;
            if (!(next instanceof HTMLTableRowElement) || !next.classList.contains("ks-data-row"))
                return;
            next.focus({ preventScroll: true });
            revealRow(next);
            if (inline && selectedId && next.dataset.nodeId) {
                opener.current = next;
                onSelect(next.dataset.nodeId, true);
            }
        } else if (event.key === "ArrowRight" && inline && row.dataset.nodeId === selectedId) {
            event.preventDefault();
            inspector.current?.focus({ preventScroll: true });
        } else if (event.key === "Enter" || event.key === " ") {
            event.preventDefault();
            if (!event.repeat && row.dataset.nodeId) selectRow(row, row.dataset.nodeId);
        }
    }

    function rowProps(nodeId: string | null, rowId = nodeId) {
        const expanded = inline && nodeId !== null && nodeId === selectedId;
        const browse = `Use Up and Down to browse ${all ? "nodes" : "observers"}.`;
        return {
            className: "ks-data-row",
            "data-node-id": nodeId ?? undefined,
            tabIndex: nodeId ? 0 : -1,
            "aria-current": rowId === currentId || undefined,
            "aria-controls": expanded ? "node-overview" : undefined,
            "aria-haspopup": nodeId && !inline ? "dialog" : undefined,
            "aria-description": !nodeId
                ? `${loadStatus === "loading" ? "Loading node details." : "Node details unavailable."} ${browse}`
                : expanded
                  ? `${browse} Press Right to focus node details.`
                  : `${browse} Press Enter or Space to view node details.`,
            onKeyDown: onRowKeyDown,
            onClick: onRowClick,
        } as const;
    }

    function selectNeighbor(id: string) {
        if (all) {
            const neighbor = nodesById.get(id);
            if (role !== "all" && (!neighbor || nodeRole(neighbor) !== role)) setRole("all");
            if (neighbor && !inRegion(neighbor)) setNodeRegion(undefined);
            if (query && (!neighbor || !searchNodes(new Map([[id, neighbor]]), query).length))
                setQuery("");
        } else {
            const neighbor = observers.find(({ nodeId }) => nodeId === id);
            if (neighbor && !inRegion(neighbor)) setObserverRegion(undefined);
            if (neighbor && observerQuery && !searchObservers([neighbor], observerQuery).length)
                setObserverQuery("");
        }
        inspector.current?.focus({ preventScroll: true });
        onSelect(id);
    }

    const loadFailed = loadStatus === "error" || loadStatus === "interrupted";
    let status = "";
    if (!all) {
        if (isPending) status = "Loading observers…";
        else if (!observerMatches.length && !isError)
            status = observers.length ? "No matching observers." : "No observers recorded.";
        else if (observerId && !isError && !observers.some(({ id }) => id === observerId))
            status = "The linked observer wasn’t found.";
    } else if (loadStatus === "idle") status = "Node registry not connected.";
    else if (loadStatus === "loading") status = "Loading nodes…";
    else if (loadFailed) status = "Couldn’t load the full node list.";
    else if (syncStatus === "stale") status = "Live updates stopped. Nodes may be out of date.";
    else if (!matches.length)
        status = regions.size ? "No matching nodes." : "No nodes with accepted adverts.";

    let registryNotice = "";
    if (observerMatches.some(({ nodeId }) => !nodeId)) {
        if (loadStatus === "loading") registryNotice = "Loading node details for observers…";
        else if (loadStatus === "idle") registryNotice = "Node registry not connected.";
        else if (loadFailed) registryNotice = "Couldn’t load the full node registry.";
        else if (syncStatus === "stale") registryNotice = "Node registry updates stopped.";
        else registryNotice = "Some observer details aren’t available yet. Reload the registry.";
    }

    const columnCount = all ? columns.length : observerColumns.length;
    const messages = (
        <>
            {status && (
                <ListMessage
                    columnCount={columnCount}
                    retry={all && loadFailed ? reconnectNodeRegistry : undefined}
                >
                    {status}
                </ListMessage>
            )}
            {!all && isError && (
                <ListMessage columnCount={columnCount} retry={refetch}>
                    Couldn’t load observers. Results may be incomplete or out of date.
                </ListMessage>
            )}
            {registryNotice && (
                <ListMessage
                    columnCount={columnCount}
                    retry={
                        loadStatus === "loading" || loadStatus === "idle"
                            ? undefined
                            : reconnectNodeRegistry
                    }
                >
                    {registryNotice}
                </ListMessage>
            )}
        </>
    );

    const list = (
        <div className="nodes-list">
            <search className="nodes-toolbar">
                <SegmentedControl
                    className="packets-segments"
                    aria-label="Node view"
                    value={view}
                    onValueChange={(next) => {
                        if (next === "all" || next === "observers") onViewChange(next);
                    }}
                >
                    <SegmentedControlItem value="all">All</SegmentedControlItem>
                    <SegmentedControlItem value="observers">Observers</SegmentedControlItem>
                </SegmentedControl>
                <div className="nodes-search">
                    <svg
                        aria-hidden="true"
                        viewBox="0 0 16 16"
                        fill="none"
                        stroke="currentColor"
                        strokeWidth="1.5"
                    >
                        <circle cx="6.75" cy="6.75" r="4.75" />
                        <path d="m10 10 4 4" />
                    </svg>
                    <Input
                        type="search"
                        aria-label={all ? "Search nodes" : "Search observers"}
                        placeholder={
                            all ? "Search nodes by name, public key or ID" : "Search observers"
                        }
                        autoComplete="off"
                        spellCheck={false}
                        value={all ? query : observerQuery}
                        onValueChange={all ? setQuery : setObserverQuery}
                    />
                </div>
                <div className="nodes-filters">
                    {all && (
                        <ListFilter label="Type" items={types} value={role} onChange={setRole} />
                    )}
                    <RegionSelect
                        regions={regions}
                        value={region}
                        onChange={all ? setNodeRegion : setObserverRegion}
                    />
                </div>
                <output>
                    {count > 0 && `${count} ${all ? "node" : "observer"}${count === 1 ? "" : "s"}`}
                </output>
            </search>
            <div
                className="ks-data-scroll nodes-scroll"
                ref={scroller}
                tabIndex={0}
                role="region"
                aria-label={all ? "Node list scroll area" : "Observer list scroll area"}
                key={view}
            >
                {!all ? (
                    <ObserverTable observers={observerMatches} now={now} rowProps={rowProps}>
                        {messages}
                    </ObserverTable>
                ) : (
                    <table className="ks-data-table nodes-table" aria-labelledby="nodes-heading">
                        <ListColumns columns={columns} sort={sort} onSort={setSort} />
                        <tbody>
                            {messages}
                            {matches.map((node) => {
                                const prefix = nodePrefix(node);
                                const role = nodeRole(node);
                                const name = nodeName(node);
                                return (
                                    <tr key={node.id} {...rowProps(node.id)}>
                                        <td>
                                            <Prefix
                                                value={prefix}
                                                minimum={minimumAdvertPrefixBytes}
                                                name={name}
                                            />
                                        </td>
                                        <td className="nodes-role" data-tone={nodeRoles[role].tone}>
                                            <NodeRoleBadge
                                                role={role}
                                                observer={node.actsAsObserver}
                                            />
                                            <NodeLifecycle node={node} list />
                                        </td>
                                        <td className="nodes-name" title={name}>
                                            {name}
                                        </td>
                                        <td>
                                            <PublicKey value={node.publicKey} />
                                        </td>
                                        <td>{node.regionCode ?? "—"}</td>
                                        <td>
                                            <NodeLocation node={node} />
                                        </td>
                                    </tr>
                                );
                            })}
                        </tbody>
                    </table>
                )}
            </div>
        </div>
    );

    const overview = selectedId && (
        <NodeOverview
            nodeId={selectedId}
            node={selected}
            liveObserver={all ? undefined : observers.find((row) => row.nodeId === selectedId)}
            onSelect={selectNeighbor}
            close={inline ? closeOverview : undefined}
        />
    );
    const details =
        inline && overview ? (
            <Panel
                className="nodes-overview"
                id="node-overview"
                ref={inspector}
                tabIndex={-1}
                aria-label="Node overview"
            >
                {overview}
            </Panel>
        ) : undefined;

    return (
        <section
            className="nodes-page"
            aria-labelledby="nodes-heading"
            onKeyDown={(event) => {
                if (
                    inline &&
                    selectedId &&
                    event.key === "Escape" &&
                    !event.defaultPrevented &&
                    !(event.target as Element).closest("search") &&
                    !event.currentTarget.querySelector('[data-slot="tooltip-content"][data-open]')
                ) {
                    event.preventDefault();
                    closeOverview();
                }
            }}
        >
            <h1 className="ks-visually-hidden" id="nodes-heading">
                Nodes
            </h1>
            <PacketSplitLayout
                nodeOverview
                details={details}
                detailsResizeLabel="Resize node overview"
            >
                {list}
            </PacketSplitLayout>
            {!inline && (
                <Drawer
                    side="right"
                    modal
                    closeOnOutsidePress
                    open={Boolean(selectedId)}
                    onOpenChange={(open) => {
                        if (!open) closeOverview();
                    }}
                >
                    <DrawerBackdrop className="nodes-backdrop" />
                    <DrawerContent
                        className="nodes-overview nodes-drawer"
                        render={<Panel />}
                        ref={(element) => {
                            inspector.current = element;
                        }}
                        initialFocus="content"
                        finalFocus={returnTarget}
                    >
                        {overview}
                    </DrawerContent>
                </Drawer>
            )}
        </section>
    );
}
