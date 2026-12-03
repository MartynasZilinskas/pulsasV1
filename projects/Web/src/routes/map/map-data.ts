import { replaceEqualDeep, skipToken, useQuery } from "@tanstack/react-query";
import { GraphQLClient } from "graphql-request";
import { useMemo, useState } from "react";
import { pathScene, type EvidenceHop } from "../../components/map/map-path-evidence";
import type { MapPreviewScene } from "../../components/map/map-preview";
import {
    InitialMapCenterDocument,
    MapNodeDetailsDocument,
    type PathHopOutcome,
} from "../../generated/graphql";
import type { MeshNodeRecord } from "../../nodes/node-registry";
import type { LocatedMapAnchor } from "./map-active-panel";

const emptyRoute: MapPreviewScene = { markers: [], paths: [] };
const absentHop: EvidenceHop = { prefix: "", matches: [] };

type AssessedHop = {
    position: number;
    prefix: string;
    outcome: PathHopOutcome;
    selectedCandidate?: { nodeId: string } | null;
};

function selectedReceptionRoute(
    anchors: ReadonlyMap<string, LocatedMapAnchor>,
    receptionId: string | undefined,
    hops?: readonly AssessedHop[],
): MapPreviewScene {
    if (!receptionId || !hops?.length) return emptyRoute;
    const steps: EvidenceHop[] = [];
    for (const { position, prefix, outcome, selectedCandidate } of hops) {
        while (steps.length < position) steps.push(absentHop);
        const anchor =
            outcome === "RESOLVED" && selectedCandidate
                ? anchors.get(selectedCandidate.nodeId)
                : undefined;
        steps[position] = { prefix, matches: anchor ? [{ anchor, confidence: "Strong" }] : [] };
    }
    return pathScene(steps, undefined, receptionId, "break");
}

export function useSelectedReceptionRoute(
    anchors: ReadonlyMap<string, LocatedMapAnchor>,
    receptionId: string | undefined,
    hops?: readonly AssessedHop[],
) {
    const next = useMemo(
        () => selectedReceptionRoute(anchors, receptionId, hops),
        [anchors, receptionId, hops],
    );
    const [previous, setPrevious] = useState(next);
    const route = replaceEqualDeep(previous, next);
    if (route !== previous) setPrevious(route);
    return route;
}

export function mapCoordinates(location: MeshNodeRecord["location"]) {
    if (!location) return;
    const { longitude, latitude } = location;
    if (
        !Number.isFinite(longitude) ||
        !Number.isFinite(latitude) ||
        Math.abs(longitude) > 180 ||
        Math.abs(latitude) > 90
    )
        return;
    return [longitude, latitude] as const;
}

export function useMapNodeDetails(
    id: string | undefined,
    registryNode: MeshNodeRecord | undefined,
) {
    return useQuery({
        queryKey: ["map-node-details", id],
        queryFn: id
            ? async ({ signal }) => {
                  const client = new GraphQLClient(new URL("/graphql", location.origin).href);
                  const { meshNodeById } = await client.request({
                      document: MapNodeDetailsDocument,
                      variables: { id },
                      signal,
                  });
                  return meshNodeById;
              }
            : skipToken,
        enabled: Boolean(id) && !registryNode,
        retry: false,
    });
}

export function useInitialMapCenter() {
    const query = useQuery({
        queryKey: ["initial-map-center"],
        queryFn: async ({ signal }) => {
            const client = new GraphQLClient(new URL("/graphql", location.origin).href);
            const { initialMapCenter } = await client.request({
                document: InitialMapCenterDocument,
                signal,
            });
            return initialMapCenter
                ? ([initialMapCenter.longitude, initialMapCenter.latitude] as const)
                : null;
        },
        staleTime: Infinity,
        retry: false,
    });
    return { center: query.data ?? null, resolved: query.isSuccess, pending: query.isPending };
}
