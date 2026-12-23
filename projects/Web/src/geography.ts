import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";
import { reconnectNodeRegistry } from "./nodes/node-registry-sync";

type Areas = GeoJSON.FeatureCollection<
    GeoJSON.Polygon | GeoJSON.MultiPolygon,
    { name: string; level: string; parent: string | null }
>;
type Associations = { territories: Record<string, string>; scopes: Record<string, string> };

function useCatalogue() {
    return useQuery({
        queryKey: ["geography"],
        queryFn: async ({ signal }) => {
            const response = await fetch("/geography/areas.geojson", { signal });
            if (response.status === 404) return null;
            if (!response.ok) throw new Error(`Boundary request failed: ${response.status}`);
            const { associations, ...areas }: Areas & { associations: Associations } =
                await response.json();
            return { areas, associations, revision: response.headers.get("ETag") };
        },
        retry: false,
        staleTime: 60_000,
        refetchInterval: 60_000,
    }).data;
}

export function useGeography() {
    return useCatalogue() ?? undefined;
}

export function GeographySync() {
    const catalogue = useCatalogue();
    const revision = catalogue === null ? null : catalogue?.revision;
    const previous = useRef<string | null | undefined>(undefined);
    const client = useQueryClient();
    useEffect(() => {
        if (revision === undefined) return;
        if (previous.current !== undefined && previous.current !== revision) {
            reconnectNodeRegistry();
            void client.invalidateQueries({ queryKey: ["node-observers"] });
            void client.invalidateQueries({ queryKey: ["packet-reception-filter-options"] });
        }
        previous.current = revision;
    }, [client, revision]);
    return null;
}
