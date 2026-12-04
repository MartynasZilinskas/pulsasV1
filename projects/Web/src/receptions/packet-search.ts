import type { MeshPacketSearchInput } from "../generated/graphql.ts";

export function parsePacketSearch(input: string): MeshPacketSearchInput {
    const term = input.trim();
    if (!term || term.length > 200 || term.includes("\0"))
        throw new Error("Enter a search term of 1–200 characters without NUL.");
    return { term };
}
