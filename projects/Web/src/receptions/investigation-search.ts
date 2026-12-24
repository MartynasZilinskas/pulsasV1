import {
    defaultParseSearch,
    useMatches,
    useNavigate,
    type AnyRouteMatch,
} from "@tanstack/react-router";
import { createContext, use, useCallback } from "react";
import type { MeshForwardingKind, MeshPacketType } from "../generated/graphql.ts";
import { packetTypes } from "./packet-data.ts";
import { parsePacketSearch } from "./packet-search.ts";

declare module "@tanstack/react-router" {
    interface HistoryState {
        packetSearchSubmission?: string;
        inspectedReception?: string;
    }
}

export function parseInvestigationUrl(search: string) {
    const parsed: Record<string, unknown> = defaultParseSearch(search);
    const terms = new URLSearchParams(search).getAll("packetSearch");
    // The router also interprets unquoted numeric query parameters as numbers.
    if (terms.length === 1 && typeof parsed.packetSearch !== "string")
        parsed.packetSearch = terms[0];
    return parsed;
}

export type InvestigationSearch = {
    forwarding?: { nodeId: string; kind: MeshForwardingKind; scopeKey?: string };
    observerIds?: string[];
    regionCodes?: string[];
    packetTypes?: MeshPacketType[];
    from?: string;
    to?: string;
    reception?: string;
    node?: string;
    packetSearch?: string;
    packetMode?: "groups" | "receptions";
    group?: string;
    path?: string;
    evidence?: "all";
    inspect?: "reception";
};

export function packetMode(search: InvestigationSearch) {
    return search.packetMode ?? (search.reception && !search.group ? "receptions" : "groups");
}

export function showFullGroup(search: InvestigationSearch) {
    return !search.forwarding || search.evidence === "all";
}

export const clearGroup = {
    group: undefined,
    path: undefined,
    evidence: undefined,
    inspect: undefined,
};

export const investigationRoutes = { map: "/app/map", packets: "/app/packets" } as const;

export function presentedInvestigation(matches: readonly AnyRouteMatch[]) {
    const leaf = matches.at(-1);
    if (
        (leaf?.routeId === investigationRoutes.map ||
            leaf?.routeId === investigationRoutes.packets) &&
        matches.every(
            ({ status, searchError, paramsError, _notFound }) =>
                status === "success" &&
                searchError === undefined &&
                paramsError === undefined &&
                !_notFound,
        )
    )
        return leaf;
}

export function investigationSearchParams({
    forwarding,
    observerIds,
    regionCodes,
    packetTypes,
    from,
    to,
    reception,
    node,
    packetSearch,
    packetMode,
    group,
    path,
    evidence,
    inspect,
}: InvestigationSearch) {
    return {
        forwarding,
        observerIds,
        regionCodes,
        packetTypes,
        from,
        to,
        reception,
        node,
        packetSearch,
        packetMode,
        group,
        path,
        evidence,
        inspect,
    };
}

const uuid = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i;
const utc = /^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d{1,9}))?Z$/;
const supportedTypes = new Set<string>(Object.values(packetTypes).map(([type]) => type));

export function parseUuid(value: unknown, key: string) {
    if (typeof value !== "string" || value.length !== 36 || !uuid.test(value))
        throw new Error(`Invalid ${key} UUID.`);
    return value.toLowerCase();
}

function parseInstant(value: unknown) {
    const match = typeof value === "string" ? utc.exec(value) : null;
    if (!match || match[0] !== value) throw new Error("Expected UTC arrival times.");
    const [, seconds, fraction = ""] = match;
    const time = Date.parse(`${seconds}Z`);
    if (!Number.isFinite(time) || new Date(time).toISOString().slice(0, 19) !== seconds)
        throw new Error("Invalid arrival time.");
    // Fixed-width fractional seconds preserve precision and sort chronologically.
    return `${seconds}.${fraction.padEnd(9, "0")}Z`;
}

function parseList<T extends string>(
    value: unknown,
    key: string,
    parse: (item: unknown) => T,
): T[] | undefined {
    if (value === undefined) return;
    if (!Array.isArray(value) || value.length > 100) throw new Error(`Invalid ${key} filter.`);
    const items = [...new Set(value.map(parse))].sort();
    return items.length ? items : undefined;
}

function parseForwarding(value: unknown, from?: string): InvestigationSearch["forwarding"] {
    if (value === undefined) return;
    if (!from) throw new Error("Forwarding requires an arrival range.");
    if (!value || typeof value !== "object" || !("nodeId" in value) || !("kind" in value))
        throw new Error("Invalid forwarding filter.");
    const nodeId = parseUuid(value.nodeId, "repeater");
    const { kind } = value;
    if (kind !== "ALL" && kind !== "NON_ADVERT" && kind !== "ADVERT")
        throw new Error("Invalid forwarding kind.");
    const scopeKey = "scopeKey" in value ? value.scopeKey : undefined;
    if (
        scopeKey !== undefined &&
        (typeof scopeKey !== "string" ||
            !/^(?:unscoped|code:[0-9A-F]{4}|#[^\0\r\n]+)$/.test(scopeKey))
    )
        throw new Error("Invalid forwarding scope.");
    return { nodeId, kind, scopeKey };
}

export function validateInvestigationSearch(input: Record<string, unknown>): InvestigationSearch {
    const from = input.from === undefined ? undefined : parseInstant(input.from);
    const to = input.to === undefined ? undefined : parseInstant(input.to);
    if ((from === undefined) !== (to === undefined) || (from && to && from >= to))
        throw new Error("Expected an increasing arrival range with both bounds.");

    const regionCodes = parseList(input.regionCodes, "region", (item) => {
        if (typeof item !== "string" || !item.length) throw new Error("Invalid region code.");
        return item;
    });
    // Match the server's serialized region-list budget, including escaped characters.
    if (
        regionCodes &&
        JSON.stringify(regionCodes).replace(
            /\\(?:["\\bfnrt]|u[\da-f]{4})|[^\x20-\x7e]|[&<>'+`]/gi,
            (unit) => (unit === '\\"' || unit.length === 1 ? "\\u0000" : unit),
        ).length > 1400
    )
        throw new Error("Region filter is too large.");

    const reception =
        input.reception === undefined ? undefined : parseUuid(input.reception, "reception");
    const node = input.node === undefined ? undefined : parseUuid(input.node, "node");
    const group = input.group === undefined ? undefined : parseUuid(input.group, "group");
    const { packetMode, path, evidence, inspect } = input;
    if (packetMode !== undefined && packetMode !== "groups" && packetMode !== "receptions")
        throw new Error("Invalid packet mode.");
    if (
        path !== undefined &&
        (!group ||
            typeof path !== "string" ||
            !path.length ||
            path.length > 200 ||
            path.includes("\0"))
    )
        throw new Error("Invalid packet path.");
    if (evidence !== undefined && (!group || evidence !== "all"))
        throw new Error("Invalid evidence scope.");
    if (inspect !== undefined && (!group || !reception || inspect !== "reception"))
        throw new Error("Invalid reception selection.");
    if (group && (node || packetMode === "receptions")) throw new Error("Invalid group selection.");
    if (reception && node) throw new Error("Select either a reception or a node, not both.");
    const packetSearch = input.packetSearch;
    if (packetSearch !== undefined) {
        if (typeof packetSearch !== "string" || packetSearch.length > 220)
            throw new Error("Invalid packet search.");
        parsePacketSearch(packetSearch);
    }

    return {
        forwarding: parseForwarding(input.forwarding, from),
        observerIds: parseList(input.observerIds, "observer", (item) =>
            parseUuid(item, "observer"),
        ),
        regionCodes,
        packetTypes: parseList(input.packetTypes, "packet type", (item) => {
            if (typeof item !== "string" || !supportedTypes.has(item))
                throw new Error("Unsupported packet type.");
            return item as MeshPacketType;
        }),
        from,
        to,
        reception,
        node,
        packetSearch,
        packetMode,
        group,
        path,
        evidence,
        inspect,
    };
}

export const InspectorSearch = createContext<ReturnType<typeof useRouteSearch> | null>(null);

export function useInvestigationSearch() {
    const route = useRouteSearch();
    return use(InspectorSearch) ?? route;
}

function useRouteSearch() {
    const route = useMatches({ select: presentedInvestigation });
    const search: InvestigationSearch = route?.search ?? {};
    const navigate = useNavigate();
    const routeId = route?.routeId;
    const updateSearch = useCallback(
        (
            update: (current: InvestigationSearch) => InvestigationSearch,
            { replace = false, submitPacketSearch = false } = {},
        ) => {
            if (!routeId) return;
            const next = update(search);
            // Keep the result chain out of the shareable URL and carry it across perspectives.
            const submission = submitPacketSearch
                ? crypto.getRandomValues(new Uint32Array(4)).join("-")
                : undefined;
            void navigate({
                to: routeId === investigationRoutes.map ? "/map" : "/packets",
                search: { ...search, ...investigationSearchParams(next) },
                state: (previous) => ({
                    inspectedReception:
                        next.group && next.group === search.group
                            ? (next.reception ?? search.reception ?? previous.inspectedReception)
                            : undefined,
                    packetSearchSubmission: next.packetSearch
                        ? (submission ?? previous.packetSearchSubmission)
                        : undefined,
                }),
                replace,
                resetScroll: false,
                hash: true,
            });
        },
        [navigate, routeId, search],
    );
    return { search, updateSearch };
}
