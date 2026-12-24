import { print } from "graphql";
import { GraphQLClient } from "graphql-request";
import { useEffect } from "react";
import { NodeRegistryChangesDocument, NodeRegistryDocument } from "../generated/graphql.ts";
import type {
    NodeRegistryChangesSubscription,
    NodeRegistryQuery,
    NodeRegistryQueryVariables,
} from "../generated/graphql.ts";
import { closeGraphQLSocket, openGraphQLSocket } from "../graphql/socket.ts";
import { applyRegistryPage, nodeRegistryStore, upsertMeshNode } from "./node-registry.ts";
import { mergeLastReceived, pruneLastReceived } from "./use-last-received.ts";

const nodeChanged = print(NodeRegistryChangesDocument);

type RegistryRun = {
    url: string;
    abort: AbortController;
    unsubscribe?: () => void;
    snapshot?: { seenIds: Set<string>; liveIds: Set<string> };
};

let current: RegistryRun | undefined;

export function NodeRegistrySync() {
    useEffect(() => {
        const url = import.meta.env.PULSAS_GRAPHQL_SOCKET_URL as string | undefined;
        if (!url) return;
        let disposed = false;
        let stop: (() => void) | undefined;
        // StrictMode's setup/cleanup probe must not start a throwaway registry load.
        queueMicrotask(() => {
            if (!disposed) stop = startNodeRegistrySync(url);
        });
        return () => {
            disposed = true;
            stop?.();
        };
    }, []);

    return null;
}

export function startNodeRegistrySync(url: string) {
    if (current) return;
    startRun(url);
    return () => {
        stopRun();
        nodeRegistryStore.setState(({ loadStatus }) => ({
            syncStatus: "idle",
            loadStatus: loadStatus === "loading" ? "interrupted" : loadStatus,
        }));
    };
}

export function reconnectNodeRegistry() {
    if (!current) return;
    const { url } = current;
    stopRun();
    startRun(url);
}

function startRun(url: string) {
    const run: RegistryRun = { url, abort: new AbortController() };
    current = run;
    nodeRegistryStore.setState(({ loadGeneration }) => ({
        loadGeneration: loadGeneration + 1,
        loadStatus: "loading",
        minimumHopPrefixBytes: null,
        syncStatus: "requested",
        loadError: null,
        syncError: null,
    }));
    void loadRegistry(run);

    const client = openGraphQLSocket(url, (reason) => endSubscription(run, reason));
    run.unsubscribe = client.subscribe<NodeRegistryChangesSubscription>(
        { query: nodeChanged },
        {
            next: (result) => {
                if (current !== run || !run.unsubscribe) return;
                if (result.errors?.length || !result.data) {
                    endSubscription(
                        run,
                        result.errors?.length
                            ? result.errors
                            : new Error("Node registry subscription returned no data"),
                    );
                    return;
                }
                nodeRegistryStore.setState({ syncStatus: "receiving" });
                const change = result.data.meshNodeChanged;
                if (!change) return;
                const { lastReceivedAt, ...node } = change;
                mergeLastReceived([{ publicKey: node.publicKey, lastReceivedAt }]);
                run.snapshot?.seenIds.add(node.id);
                run.snapshot?.liveIds.add(node.id);
                upsertMeshNode(node);
            },
            error: (reason) => endSubscription(run, reason),
            complete: () => endSubscription(run, new Error("Node registry subscription ended")),
        },
    );
}

function stopRun() {
    if (!current) return;
    const run = current;
    current = undefined;
    run.abort.abort();
    run.unsubscribe?.();
    closeGraphQLSocket();
}

function endSubscription(run: RegistryRun, reason: unknown) {
    if (current !== run || !run.unsubscribe) return;
    const unsubscribe = run.unsubscribe;
    run.unsubscribe = undefined;
    unsubscribe();
    nodeRegistryStore.setState({ syncStatus: "stale", syncError: reason });
}

async function loadRegistry(run: RegistryRun) {
    const { seenIds, liveIds } = (run.snapshot = {
        seenIds: new Set<string>(),
        liveIds: new Set<string>(),
    });
    let after: string | null = null;
    try {
        const http = new GraphQLClient(new URL("/graphql", location.origin).href);
        while (!run.abort.signal.aborted) {
            const variables: NodeRegistryQueryVariables = { after };
            const page: NodeRegistryQuery = await http.request({
                document: NodeRegistryDocument,
                variables,
                signal: run.abort.signal,
            });
            if (current !== run) return;

            const { edges, pageInfo } = page.meshNodes;
            // A live metadata change wins, but the page may have a later advert arrival.
            const arrivals = [];
            const nodes = [];
            for (const edge of edges) {
                const { lastReceivedAt, ...node } = edge.node;
                arrivals.push({ publicKey: node.publicKey, lastReceivedAt });
                seenIds.add(node.id);
                if (!liveIds.has(node.id)) nodes.push(node);
            }
            mergeLastReceived(arrivals);
            applyRegistryPage(
                nodes,
                page.minimumAdvertPrefixBytes,
                page.minimumHopPrefixBytes,
                pageInfo.hasNextPage ? undefined : seenIds,
            );

            if (!pageInfo.hasNextPage) {
                pruneLastReceived(nodeRegistryStore.getState().nodesById.values());
                return;
            }
            if (!pageInfo.endCursor || pageInfo.endCursor === after)
                throw new Error("Node registry cursor did not advance");
            after = pageInfo.endCursor;
        }
    } catch (loadError) {
        if (current === run) nodeRegistryStore.setState({ loadStatus: "error", loadError });
    } finally {
        run.snapshot = undefined;
    }
}
