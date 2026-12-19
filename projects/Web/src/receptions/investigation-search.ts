import {
    defaultParseSearch,
    useMatches,
    useNavigate,
    type AnyRouteMatch,
} from "@tanstack/react-router";
import type { MeshPacketType } from "../generated/graphql.ts";
import { packetTypes } from "./packet-data.ts";
import { parsePacketSearch } from "./packet-search.ts";

declare module "@tanstack/react-router" {
    interface HistoryState {
        packetSearchSubmission?: string;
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
    observerIds?: string[];
    regionCodes?: string[];
    packetTypes?: MeshPacketType[];
    from?: string;
    to?: string;
    reception?: string;
    node?: string;
    packetSearch?: string;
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
    observerIds,
    regionCodes,
    packetTypes,
    from,
    to,
    reception,
    node,
    packetSearch,
}: InvestigationSearch) {
    return { observerIds, regionCodes, packetTypes, from, to, reception, node, packetSearch };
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
    if (reception && node) throw new Error("Select either a reception or a node, not both.");
    const packetSearch = input.packetSearch;
    if (packetSearch !== undefined) {
        if (typeof packetSearch !== "string" || packetSearch.length > 220)
            throw new Error("Invalid packet search.");
        parsePacketSearch(packetSearch);
    }

    return {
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
    };
}

export function useInvestigationSearch() {
    const route = useMatches({ select: presentedInvestigation });
    const search: InvestigationSearch = route?.search ?? {};
    const navigate = useNavigate();
    return {
        search,
        updateSearch(
            update: (current: InvestigationSearch) => InvestigationSearch,
            { replace = false, submitPacketSearch = false } = {},
        ) {
            if (!route) return;
            const next = update(search);
            // Keep the result chain out of the shareable URL and carry it across perspectives.
            const submission = submitPacketSearch
                ? crypto.getRandomValues(new Uint32Array(4)).join("-")
                : undefined;
            void navigate({
                to: route.routeId === investigationRoutes.map ? "/map" : "/packets",
                search: { ...search, ...investigationSearchParams(next) },
                state: (previous) => ({
                    packetSearchSubmission: next.packetSearch
                        ? (submission ?? previous.packetSearchSubmission)
                        : undefined,
                }),
                replace,
                resetScroll: false,
                hash: true,
            });
        },
    };
}
