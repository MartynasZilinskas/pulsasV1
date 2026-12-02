import { skipToken, useQuery } from "@tanstack/react-query";
import { GraphQLClient } from "graphql-request";
import { InitialMapCenterDocument, MapNodeDetailsDocument } from "../../generated/graphql";
import type { MeshNodeRecord } from "../../nodes/node-registry";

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
