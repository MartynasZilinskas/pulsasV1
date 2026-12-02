import { useQuery } from "@tanstack/react-query";
import { GraphQLClient } from "graphql-request";
import { InitialMapCenterDocument } from "../../generated/graphql";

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
