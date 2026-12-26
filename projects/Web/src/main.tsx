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
import {
    createContext,
    lazy,
    StrictMode,
    Suspense,
    use,
    useEffect,
    useRef,
    type ComponentProps,
} from "react";
import { createRoot } from "react-dom/client";
import { AppShell } from "./components/layout/app-shell";
import { PathSession, usePathSession } from "./components/packets/path-investigation";
import { LoadingState, PageFailure } from "./components/ui/generic-states";
import { NodeRegistrySync } from "./nodes/node-registry-sync";
import { GeographySync } from "./geography";
import {
    type InvestigationSearch,
    parseInvestigationUrl,
    parseUuid,
    presentedInvestigation,
    validateInvestigationSearch,
} from "./receptions/investigation-search";
import { subscribeToLivePacketReceptions } from "./receptions/live-packet-receptions";

const MapPage = lazy(() => import("./routes/map/page"));
const PacketsPage = lazy(() => import("./routes/packets/page"));
const ChannelsPage = lazy(() => import("./routes/channels/page"));
const NodesPage = lazy(() => import("./routes/nodes/page"));
const FullNodePage = lazy(() => import("./routes/nodes/full-page"));
const AnalyticsPage = lazy(() => import("./routes/analytics/page"));
const NetworkHealthPage = lazy(() => import("./routes/network-health/page"));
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

type ThreadPosition = ComponentProps<typeof ChannelsPage>["readingPosition"];
const ChannelReadingPosition = createContext<ThreadPosition>(undefined);

function ChannelsRoute() {
    const { channel, message } = useSearch({ from: "/app/channels" });
    const navigate = useNavigate({ from: "/channels" });
    return (
        <Suspense fallback={<LoadingState label="Loading channels" />}>
            <ChannelsPage
                channelId={channel ?? null}
                linkedMessageId={message}
                readingPosition={use(ChannelReadingPosition)}
                onSelectMessage={(id) => {
                    void navigate({
                        search: { channel, message: id },
                        replace: true,
                        resetScroll: false,
                    });
                }}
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
            return Boolean(route && !route.search.from);
        },
    });
    useEffect(() => {
        if (eligible) return subscribeToLivePacketReceptions();
    }, [eligible]);
    return null;
}

function InvestigationShell() {
    const readingPosition: ThreadPosition = useRef(null);
    const reception = useMatches({
        select: (matches) => {
            const leaf = matches.at(-1);
            if (leaf?.routeId === "/app/channels" && leaf.status === "success")
                return leaf.search.inspect === "reception" ? leaf.search.reception : undefined;
            const search: InvestigationSearch | undefined = presentedInvestigation(matches)?.search;
            return search?.group && search.inspect !== "reception" ? undefined : search?.reception;
        },
    });
    const session = usePathSession(reception);
    return (
        <PathSession value={session}>
            <ChannelReadingPosition value={readingPosition}>
                <AppShell />
            </ChannelReadingPosition>
        </PathSession>
    );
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
    component: InvestigationShell,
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
    validateSearch: (
        search: Record<string, unknown>,
    ): {
        channel?: string;
        message?: string;
        path?: string;
        reception?: string;
        inspect?: "reception";
    } => {
        const channel = typeof search.channel === "string" ? search.channel : undefined;
        const message =
            search.message === undefined ? undefined : parseUuid(search.message, "message");
        if (!channel || !message) return { channel, message };
        const { path, reception, inspect } = search;
        if (
            path !== undefined &&
            (typeof path !== "string" || !path || path.length > 200 || path.includes("\0"))
        )
            throw new Error("Invalid packet path.");
        if (inspect !== undefined && (inspect !== "reception" || !reception))
            throw new Error("Invalid reception selection.");
        return {
            channel,
            message,
            path,
            inspect,
            reception: reception === undefined ? undefined : parseUuid(reception, "reception"),
        };
    },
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
    validateSearch: (search: Record<string, unknown>): { view?: "quality" | "observers" } =>
        search.view === "quality" || search.view === "observers" ? { view: search.view } : {},
    component: AnalyticsRoute,
    errorComponent: RouteFailure,
});

function AnalyticsRoute() {
    const { view } = useSearch({ from: "/app/analytics" });
    const navigate = useNavigate({ from: "/analytics" });
    return (
        <Suspense fallback={<LoadingState label="Loading analytics" />}>
            <AnalyticsPage
                view={view ?? "traffic"}
                onViewChange={(next) => {
                    void navigate({
                        search: { view: next === "traffic" ? undefined : next },
                        resetScroll: false,
                    });
                }}
            />
        </Suspense>
    );
}

const networkHealth = createRoute({
    getParentRoute: () => appRoute,
    path: "/network-health",
    component: () => (
        <Suspense fallback={<LoadingState label="Loading network health" />}>
            <NetworkHealthPage />
        </Suspense>
    ),
    errorComponent: RouteFailure,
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
            networkHealth,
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
