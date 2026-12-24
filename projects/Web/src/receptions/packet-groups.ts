import type { PacketTableRow } from "../components/packets/packet-table";
import type { PacketTypeCode } from "../components/packets/packet-type-badge";
import {
    PacketGroupDocument,
    PacketGroupHistoryDocument,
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
import type { LivePacket } from "./live-receptions.ts";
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
            const prior = retained[position++];
            result.push(retainLiveSummary(entries.get(prior.id)!, prior));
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
    displayAlias?: string;
    provisional?: boolean;
    hasLiveSummary?: boolean;
    payloadVersion?: number;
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
        summary: node.payload ? payloadSummary(node.payload) : "Summary unavailable",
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

// The feed can evict a processed hearing before its immutable history page is replaced.
// Keep only the presentation, never use a partial payload as inspector evidence.
function retainLiveSummary(row: PacketTableRow, prior: PacketTableRow): PacketTableRow {
    if (!row.group || row.group.payload || row.group.hasLiveSummary || !prior.group?.hasLiveSummary)
        return row;
    return {
        ...row,
        packetType: row.packetType ?? prior.packetType,
        summary: prior.summary,
        group: { ...row.group, hasLiveSummary: true },
    };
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
    const reception = receptionRow(event);
    const matches = !selection.search && matchesPacketFilters(reception, selection.filter);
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
    // Capture can precede decoding, even for a hearing already counted in history.
    if (
        matches &&
        !group.payload &&
        event.packet.__typename === "MeshPacket" &&
        event.packet.payload
    ) {
        next.hasLiveSummary = true;
        return { ...row, arrivedAt: next.firstArrivedAt, group: next, summary: reception.summary };
    }
    return { ...row, arrivedAt: next.firstArrivedAt, group: next };
}

// Explicit reads may overlap a delivery. Keep newer live facts in the table only.
export function mergePendingHearings(
    fresh: PacketTableRow,
    current: PacketTableRow,
): PacketTableRow {
    if (!fresh.group || !current.group) return fresh;
    function merge(server: PacketGroup["full"], live: PacketGroup["full"]) {
        return {
            ...server,
            receptionCount: Math.max(server.receptionCount, live.receptionCount),
            ...(sortableInstant(live.firstArrivedAt) < sortableInstant(server.firstArrivedAt)
                ? { firstArrivedAt: live.firstArrivedAt, firstReceptionId: live.firstReceptionId }
                : {}),
            ...(sortableInstant(live.lastArrivedAt) > sortableInstant(server.lastArrivedAt)
                ? { lastArrivedAt: live.lastArrivedAt }
                : {}),
        };
    }
    const full = merge(fresh.group.full, current.group.full);
    const group = {
        ...fresh.group,
        ...merge(fresh.group, current.group),
        full,
        fullReceptionCount: full.receptionCount,
    };
    return retainLiveSummary({ ...fresh, arrivedAt: group.firstArrivedAt, group }, current);
}

// Same descending (arrival, kind, UUID) order as the history cursor.
export function newerGroup(a: PacketTableRow, b: PacketTableRow) {
    const left = sortableInstant(a.arrivedAt),
        right = sortableInstant(b.arrivedAt);
    if (left !== right) return left > right;
    if (!!a.group !== !!b.group) return !a.group;
    return a.id > b.id;
}

// These are observations in the retained feed, not the group's lifetime totals.
function observedCounts(events: readonly LivePacket[]): PacketGroup["full"] {
    const observers = new Set<string>();
    const regions = new Set<string>();
    const paths = new Set<string>();
    const routeTypes = new Set<GroupCountsFragment["routeTypes"][number]>();
    let first = events[0],
        last = first,
        unknownPathReceptionCount = 0;
    for (const event of events) {
        if (sortableInstant(event.arrivedAt) < sortableInstant(first.arrivedAt)) first = event;
        if (sortableInstant(event.arrivedAt) > sortableInstant(last.arrivedAt)) last = event;
        if (event.observer) observers.add(event.observer.id);
        if (event.region) regions.add(event.region.code);
        const { packet } = event;
        if (packet.__typename !== "MeshPacket") continue;
        routeTypes.add(packet.routeType);
        if (
            packet.pathHops &&
            packet.pathPrefixWidth !== "RESERVED" &&
            packet.payload?.__typename !== "TracePayload" &&
            event.pathAssessment?.status !== "UNSUPPORTED_VERSION"
        ) {
            const kind = packet.routeType.endsWith("FLOOD") ? "flood" : "direct";
            paths.add(
                `${kind}:${packet.pathPrefixWidth}:${packet.pathHops.map((hop) => hop.prefix).join("/")}`,
            );
        } else unknownPathReceptionCount++;
    }
    return counts({
        firstArrivedAt: first.arrivedAt,
        firstReceptionId: first.id,
        lastArrivedAt: last.arrivedAt,
        receptionCount: events.length,
        pathCount: paths.size,
        unknownPathReceptionCount,
        possibleRepeatCount: 0,
        regionCount: regions.size,
        firstRegionCodes: [...regions].slice(0, 3),
        observerCount: observers.size,
        routeTypes: [...routeTypes],
    });
}

export function liveGroupRows(
    history: readonly PacketTableRow[],
    events: readonly LivePacket[],
    selection: GroupSelection,
    hasNewer: boolean,
    hasOlder: boolean,
) {
    if (
        !events.length ||
        selection.search ||
        selection.filter.arrivedFrom ||
        selection.filter.arrivedTo
    )
        return history;
    const hearings = new Map<string, LivePacket[]>();
    for (let i = events.length - 1; i >= 0; i--) {
        const event = events[i];
        const id = event.sharedPayloadId ?? event.id;
        const group = hearings.get(id);
        if (group) group.push(event);
        else hearings.set(id, [event]);
    }
    const rows = history.map((row) => {
        const group = hearings.get(row.id);
        if (!group) return row;
        hearings.delete(row.id);
        return group.reduce((current, event) => applyHearing(current, event, selection), row);
    });
    const added: PacketTableRow[] = [];
    for (const [id, group] of hearings) {
        const matching = group.filter((event) =>
            matchesPacketFilters(receptionRow(event), selection.filter),
        );
        if (!matching.length) continue;
        const event = matching[0];
        const reception = receptionRow(event);
        let row: PacketTableRow = reception;
        if (event.sharedPayloadId) {
            const summary = observedCounts(matching);
            const full = matching.length === group.length ? summary : observedCounts(group);
            const decoded = matching.find(
                ({ packet }) => packet.__typename === "MeshPacket" && packet.payload,
            );
            const details = decoded && decoded !== event ? receptionRow(decoded) : reception;
            // The wire packet's own alias is not the shared group's code.
            let displayAlias: string | undefined;
            for (const { packet } of group) {
                if (packet.__typename === "MeshPacket" && packet.sharedPayload?.id === id)
                    displayAlias = packet.sharedPayload.displayAlias;
            }
            row = {
                id,
                code: displayAlias ?? "—",
                arrivedAt: summary.firstArrivedAt,
                region: summary.region,
                route: summary.routeTypes.length === 1 ? reception.route : "unavailable",
                scope: reception.scope,
                unresolvedScopeCode: reception.unresolvedScopeCode,
                packetType: details.packetType,
                summary:
                    decoded || event.packet.__typename === "MeshPacketDecodeError"
                        ? details.summary
                        : "Summary unavailable",
                group: {
                    id,
                    displayAlias,
                    hasLiveSummary: !!decoded,
                    provisional: true,
                    // The live row has a summary, but no verified inspector destinations.
                    payload: null,
                    ...summary,
                    full,
                    fullReceptionCount: full.receptionCount,
                    fullPathCount: full.pathCount,
                },
            };
        }
        if (hasNewer && (!history.length || newerGroup(row, history[0]))) continue;
        if (hasOlder && (!history.length || newerGroup(history.at(-1)!, row))) continue;
        added.push(row);
    }
    if (!added.length) return rows;
    added.sort((a, b) => (newerGroup(a, b) ? -1 : 1));
    const merged: PacketTableRow[] = [];
    let index = 0;
    for (const row of rows) {
        while (index < added.length && newerGroup(added[index], row)) merged.push(added[index++]);
        merged.push(row);
    }
    return merged.concat(added.slice(index));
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
