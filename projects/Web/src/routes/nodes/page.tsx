import { Button } from "@ui-sdk/react/button";
import { Drawer, DrawerBackdrop, DrawerContent } from "@ui-sdk/react/drawer";
import { Input } from "@ui-sdk/react/input";
import {
    Select,
    SelectContent,
    SelectItem,
    SelectItemIndicator,
    SelectLabel,
    SelectTrigger,
    SelectValue,
} from "@ui-sdk/react/select";
import { useLayoutEffect, useRef, useState, useSyncExternalStore, type KeyboardEvent } from "react";
import { useStore } from "zustand";
import { NodeRoleIcon, nodeRoles, type NodeRole } from "../../components/nodes/node-role";
import { PublicKey } from "../../components/public-key";
import { Panel } from "../../components/ui/panel";
import { nodeRegistryStore } from "../../nodes/node-registry";
import { reconnectNodeRegistry } from "../../nodes/node-registry-sync";
import { PacketSplitLayout } from "../packets/packet-split-layout";
import { listNodes, nodeName, nodePrefix, nodeRole, type NodeSort } from "./node-list";
import { NodeLocation, NodeOverview, Prefix } from "./node-overview";
import { searchNodes } from "./node-search";
import "./page.css";

const inlineQuery = "(min-width: 64rem)";
function subscribeToLayout(notify: () => void) {
    const query = window.matchMedia(inlineQuery);
    query.addEventListener("change", notify);
    return () => query.removeEventListener("change", notify);
}

const columns = [
    ["prefix", "Prefix"],
    ["name", "Name"],
    ["role", "Type"],
    ["publicKey", "Public key"],
    ["sourceType", "Source"],
    ["location", "Location"],
] as const;

const sortIcons = {
    none: "m4.5 6 3.5-3.5L11.5 6m-7 4 3.5 3.5 3.5-3.5",
    ascending: "M8 13.5v-11m-4.5 4.5L8 2.5 12.5 7",
    descending: "M8 2.5v11M3.5 9 8 13.5 12.5 9",
};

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
}: {
    selectedId: string | null;
    onSelect: (id: string | null, replace?: boolean) => void;
}) {
    const [query, setQuery] = useState("");
    const [role, setRole] = useState<RoleFilter>("all");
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
    const matches = listNodes(nodesById, query, role, sort);
    const selected = selectedId ? nodesById.get(selectedId) : undefined;

    useLayoutEffect(() => {
        if (scroller.current) scroller.current.scrollTop = 0;
    }, [query, role, sort]);

    useLayoutEffect(() => {
        const viewport = scroller.current;
        if (!selectedId || !viewport) return;
        const row = viewport.querySelector<HTMLTableRowElement>("tr[aria-current]");
        if (row === opener.current) return;
        opener.current = row;
        if (row) revealRow(row);
    }, [selectedId, selected?.id]);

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
            if (!(next instanceof HTMLTableRowElement) || !next.dataset.nodeId) return;
            next.focus({ preventScroll: true });
            revealRow(next);
            if (inline && selectedId) {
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

    function selectNeighbor(id: string) {
        const neighbor = nodesById.get(id);
        if (role !== "all" && (!neighbor || nodeRole(neighbor) !== role)) setRole("all");
        if (query && (!neighbor || !searchNodes(new Map([[id, neighbor]]), query).length))
            setQuery("");
        inspector.current?.focus({ preventScroll: true });
        onSelect(id);
    }

    const loadFailed = loadStatus === "error" || loadStatus === "interrupted";
    let status = "";
    if (loadStatus === "idle") status = "Node registry not connected.";
    else if (loadStatus === "loading") status = "Loading nodes…";
    else if (loadFailed) status = "Couldn’t load the full node list.";
    else if (syncStatus === "stale") status = "Live updates stopped. Nodes may be out of date.";
    else if (!matches.length)
        status = nodesById.size ? "No matching nodes." : "No nodes in the registry.";

    const list = (
        <div className="nodes-list">
            <search className="nodes-toolbar">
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
                        aria-label="Search nodes"
                        placeholder="Search nodes by name, public key or ID"
                        autoComplete="off"
                        spellCheck={false}
                        value={query}
                        onValueChange={setQuery}
                    />
                </div>
                <div className="nodes-type">
                    <Select<RoleFilter>
                        items={types}
                        value={role}
                        onValueChange={(value) => setRole(value ?? "all")}
                    >
                        <SelectLabel>Type</SelectLabel>
                        <SelectTrigger>
                            <SelectValue />
                            <svg
                                aria-hidden="true"
                                viewBox="0 0 16 16"
                                fill="none"
                                stroke="currentColor"
                                strokeWidth="1.5"
                            >
                                <path d="m4 6 4 4 4-4" />
                            </svg>
                        </SelectTrigger>
                        <SelectContent className="nodes-options" align="end" sideOffset={4}>
                            {types.map(({ value, label }) => (
                                <SelectItem key={value} value={value} label={label}>
                                    {label}
                                    <SelectItemIndicator aria-hidden="true">✓</SelectItemIndicator>
                                </SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                </div>
                <output>
                    {matches.length > 0 &&
                        `${matches.length} ${matches.length === 1 ? "node" : "nodes"}`}
                </output>
            </search>
            <div
                className="ks-data-scroll nodes-scroll"
                ref={scroller}
                tabIndex={0}
                role="region"
                aria-label="Node list scroll area"
            >
                <table className="ks-data-table nodes-table" aria-labelledby="nodes-heading">
                    <colgroup>
                        {columns.map(([column]) => (
                            <col key={column} className={`nodes-col-${column}`} />
                        ))}
                    </colgroup>
                    <thead>
                        <tr>
                            {columns.map(([column, label]) => {
                                const direction =
                                    column === sort.column ? sort.direction : undefined;
                                return (
                                    <th key={column} scope="col" aria-sort={direction}>
                                        <Button
                                            aria-label={`Sort by ${label}`}
                                            onClick={() =>
                                                setSort({
                                                    column,
                                                    direction:
                                                        direction === "ascending"
                                                            ? "descending"
                                                            : "ascending",
                                                })
                                            }
                                        >
                                            <svg
                                                aria-hidden="true"
                                                width="14"
                                                height="14"
                                                viewBox="0 0 16 16"
                                                fill="none"
                                                stroke="currentColor"
                                                strokeWidth="1.25"
                                                strokeLinecap="round"
                                                strokeLinejoin="round"
                                            >
                                                <path d={sortIcons[direction ?? "none"]} />
                                            </svg>
                                            {label}
                                        </Button>
                                    </th>
                                );
                            })}
                        </tr>
                    </thead>
                    <tbody>
                        {status && (
                            <tr className="nodes-message">
                                <td colSpan={columns.length}>
                                    <div>
                                        <span role={loadFailed ? "alert" : "status"}>{status}</span>
                                        {loadFailed && (
                                            <Button onClick={reconnectNodeRegistry}>Reload</Button>
                                        )}
                                    </div>
                                </td>
                            </tr>
                        )}
                        {matches.map((node) => {
                            const prefix = nodePrefix(node);
                            const role = nodeRole(node);
                            const name = nodeName(node);
                            return (
                                <tr
                                    className="ks-data-row"
                                    key={node.id}
                                    data-node-id={node.id}
                                    tabIndex={0}
                                    aria-current={node === selected || undefined}
                                    aria-controls={
                                        inline && node === selected ? "node-overview" : undefined
                                    }
                                    aria-haspopup={!inline ? "dialog" : undefined}
                                    aria-description={
                                        inline && node === selected
                                            ? "Use Up and Down to browse nodes. Press Right to focus node details."
                                            : "Use Up and Down to browse nodes. Press Enter or Space to view node details."
                                    }
                                    onKeyDown={onRowKeyDown}
                                    onClick={(event) => {
                                        if (
                                            event.defaultPrevented ||
                                            (event.target as Element).closest(
                                                'button, a, [data-slot="tooltip-content"]',
                                            ) ||
                                            event.metaKey ||
                                            event.ctrlKey ||
                                            event.shiftKey ||
                                            event.altKey
                                        )
                                            return;
                                        const selection = window.getSelection();
                                        if (
                                            selection &&
                                            !selection.isCollapsed &&
                                            selection.containsNode(event.currentTarget, true)
                                        )
                                            return;
                                        selectRow(event.currentTarget, node.id);
                                    }}
                                >
                                    <td>
                                        <Prefix
                                            value={prefix}
                                            minimum={minimumAdvertPrefixBytes}
                                            name={name}
                                        />
                                    </td>
                                    <td className="nodes-name" title={name}>
                                        {name}
                                    </td>
                                    <td className="nodes-role" data-tone={nodeRoles[role].tone}>
                                        <NodeRoleIcon role={role} />
                                        {nodeRoles[role].label}
                                    </td>
                                    <td>
                                        <PublicKey value={node.publicKey} />
                                    </td>
                                    <td title={node.sourceType}>{node.sourceType}</td>
                                    <td>
                                        <NodeLocation node={node} />
                                    </td>
                                </tr>
                            );
                        })}
                    </tbody>
                </table>
            </div>
        </div>
    );

    const overview = selectedId && (
        <NodeOverview
            nodeId={selectedId}
            node={selected}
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
