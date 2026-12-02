import type { IncomingMessage } from "node:http";
import type { ProxyOptions } from "vite";

const isLoopback = (host: string) => ["localhost", "127.0.0.1", "[::1]"].includes(host);

export function channelProxy(target: string, port: () => number): ProxyOptions {
    const upstream = new URL(target);
    if (
        upstream.protocol !== "http:" ||
        !isLoopback(upstream.hostname) ||
        upstream.username ||
        upstream.password ||
        upstream.pathname !== "/" ||
        upstream.search ||
        upstream.hash
    ) {
        throw new Error("PULSAS_GATEWAY_URL must be an HTTP loopback origin");
    }
    return {
        target: upstream.origin,
        changeOrigin: true,
        bypass(request, response) {
            if (!isLocalRequest(request, port())) {
                response?.writeHead(403);
                response?.end();
                return false;
            }
            // Forward only same-origin local requests; retain Gateway's own origin check.
            if (request.headers.origin !== undefined) request.headers.origin = upstream.origin;
        },
    };
}

export function isLocalRequest(
    request: Pick<IncomingMessage, "headers" | "rawHeaders">,
    port: number,
): boolean {
    try {
        const host = request.headers.host;
        if (
            !host ||
            ["origin", "host"].some(
                (header) =>
                    request.rawHeaders.filter(
                        (value, index) => index % 2 === 0 && value.toLowerCase() === header,
                    ).length > 1,
            )
        )
            return false;
        const local = new URL(`http://${host}`);
        if (
            !isLoopback(local.hostname) ||
            Number(local.port || 80) !== port ||
            local.host !== host ||
            local.pathname !== "/" ||
            local.username ||
            local.password ||
            local.search ||
            local.hash
        )
            return false;
        return request.headers.origin === undefined || request.headers.origin === local.origin;
    } catch {
        return false;
    }
}
