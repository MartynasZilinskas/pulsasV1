import { createClient } from "graphql-ws";
import type { Client } from "graphql-ws";
import { liveActivityStore } from "../live-activity.ts";

let disposeSharedSocket: (() => void) | undefined;

export function getGraphQLSocket() {
    return liveActivityStore.getState().socketClient;
}

export function openGraphQLSocket(url: string, onDisconnect: (reason: unknown) => void) {
    if (getGraphQLSocket()) closeGraphQLSocket();
    let acknowledged = false;
    const client = createClient({
        url,
        retryAttempts: 0,
        connectionAckWaitTimeout: 5000,
        on: {
            connecting: () => {
                if (getGraphQLSocket() === client)
                    liveActivityStore.setState({ transportStatus: "connecting" });
            },
            connected: () => {
                if (getGraphQLSocket() !== client) return;
                acknowledged = true;
                liveActivityStore.setState({
                    transportStatus: "connected",
                    disconnectedAt: undefined,
                });
            },
            closed: disconnect,
            error: disconnect,
        },
    });

    function disconnect(reason: unknown) {
        if (getGraphQLSocket() !== client) return;
        disposeSharedSocket = undefined;
        liveActivityStore.setState({
            socketClient: undefined,
            transportStatus: "disconnected",
            disconnectedAt: Date.now(),
        });
        // Disposing also prevents graphql-ws from reconnecting after a normal close.
        disposeClient(client);
        onDisconnect(reason);
    }

    disposeSharedSocket = () => {
        // dispose() alone waits for the connection acknowledgment.
        if (!acknowledged) client.terminate();
        disposeClient(client);
    };
    liveActivityStore.setState({ socketClient: client, transportStatus: "idle" });
    return client;
}

export function closeGraphQLSocket() {
    const dispose = disposeSharedSocket;
    disposeSharedSocket = undefined;
    liveActivityStore.setState({
        socketClient: undefined,
        transportStatus: "idle",
        disconnectedAt: undefined,
    });
    dispose?.();
}

function disposeClient(client: Client) {
    // The pending acknowledgment can reject on close; the transport already reports it.
    void Promise.resolve(client.dispose()).catch(() => undefined);
}
