import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import {
    createMemoryHistory,
    createRootRoute,
    createRoute,
    createRouter,
    RouterProvider,
} from "@tanstack/react-router";
import { createContext, use, useLayoutEffect, useState, type ReactNode } from "react";
import type { NodeActivityQuery } from "../../src/generated/graphql";
import { nodeRegistryStore } from "../../src/nodes/node-registry";
import { validateInvestigationSearch } from "../../src/receptions/investigation-search";
import { groupSelection } from "../../src/receptions/packet-groups";
import type { useNodeDetails } from "../../src/routes/nodes/node-details";
import type {
    useGroupEvidence,
    useGroupReceptions,
} from "../../src/routes/packets/use-group-evidence";
import { advertNode, groupRow, nodeFor, receptions } from "./inspector-fixtures";

const Content = createContext<ReactNode>(null);
const selection = { regionCodes: ["KUN"] };
const candidates = receptions.flatMap(({ path }) => path.hops.flatMap((hop) => hop.candidates));
const nodes = new Map([advertNode, ...candidates.map(nodeFor)].map((node) => [node.id, node]));

function previewRouter() {
    const root = createRootRoute();
    const app = createRoute({ getParentRoute: () => root, id: "app" });
    const packets = createRoute({
        getParentRoute: () => app,
        path: "/packets",
        validateSearch: validateInvestigationSearch,
        component: () => use(Content),
    });
    return createRouter({
        routeTree: root.addChildren([app.addChildren([packets])]),
        history: createMemoryHistory({
            initialEntries: [
                `/packets?group=${groupRow.id}&regionCodes=${JSON.stringify(selection.regionCodes)}`,
            ],
        }),
    });
}

function previewQueries() {
    const client = new QueryClient({
        defaultOptions: {
            queries: {
                staleTime: Infinity,
                gcTime: Infinity,
                retry: false,
                // A fixture miss must never fall through to a workspace GraphQL request.
                persister: () => {
                    throw new Error("Missing inspector fixture");
                },
            },
        },
    });
    seedGroup(client);
    seedNodes(client);
    return client;
}

function seedGroup(client: QueryClient) {
    const key = ["packet-groups", groupRow.id, undefined];
    const variables = { id: groupRow.id, ...groupSelection(selection), scope: "FULL" };
    const rows = receptions
        .filter(({ groupContext }) => groupContext)
        .sort(
            (a, b) =>
                Date.parse(a.overview.reception.row.arrivedAt) -
                Date.parse(b.overview.reception.row.arrivedAt),
        );
    const regions: ReturnType<typeof useGroupEvidence>["regions"]["items"] = [];
    const paths: ReturnType<typeof useGroupEvidence>["paths"]["items"] = [];
    for (const code of new Set(rows.map(({ overview }) => overview.reception.row.region))) {
        const inRegion = rows.filter(({ overview }) => overview.reception.row.region === code);
        const { row } = inRegion[0].overview.reception;
        regions.push({
            code,
            firstArrivedAt: row.arrivedAt,
            firstReceptionId: row.id,
            receptionCount: inRegion.length,
        });
    }
    for (const path of new Set(rows.map((item) => item.pathKey))) {
        const examples = rows.filter((item) => item.pathKey === path);
        const first = examples[0];
        paths.push({
            key: path,
            kind: "flood",
            width: 1,
            prefixes: first.path.hops.map(({ prefix }) => prefix),
            progressLength: null,
            receptionCount: examples.length,
            possibleRepeatCount: examples.filter((item) => item.groupContext?.possibleRepeat)
                .length,
        });
        const items: ReturnType<typeof useGroupReceptions>["items"] = examples.map(
            ({ overview: { reception }, groupContext }) => ({
                id: reception.row.id,
                code: reception.row.code,
                arrivedAt: reception.row.arrivedAt,
                region: reception.row.region,
                observer: reception.observer,
                observerKey: reception.observerKey,
                matchingNode: reception.matchingNode,
                rssi: reception.rssi,
                snr: reception.snr,
                pathKey: path,
                matchesSelection: !groupContext?.outside,
                matchesWire: !!groupContext?.matchesWire,
                possibleRepeat: !!groupContext?.possibleRepeat,
                observerPathReceptionCount: examples.filter(
                    (item) => item.overview.reception.observerKey === reception.observerKey,
                ).length,
            }),
        );
        client.setQueryData([...key, "receptions", { ...variables, path }], page({ items }));
    }
    client.setQueryData([...key, "paths", variables], page({ items: paths }));
    client.setQueryData([...key, "regions", variables], page({ items: regions }));
}

function seedNodes(client: QueryClient) {
    for (const { id, actsAsObserver, lifecycle } of nodes.values()) {
        const lastAdvertAt = lifecycle?.advertAt ?? "2026-11-20T14:32:03Z";
        const received = new Date(Date.parse(lastAdvertAt) + 2000).toISOString();
        const activity: NodeActivityQuery = {
            meshNodeActivity: {
                firstSeenAt: "2026-10-13T10:14:00Z",
                lastReceivedAt: received,
                lastAdvertAt,
                heardIn: [{ regionCode: "KUN", lastReceivedAt: received }],
                neighbors: [
                    {
                        id: id === "north" ? "river" : "north",
                        observations: 9,
                        outgoing: 6,
                        incoming: 3,
                    },
                ],
            },
            meshNodeById: actsAsObserver
                ? {
                      observer: {
                          id,
                          firmwareVersion: "1.12",
                          hardwareModel: "Heltec V3",
                          clientVersion: "1.0",
                          deviceUptimeSeconds: 86400,
                          uptimeSeconds: 120,
                      },
                  }
                : null,
        };
        client.setQueryData(["node-activity", id, actsAsObserver, true], activity);
        const rows: ReturnType<typeof useNodeDetails>["receptions"] = [
            {
                id: `advert-${id}`,
                packetType: undefined,
                regionCode: "KUN",
                arrivedAt: received,
                heardAt: new Date(Date.parse(lastAdvertAt) + 1000).toISOString(),
                hops: 2,
                snr: 8.5,
                rssi: -87,
            },
        ];
        client.setQueryData(["node-receptions", id, true, undefined], page({ rows }));
    }
}

function page(data: { items: unknown[] } | { rows: unknown[] }) {
    return { pages: [{ ...data, next: null }], pageParams: [null] };
}

export function InspectorEnvironment({ children }: { children: ReactNode }) {
    const [router] = useState(previewRouter);
    const [client] = useState(previewQueries);
    useLayoutEffect(() => {
        const { nodesById } = nodeRegistryStore.getState();
        nodeRegistryStore.setState({ nodesById: nodes });
        return () => nodeRegistryStore.setState({ nodesById });
    }, []);
    return (
        <QueryClientProvider client={client}>
            <Content value={children}>
                <RouterProvider router={router} />
            </Content>
        </QueryClientProvider>
    );
}
