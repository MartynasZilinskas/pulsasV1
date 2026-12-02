import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";
import { channelProxy } from "./channel-proxy.ts";

let port = Number(process.env.PORT ?? 5173);

export default defineConfig(({ command, isPreview }) => {
    const gateway = process.env.PULSAS_GATEWAY_URL;
    const proxy = channelProxy(gateway ?? "http://127.0.0.1:5100", () => port);
    const socketUrl =
        command === "serve" && !isPreview && gateway !== undefined
            ? new URL("/graphql/ws", gateway.replace(/^http:/i, "ws:")).href
            : "";
    return {
        define: { "import.meta.env.PULSAS_GRAPHQL_SOCKET_URL": JSON.stringify(socketUrl) },
        plugins: [
            react(),
            {
                name: "pulsas-readiness",
                configResolved(config) {
                    // Includes CLI overrides such as --port; never trust the request's Host port.
                    port = config.server.port;
                },
                configureServer(server) {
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
            },
        },
    };
});
