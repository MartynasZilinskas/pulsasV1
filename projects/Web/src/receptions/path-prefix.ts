import type {
    MeshPacketPathPrefixWidth,
    PathAssessmentStatus,
    PathHopOutcome,
} from "../generated/graphql.ts";

export const pathPrefixBytes = {
    ONE_BYTE: 1,
    TWO_BYTES: 2,
    THREE_BYTES: 3,
    RESERVED: null,
} as const;

// Every hop in a wire path uses the same width. An older assessment can predate
// the current minimum; lowering it cannot recover evidence excluded at ingestion.
export function excludedByHopPolicy(
    width: MeshPacketPathPrefixWidth,
    assessment: {
        status: PathAssessmentStatus;
        hops: readonly { outcome: PathHopOutcome }[];
    },
    minimum: number,
) {
    const bytes = pathPrefixBytes[width];
    return (
        assessment.status === "POLICY_EXCLUDED" ||
        assessment.hops.some((hop) => hop.outcome === "POLICY_EXCLUDED") ||
        (assessment.hops.length > 0 && bytes !== null && bytes < minimum)
    );
}
