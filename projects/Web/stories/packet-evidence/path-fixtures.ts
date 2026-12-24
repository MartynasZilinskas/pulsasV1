import type {
    PacketPathCandidate,
    PacketPathHop,
    PacketPathIndicator,
} from "../../src/components/packets/packet-path-chain";

export const indicators = [
    { value: "squares", label: "Squares" },
    { value: "dots", label: "Edge dots" },
    { value: "corner", label: "Corner pips" },
    { value: "underline", label: "Segmented underline" },
    { value: "ambiguity", label: "Ambiguity mark" },
    { value: "count", label: "Extra count · vertical" },
    { value: "count-horizontal", label: "Extra count · horizontal (default)" },
] as const satisfies readonly { value: PacketPathIndicator; label: string }[];

function candidate(
    prefix: string,
    index: number,
    confidence: PacketPathCandidate["confidence"],
    name = `Candidate ${index}`,
): PacketPathCandidate {
    const reasons =
        confidence === "Strong" ? ["Prefix match", "Neighbor support"] : ["Prefix match only"];
    return {
        name,
        publicKey:
            prefix +
            index
                .toString(16)
                .toUpperCase()
                .padStart(64 - prefix.length, "0"),
        confidence,
        reasons,
        reason: reasons.join(" · "),
    };
}

function exampleHop(index: number, prefix: string, strong: number, weak: number): PacketPathHop {
    return {
        id: `${prefix}-${index + 1}`,
        prefix,
        candidates: [
            ...Array.from({ length: strong }, (_, i) => candidate(prefix, i + 1, "Strong")),
            ...Array.from({ length: weak }, (_, i) => candidate(prefix, strong + i + 1, "Weak")),
        ],
    };
}

const comparisonCounts = [
    [1, 0],
    [1, 1],
    [1, 2],
    [1, 3],
    [1, 6],
    [0, 3],
    [0, 0],
    [3, 1],
    [0, 1],
] as const;
export const comparisonHops = comparisonCounts.map(([strong, weak], index) =>
    exampleHop(index, (0xaa + index).toString(16).toUpperCase(), strong, weak),
);

export const shortPath = [
    { id: "2C", prefix: "2C", candidates: [candidate("2C", 1, "Strong", "Hilltop repeater")] },
    {
        id: "B4",
        prefix: "B4",
        candidates: [
            candidate("B4", 1, "Strong", "North relay"),
            candidate("B4", 2, "Weak", "Riverside relay"),
        ],
    },
    { id: "E7", prefix: "E7", candidates: [] },
] satisfies PacketPathHop[];

const north: PacketPathCandidate = {
    ...candidate("B4", 1, "Strong", "North relay"),
    role: "REPEATER",
    coordinates: [23.91, 54.94],
    assessment: { nodeId: "north", selected: false, supportCount: 6 },
};
const river: PacketPathCandidate = {
    ...candidate("B4", 2, "Strong", "Riverside relay"),
    role: "REPEATER",
    coordinates: [23.95, 54.88],
    assessment: { nodeId: "river", selected: false, supportCount: 4 },
};
const unlocated: PacketPathCandidate = {
    ...candidate("B4", 3, "Weak", "Old town repeater"),
    role: "REPEATER",
};
const hill: PacketPathCandidate = {
    ...candidate("2C", 1, "Strong", "Hilltop repeater"),
    role: "REPEATER",
    observer: true,
    coordinates: [24.01, 54.93],
    assessment: { nodeId: "hill", selected: true, supportCount: 3 },
};
const east: PacketPathCandidate = {
    ...candidate("E7", 1, "Weak", "East relay · Community radio station"),
    role: "REPEATER",
    coordinates: [24.08, 54.96],
};
const first: PacketPathHop = {
    id: "hop-1",
    prefix: "B4",
    outcome: "Ambiguous",
    candidates: [north, river, unlocated],
    preferredPublicKey: north.publicKey,
};

export const investigatedPath = {
    source: { name: "Market square", coordinates: [23.84, 54.9] as const },
    observer: { name: "KUN", coordinates: [24.12, 54.98] as const },
    hops: [
        first,
        {
            id: "hop-2",
            prefix: "2C",
            outcome: "Resolved",
            candidates: [hill],
            preferredPublicKey: hill.publicKey,
        },
        {
            ...first,
            id: "hop-3",
            candidates: [
                north,
                { ...river, assessment: { nodeId: "river", selected: false, supportCount: 7 } },
                unlocated,
            ],
            preferredPublicKey: river.publicKey,
        },
        {
            id: "hop-4",
            prefix: "E7",
            outcome: "Ambiguous",
            candidates: [east, candidate("E7", 2, "Weak", "Depot relay")],
            preferredPublicKey: east.publicKey,
        },
    ] satisfies PacketPathHop[],
};

export const incompletePath = {
    hops: [
        {
            id: "hop-1",
            prefix: "B4",
            outcome: "Unresolved",
            candidates: [unlocated],
            preferredPublicKey: unlocated.publicKey,
        },
        { id: "hop-2", prefix: "AC", outcome: "Unknown", candidates: [] },
        {
            id: "hop-3",
            prefix: "E7",
            outcome: "Unknown",
            candidates: [],
            candidateNote: "Candidate evidence unavailable",
        },
    ] satisfies PacketPathHop[],
};

export const densityPaths = (
    [
        [1, 64],
        [2, 32],
        [3, 16],
    ] as const
).map(([bytes, count]) => ({
    label: `${bytes}-byte prefixes, ${count} hops`,
    hops: Array.from({ length: count }, (_, index) => {
        const prefix = (0xaa + (index % 12)).toString(16).toUpperCase().repeat(bytes);
        const [strong, weak] = comparisonCounts[index % comparisonCounts.length];
        return exampleHop(index, prefix, strong, weak);
    }),
}));
