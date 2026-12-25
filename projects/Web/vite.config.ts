import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";
import { channelProxy, isLocalRequest } from "./channel-proxy.ts";

let port = Number(process.env.PORT ?? 5173);

export default defineConfig(({ command, isPreview }) => {
    const gateway = process.env.PULSAS_GATEWAY_URL;
    const generator =
        command === "serve" && !isPreview ? process.env.PULSAS_SIMULATOR_URL : undefined;
    if (generator !== undefined && !/^http:\/\/127\.0\.0\.1:\d{1,5}$/.test(generator)) {
        throw new Error("PULSAS_SIMULATOR_URL must be an HTTP loopback origin with a port.");
    }
    const proxy = channelProxy(gateway ?? "http://127.0.0.1:5100", () => port);
    const socketUrl =
        command === "serve" && !isPreview && gateway !== undefined
            ? new URL("/graphql/ws", gateway.replace(/^http:/i, "ws:")).href
            : "";
    return {
        // Avoid re-optimizing an existing cache while the lazy health route mounts.
        optimizeDeps: { include: ["@ui-sdk/react/timeline"] },
        define: {
            "import.meta.env.PULSAS_GRAPHQL_SOCKET_URL": JSON.stringify(socketUrl),
            "import.meta.env.VITE_SIMULATED_STATUS": JSON.stringify(String(!!generator)),
        },
        plugins: [
            react(),
            {
                name: "pulsas-readiness",
                configResolved(config) {
                    // Includes CLI overrides such as --port; never trust the request's Host port.
                    port = config.server.port;
                },
                configureServer(server) {
                    if (generator) {
                        server.middlewares.use(async (request, response, next) => {
                            if (request.url !== "/traffic/observers" || request.method !== "GET") {
                                return next();
                            }
                            if (!isLocalRequest(request, port)) {
                                response.writeHead(403).end();
                                return;
                            }
                            try {
                                const snapshot = await fetch(`${generator}/traffic/observers`, {
                                    redirect: "error",
                                    signal: AbortSignal.timeout(3000),
                                });
                                response.statusCode = snapshot.status;
                                response.setHeader("Content-Type", "application/json");
                                response.end(
                                    snapshot.ok ? JSON.stringify(await snapshot.json()) : "[]",
                                );
                            } catch {
                                response.statusCode = 502;
                                response.end();
                            }
                        });
                    }
                    server.middlewares.use("/health", (_request, response) => {
                        response.setHeader("Content-Type", "text/plain; charset=utf-8");
                        response.end("OK");
                    });
                },
            },
        ],
        server: {
            host: "127.0.0.1",
            port,
            strictPort: true,
            proxy: {
                "^/graphql(?:\\?|$)": proxy,
                "^/geography/areas\\.geojson$": proxy,
            },
        },
    };
});
