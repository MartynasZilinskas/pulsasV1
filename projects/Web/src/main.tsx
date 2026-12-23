import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import {
    createRootRoute,
    createRoute,
    createRouter,
    Outlet,
    redirect,
    RouterProvider,
    SearchParamError,
    useMatches,
    useNavigate,
    useSearch,
} from "@tanstack/react-router";
import { lazy, StrictMode, Suspense, useEffect } from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "./components/layout/app-shell";
import { LoadingState, PageFailure } from "./components/ui/generic-states";
import { NodeRegistrySync } from "./nodes/node-registry-sync";
import { GeographySync } from "./geography";
import {
    parseInvestigationUrl,
    parseUuid,
    presentedInvestigation,
    validateInvestigationSearch,
} from "./receptions/investigation-search";
import { subscribeToLivePacketReceptions } from "./receptions/live-packet-receptions";
import { SectionPage } from "./routes/section-page";

const MapPage = lazy(() => import("./routes/map/page"));
const PacketsPage = lazy(() => import("./routes/packets/page"));
const ChannelsPage = lazy(() => import("./routes/channels/page"));
const NodesPage = lazy(() => import("./routes/nodes/page"));
const FullNodePage = lazy(() => import("./routes/nodes/full-page"));
const SimulatedObservers =
    import.meta.env.DEV && import.meta.env.VITE_SIMULATED_STATUS === "true"
        ? lazy(() => import("./routes/observers/simulated-observers"))
        : null;

function NodesRoute() {
    const { node, view, observer } = useSearch({ from: "/app/nodes" });
    const navigate = useNavigate({ from: "/nodes" });
    return (
        <Suspense fallback={<LoadingState label="Loading nodes" />}>
            <NodesPage
                view={view ?? "all"}
                observerId={observer ?? null}
                onViewChange={(next) => {
                    void navigate({
                        search: { view: next === "observers" ? next : undefined },
                        resetScroll: false,
                    });
                }}
                selectedId={node ?? null}
                onSelect={(id, replace = false) => {
                    void navigate({
                        search: { view, node: id ?? undefined },
                        replace,
                        resetScroll: false,
                    });
                }}
            />
        </Suspense>
    );
}

function ChannelsRoute() {
    const { channel, message } = useSearch({ from: "/app/channels" });
    const navigate = useNavigate({ from: "/channels" });
    return (
        <Suspense fallback={<LoadingState label="Loading channels" />}>
            <ChannelsPage
                channelId={channel ?? null}
                linkedMessageId={message}
                onClearLinkedMessage={() => {
                    void navigate({ search: { channel }, replace: true, resetScroll: false });
                }}
                onSelectChannel={(id) => {
                    void navigate({ search: { channel: id ?? undefined } });
                }}
            />
        </Suspense>
    );
}

function RouteFailure({ error }: { error: unknown }) {
    if (error instanceof SearchParamError)
        return <PageFailure title="Invalid investigation link" description={error.message} />;
    return (
        <PageFailure
            title="Unable to load this page"
            retryLabel="Reload page"
            onRetry={() => window.location.reload()}
        />
    );
}

function ReceptionSubscription() {
    const eligible = useMatches({
        select: (matches) => {
            const route = presentedInvestigation(matches);
            // A bounded table is frozen, but its selected group's full evidence is not.
            return Boolean(route && (!route.search.from || route.search.group));
        },
    });
    useEffect(() => {
        if (eligible) return subscribeToLivePacketReceptions();
    }, [eligible]);
    return null;
}

const rootRoute = createRootRoute({
    component: () => (
        <>
            <ReceptionSubscription />
            <Outlet />
        </>
    ),
});
const appRoute = createRoute({
    getParentRoute: () => rootRoute,
    id: "app",
    component: AppShell,
});
const index = createRoute({
    getParentRoute: () => appRoute,
    path: "/",
    beforeLoad: () => {
        throw redirect({ to: "/packets", replace: true });
    },
});
const packets = createRoute({
    getParentRoute: () => appRoute,
    path: "/packets",
    validateSearch: validateInvestigationSearch,
    component: () => (
        <Suspense fallback={<LoadingState label="Loading packets" />}>
            <PacketsPage />
        </Suspense>
    ),
    errorComponent: RouteFailure,
});
const channels = createRoute({
    getParentRoute: () => appRoute,
    path: "/channels",
    validateSearch: (search: Record<string, unknown>): { channel?: string; message?: string } => ({
        channel: typeof search.channel === "string" ? search.channel : undefined,
        message: search.message === undefined ? undefined : parseUuid(search.message, "message"),
    }),
    component: ChannelsRoute,
    errorComponent: RouteFailure,
});
const map = createRoute({
    getParentRoute: () => appRoute,
    path: "/map",
    validateSearch: validateInvestigationSearch,
    component: () => (
        <Suspense fallback={<LoadingState label="Loading map workspace" />}>
            <MapPage />
        </Suspense>
    ),
    errorComponent: RouteFailure,
});
const nodes = createRoute({
    getParentRoute: () => appRoute,
    path: "/nodes",
    validateSearch: (
        search: Record<string, unknown>,
    ): {
        node?: string;
        view?: "observers";
        observer?: string;
    } => {
        const node = search.node === undefined ? undefined : parseUuid(search.node, "node");
        if (search.view !== "observers") return { node };
        return {
            view: "observers",
            node,
            observer:
                node || search.observer === undefined
                    ? undefined
                    : parseUuid(search.observer, "observer"),
        };
    },
    component: NodesRoute,
    errorComponent: RouteFailure,
});
const fullNode = createRoute({
    getParentRoute: () => appRoute,
    path: "/nodes/$nodeId",
    params: { parse: ({ nodeId }) => ({ nodeId: parseUuid(nodeId, "node") }) },
    component: function FullNodeRoute() {
        const { nodeId } = fullNode.useParams();
        return (
            <Suspense fallback={<LoadingState label="Loading node details" />}>
                <FullNodePage nodeId={nodeId} />
            </Suspense>
        );
    },
    errorComponent: RouteFailure,
});
const observers = createRoute({
    getParentRoute: () => appRoute,
    path: "/observers",
    validateSearch: (search: Record<string, unknown>): { observer?: string } => ({
        observer:
            search.observer === undefined ? undefined : parseUuid(search.observer, "observer"),
    }),
    beforeLoad: ({ search }) => {
        throw redirect({
            to: "/nodes",
            search: { view: "observers", observer: search.observer },
            replace: true,
        });
    },
    errorComponent: RouteFailure,
});
const simulator = createRoute({
    getParentRoute: () => appRoute,
    path: "/simulated-observers",
    component: () =>
        SimulatedObservers && (
            <Suspense fallback={<LoadingState label="Loading simulated observers" />}>
                <SimulatedObservers />
            </Suspense>
        ),
    errorComponent: RouteFailure,
});
const analytics = createRoute({
    getParentRoute: () => appRoute,
    path: "/analytics",
    component: () => <SectionPage section="Analytics" />,
});
const router = createRouter({
    parseSearch: parseInvestigationUrl,
    routeTree: rootRoute.addChildren([
        appRoute.addChildren([
            index,
            packets,
            channels,
            map,
            nodes,
            fullNode,
            observers,
            ...(SimulatedObservers ? [simulator] : []),
            analytics,
        ]),
    ]),
    scrollRestoration: true,
});
const queryClient = new QueryClient();

declare module "@tanstack/react-router" {
    interface Register {
        router: typeof router;
    }
}

const root = document.getElementById("root");
if (!root) throw new Error("Pulsas app root was not found");

createRoot(root).render(
    <StrictMode>
        <QueryClientProvider client={queryClient}>
            <NodeRegistrySync />
            {import.meta.env.PULSAS_GRAPHQL_SOCKET_URL && <GeographySync />}
            <RouterProvider router={router} />
        </QueryClientProvider>
    </StrictMode>,
);
