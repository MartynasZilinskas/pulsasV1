import { createClient } from "graphql-ws";
import type { Client } from "graphql-ws";
import { liveActivityStore } from "../live-activity.ts";

let shared: { client: Client; dispose: () => void } | undefined;

export function getGraphQLSocket() {
    return shared?.client;
}

export function openGraphQLSocket(url: string, onDisconnect: (reason: unknown) => void) {
    if (shared) closeGraphQLSocket();
    let acknowledged = false;
    const client = createClient({
        url,
        retryAttempts: 0,
        connectionAckWaitTimeout: 5000,
        on: {
            connecting: () => liveActivityStore.setState({ transportStatus: "connecting" }),
            connected: () => {
                acknowledged = true;
                liveActivityStore.setState({ transportStatus: "connected" });
            },
            closed: disconnect,
            error: disconnect,
        },
    });

    function disconnect(reason: unknown) {
        if (shared?.client !== client) return;
        shared = undefined;
        // Disposing also prevents graphql-ws from reconnecting after a normal close.
        disposeClient(client);
        liveActivityStore.setState({ transportStatus: "disconnected" });
        onDisconnect(reason);
    }

    shared = {
        client,
        dispose: () => {
            // dispose() alone waits for the connection acknowledgment.
            if (!acknowledged) client.terminate();
            disposeClient(client);
        },
    };
    return client;
}

export function closeGraphQLSocket() {
    const socket = shared;
    shared = undefined;
    socket?.dispose();
    liveActivityStore.setState({ transportStatus: "idle" });
}

function disposeClient(client: Client) {
    // The pending acknowledgment can reject on close; the transport already reports it.
    void Promise.resolve(client.dispose()).catch(() => undefined);
}
