import type { PacketTableRow } from "../components/packets/packet-table";
import type { PacketTypeCode } from "../components/packets/packet-type-badge";
import {
    PacketGroupDocument,
    PacketGroupHistoryDocument,
    PacketGroupsByIdsDocument,
    type LiveReceptionFragment,
    type GroupFieldsFragment,
    type GroupCountsFragment,
    type MeshPacketReceptionFilterInput,
    type MeshPacketSearchInput,
} from "../generated/graphql.ts";
import {
    nextPage,
    packetGraphQL,
    packetTypes,
    payloadSummary,
    receptionRow,
    routes,
    matchesPacketFilters,
    sortableInstant,
} from "./packet-data.ts";
import type { InvestigationSearch } from "./investigation-search.ts";
import { receptionHistoryFilter } from "./reception-history.ts";
import { parsePacketSearch } from "./packet-search.ts";

export type GroupSelection = {
    filter: MeshPacketReceptionFilterInput;
    search?: MeshPacketSearchInput;
    includeSummary?: boolean;
};

export function groupSelection(search: InvestigationSearch): GroupSelection {
    return {
        filter: receptionHistoryFilter(search),
        search: search.packetSearch ? parsePacketSearch(search.packetSearch) : undefined,
    };
}

// Live refreshes may change the earliest arrival. Preserve the relative order of
// already displayed rows; the next fresh query uses the new server order.
export function reconcileGroups(
    previous: readonly PacketTableRow[],
    next: readonly PacketTableRow[],
    protectedIds: ReadonlySet<string> = new Set(),
) {
    const entries = new Map<string, PacketTableRow>();
    for (const row of next) if (!entries.has(row.id)) entries.set(row.id, row);
    if (!previous.length) return [...entries.values()];
    // Keep a page of displaced neighbours around the reading window, not the oldest
    // rows displaced since the tab was opened. Protected rows don't consume that budget.
    const keep = new Set<string>();
    const first = Math.max(
        0,
        previous.findIndex((row) => protectedIds.has(row.id)),
    );
    const add = (row: PacketTableRow | undefined) => {
        if (row && keep.size < 32 && !entries.has(row.id) && !protectedIds.has(row.id))
            keep.add(row.id);
    };
    for (let distance = 0; distance < previous.length && keep.size < 32; distance++) {
        add(previous[first + distance]);
        if (distance) add(previous[first - distance]);
    }
    const retained = previous.filter(
        (row) => entries.has(row.id) || protectedIds.has(row.id) || keep.has(row.id),
    );
    const existing = new Set(retained.map((row) => row.id));
    const result: PacketTableRow[] = [];
    let position = 0;
    for (const row of entries.values()) {
        if (!existing.has(row.id)) result.push(row);
        else {
            while (!entries.has(retained[position].id)) result.push(retained[position++]);
            result.push(entries.get(retained[position++].id)!);
        }
    }
    return result.concat(retained.slice(position));
}

function counts(summary: GroupCountsFragment) {
    const regionCount = Number(summary.regionCount);
    const { firstRegionCodes } = summary;
    return {
        firstReceptionId: summary.firstReceptionId,
        firstArrivedAt: summary.firstArrivedAt,
        lastArrivedAt: summary.lastArrivedAt,
        receptionCount: Number(summary.receptionCount),
        pathCount: Number(summary.pathCount),
        unknownPathReceptionCount: Number(summary.unknownPathReceptionCount),
        possibleRepeatCount: Number(summary.possibleRepeatCount),
        routeTypes: summary.routeTypes,
        observerCount: Number(summary.observerCount),
        regionCount,
        region:
            firstRegionCodes.join(", ") +
            (regionCount > firstRegionCodes.length
                ? ` +${regionCount - firstRegionCodes.length}`
                : ""),
    };
}

export type PacketGroup = ReturnType<typeof counts> & {
    id: string;
    displayAlias: string;
    payloadVersion: number;
    payload: GroupFieldsFragment["payload"];
    fullReceptionCount: number;
    fullPathCount: number;
    full: ReturnType<typeof counts>;
};

export function groupRow(node: GroupFieldsFragment) {
    const { id, displayAlias, payloadVersion } = node;
    const full = counts(node.full);
    const group: PacketGroup = {
        id,
        displayAlias,
        payloadVersion,
        payload: node.payload,
        ...counts(node.summary),
        full,
        fullReceptionCount: full.receptionCount,
        fullPathCount: full.pathCount,
    };
    const packetType = (Object.keys(packetTypes) as PacketTypeCode[]).find(
        (code) => packetTypes[code][0] === node.payloadType,
    );
    return {
        id,
        group,
        code: displayAlias,
        scope: node.scopeName ?? undefined,
        unresolvedScopeCode: node.unresolvedScopeCode ?? undefined,
        packetType,
        arrivedAt: group.firstArrivedAt,
        region: group.region,
        route: group.routeTypes.length === 1 ? routes[group.routeTypes[0]] : "unavailable",
        summary: payloadSummary(node.payload),
    } satisfies PacketTableRow;
}

export async function readGroup(id: string, selection: GroupSelection, signal: AbortSignal) {
    const { meshPacketGroupById: node } = await packetGraphQL().request({
        document: PacketGroupDocument,
        variables: { id, ...selection },
        signal,
    });
    if (!node) throw new Error("Missing group response");
    return node.__typename === "MeshPacketGroup" ? groupRow(node) : null;
}

export async function readGroups(ids: string[], selection: GroupSelection, signal: AbortSignal) {
    const { meshPacketGroupsByIds } = await packetGraphQL().request({
        document: PacketGroupsByIdsDocument,
        variables: { ids, ...selection },
        signal,
    });
    return meshPacketGroupsByIds.map(groupRow);
}

export function applyHearing(
    row: PacketTableRow,
    event: LiveReceptionFragment,
    selection: GroupSelection,
): PacketTableRow {
    const group = row.group;
    if (!group || row.id !== event.sharedPayloadId) return row;
    const time = sortableInstant(event.arrivedAt);
    // At or below the persisted high-water mark, this may already be included.
    // An earlier timestamp is still safe to take as a minimum, never as a delta.
    const increment = Number(time > sortableInstant(group.full.lastArrivedAt));
    const matches =
        !selection.search && matchesPacketFilters(receptionRow(event), selection.filter);
    function changes(summary: PacketGroup["full"]) {
        return {
            receptionCount: summary.receptionCount + increment,
            lastArrivedAt: increment ? event.arrivedAt : summary.lastArrivedAt,
            ...(time < sortableInstant(summary.firstArrivedAt)
                ? { firstArrivedAt: event.arrivedAt, firstReceptionId: event.id }
                : {}),
        };
    }
    const full = { ...group.full, ...changes(group.full) };
    const next = {
        ...group,
        ...(matches ? changes(group) : {}),
        full,
        fullReceptionCount: full.receptionCount,
    };
    return { ...row, arrivedAt: next.firstArrivedAt, group: next };
}

// Same descending (arrival, kind, UUID) order as the history cursor.
export function newerGroup(a: PacketTableRow, b: PacketTableRow) {
    const left = sortableInstant(a.arrivedAt),
        right = sortableInstant(b.arrivedAt);
    if (left !== right) return left > right;
    if (!!a.group !== !!b.group) return !a.group;
    return a.id > b.id;
}

export type GroupPageParam = { before?: string; after?: string; aroundReceptionId?: string };
export async function readGroupPage(
    selection: GroupSelection,
    page: GroupPageParam,
    signal: AbortSignal,
) {
    const {
        meshPacketGroups: { edges, pageInfo },
    } = await packetGraphQL().request({
        document: PacketGroupHistoryDocument,
        variables: { ...selection, ...page, ...(page.before ? { first: null, last: 32 } : {}) },
        signal,
    });
    return {
        rows: edges.map<PacketTableRow>(({ node }) =>
            node.__typename === "MeshPacketGroup" ? groupRow(node) : receptionRow(node),
        ),
        next: nextPage(pageInfo, page.after ?? null),
        previous: nextPage(
            { hasNextPage: pageInfo.hasPreviousPage, endCursor: pageInfo.startCursor },
            page.before ?? null,
        ),
    };
}
