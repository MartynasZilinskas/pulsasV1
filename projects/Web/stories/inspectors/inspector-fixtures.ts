import type {
    PacketPathCandidate,
    PacketPathHop,
} from "../../src/components/packets/packet-path-chain";
import type { PathEndpoint } from "../../src/components/packets/path-investigation";
import type { MeshNodeRecord } from "../../src/nodes/node-registry";
import { groupRow as toGroupRow } from "../../src/receptions/packet-groups";
import type { PacketOverviewData } from "../../src/routes/packets/packet-overview";
import { incompletePath, investigatedPath } from "../packet-evidence/path-fixtures";

export const now = "2026-11-20T14:35:00Z";
const arrivals = ["2026-11-20T14:32:05Z", "2026-11-20T14:32:07Z", "2026-11-20T14:32:12Z"];
const registryDefaults = {
    hasAcceptedAdvert: true,
    lifecycle: null,
    advertPathPrefixWidth: "ONE_BYTE",
    sourceType: "MqttBroker",
    regionCode: "KUN",
} as const;
const { name, coordinates } = investigatedPath.source;
export const advertNode = {
    ...registryDefaults,
    id: "market-square",
    name,
    publicKey: "A4".padEnd(64, "0"),
    role: "CLIENT",
    actsAsObserver: false,
    location: { longitude: coordinates[0], latitude: coordinates[1] },
} satisfies MeshNodeRecord;
const matching = {
    firstReceptionId: "north-1",
    firstArrivedAt: arrivals[0],
    lastArrivedAt: arrivals[1],
    receptionCount: 2,
    observerCount: 1,
    pathCount: 1,
    unknownPathReceptionCount: 0,
    possibleRepeatCount: 1,
    regionCount: 1,
    firstRegionCodes: ["KUN"],
    routeTypes: ["FLOOD"],
} as const;

export const groupRow = toGroupRow({
    id: "00000000-0000-4000-8000-000000000001",
    displayAlias: "AC78F2",
    scopeName: "Lithuania",
    unresolvedScopeCode: null,
    payloadType: "ADVERT",
    payloadVersion: 1,
    payload: {
        __typename: "AdvertPayload",
        name: advertNode.name,
        role: advertNode.role,
        type: 4,
        publicKey: advertNode.publicKey,
        signatureStatus: "VERIFIED",
    },
    summary: matching,
    full: {
        ...matching,
        lastArrivedAt: arrivals[2],
        receptionCount: 4,
        observerCount: 3,
        regionCount: 3,
        pathCount: 3,
        firstRegionCodes: ["KUN", "KLP", "VNO"],
    },
});

const schedules: Partial<Record<string, MeshNodeRecord["lifecycle"]>> = {
    north: {
        state: "STALE",
        asOf: now,
        advertAt: "2026-11-13T14:32:03Z",
        staleAt: "2026-11-15T16:32:03Z",
        pendingAt: "2026-12-13T14:32:03Z",
        deleteAt: "2026-12-27T14:32:03Z",
    },
    river: {
        state: "PENDING_DELETION",
        asOf: now,
        advertAt: "2026-10-19T14:32:03Z",
        staleAt: "2026-10-21T16:32:03Z",
        pendingAt: "2026-11-18T14:32:03Z",
        deleteAt: "2026-12-02T14:32:03Z",
    },
};

export function nodeFor(candidate: PacketPathCandidate): MeshNodeRecord {
    const { assessment, name, publicKey, coordinates, observer, role } = candidate;
    const id = assessment?.nodeId ?? publicKey;
    return {
        ...registryDefaults,
        id,
        lifecycle: schedules[id] ?? null,
        name,
        publicKey,
        role: role ?? null,
        actsAsObserver: !!observer,
        location: coordinates ? { longitude: coordinates[0], latitude: coordinates[1] } : null,
    };
}

type ReceptionExample = {
    overview: PacketOverviewData;
    path: { source?: PathEndpoint; observer?: PathEndpoint; hops: readonly PacketPathHop[] };
    pathKey: string;
    groupContext?: { outside?: boolean; possibleRepeat?: boolean; matchesWire?: boolean };
};

const north = investigatedPath.hops[0].candidates[0];
const completePath: ReceptionExample["path"] = {
    ...investigatedPath,
    hops: [
        {
            ...investigatedPath.hops[0],
            outcome: "Resolved",
            candidates: [
                { ...north, assessment: { nodeId: "north", selected: true, supportCount: 6 } },
            ],
        },
        investigatedPath.hops[1],
    ],
};

function reception(
    id: string,
    pathKey: string,
    code: string,
    arrivedAt: string,
    path: ReceptionExample["path"],
    groupContext?: ReceptionExample["groupContext"],
): ReceptionExample {
    const direct = pathKey === "direct";
    const region = path.observer?.name ?? "KUN";
    const observerKey = (region === "KUN" ? "DA" : region === "KLP" ? "BC" : "F3").padEnd(64, "0");
    const row = {
        id,
        code,
        arrivedAt,
        region,
        sharedPayloadId: groupContext && groupRow.id,
        scope: groupRow.scope,
        packetType: direct ? "0x02" : groupRow.packetType,
        summary: direct ? "Source aa · Destination bb" : groupRow.summary,
        route: direct ? "direct" : "flood",
    } as const;
    return {
        pathKey,
        path,
        groupContext,
        overview: {
            reception: {
                row,
                observer: region,
                observerKey,
                matchingNode: {
                    id: region,
                    name: region,
                    publicKey: observerKey,
                    role: "REPEATER",
                },
                broker: "Example broker",
                heardAt:
                    id === "north-2" ? null : new Date(Date.parse(arrivedAt) - 240).toISOString(),
                rssi: region === "KUN" ? -87 : -102,
                snr: region === "KUN" ? 8.5 : 3.25,
            },
            packet: {
                id: `packet-${code}`,
                code,
                summary: direct
                    ? undefined
                    : {
                          advertPublicKey: advertNode.publicKey,
                          advertNodeId: advertNode.id,
                          advertSignatureWarning: undefined,
                          message: null,
                          channelHash: null,
                      },
                facts: direct
                    ? [
                          { label: "Source hash", value: "aa" },
                          { label: "Destination hash", value: "bb" },
                          { label: "Message", value: "Encrypted contents unavailable" },
                      ]
                    : [],
                path: {
                    kind: row.route,
                    status: direct ? "Unsupported" : path === completePath ? "Resolved" : "Partial",
                    prefixWidth: 1,
                    hops: path.hops.map(({ id, prefix, outcome }) => ({
                        id,
                        prefix,
                        outcome: outcome ?? "Unknown",
                    })),
                },
            },
        },
    };
}

export const receptions = [
    reception("north-1", "north", "A41000", arrivals[0], completePath, {}),
    reception("north-2", "north", "A41000", arrivals[1], completePath, { possibleRepeat: true }),
    reception(
        "river-1",
        "river",
        "A41002",
        arrivals[2],
        {
            ...investigatedPath,
            observer: { name: "VNO", coordinates: [25.28, 54.69] },
        },
        { outside: true },
    ),
    reception("missing-1", "missing", "B4AC07", arrivals[0], incompletePath),
    reception("direct-1", "direct", "AA21BF", arrivals[0], {
        hops: ["2C", "E7"].map((prefix) => ({
            id: prefix,
            prefix,
            outcome: "Unknown",
            candidates: [],
            candidateNote: "Remaining route · not assessed",
        })),
    }),
    reception(
        "coast-1",
        "coast",
        "A41001",
        "2026-11-20T14:32:06.200Z",
        {
            source: investigatedPath.source,
            observer: { name: "KLP", coordinates: [21.14, 55.71] },
            hops: [investigatedPath.hops[0]],
        },
        { outside: true },
    ),
];
