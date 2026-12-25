import { useInfiniteQuery } from "@tanstack/react-query";
import {
    DistantLinkHealthDocument,
    ForwardingDeclineHealthDocument,
    LinkDeclineHealthDocument,
    NetworkHealthDocument,
    NightGapHealthDocument,
    ObserverReceptionHealthDocument,
    PropagationHealthDocument,
    RepeaterActivityHealthDocument,
    ResolutionDeclineHealthDocument,
    RouteChangeHealthDocument,
    RoutingLoopHealthDocument,
    type DistantLinkHealthQuery,
    type ForwardingDeclineHealthQuery,
    type LinkDeclineHealthQuery,
    type NetworkHealthQuery,
    type NightGapHealthQuery,
    type ObserverReceptionHealthQuery,
    type PropagationHealthQuery,
    type RepeaterActivityHealthQuery,
    type ResolutionDeclineHealthQuery,
    type RouteChangeHealthQuery,
    type RoutingLoopHealthQuery,
} from "../../generated/graphql";
import { nextPage, packetGraphQL, sortableInstant } from "../../receptions/packet-data";

export type ReportFinding = NetworkHealthQuery["observerReportFindings"]["edges"][number]["node"];
export type ReceptionFinding =
    ObserverReceptionHealthQuery["observerReceptionFindings"]["edges"][number]["node"];
export type RepeaterFinding =
    RepeaterActivityHealthQuery["repeaterActivityFindings"]["edges"][number]["node"];
export type DeclineFinding =
    ForwardingDeclineHealthQuery["forwardingDeclineFindings"]["edges"][number]["node"];
export type LinkFinding = LinkDeclineHealthQuery["linkDeclineFindings"]["edges"][number]["node"];
export type DistantFinding = DistantLinkHealthQuery["distantLinkFindings"]["edges"][number]["node"];
export type NightFinding = NightGapHealthQuery["nightGapFindings"]["edges"][number]["node"];
export type PropagationFinding =
    PropagationHealthQuery["propagationFindings"]["edges"][number]["node"];
export type LoopFinding = RoutingLoopHealthQuery["routingLoopFindings"]["edges"][number]["node"];
export type ResolutionFinding =
    ResolutionDeclineHealthQuery["resolutionDeclineFindings"]["edges"][number]["node"];
export type RouteFinding = RouteChangeHealthQuery["routeChangeFindings"]["edges"][number]["node"];
export type Finding =
    | ReportFinding
    | ReceptionFinding
    | RepeaterFinding
    | DeclineFinding
    | LinkFinding
    | DistantFinding
    | NightFinding
    | PropagationFinding
    | LoopFinding
    | ResolutionFinding
    | RouteFinding;

function latestFindings(pages: { findings: Finding[] }[]) {
    const latest = new Map<string, Finding>();
    for (const { findings } of pages) {
        for (const finding of findings) {
            const previous = latest.get(finding.id);
            // A recovery can move a finding across the cursor. The same incident never reopens.
            if (previous?.recoveredAt && !finding.recoveredAt) continue;
            if (
                !previous ||
                (finding.recoveredAt && !previous.recoveredAt) ||
                sortableInstant(finding.checkedAt) > sortableInstant(previous.checkedAt)
            ) {
                latest.set(finding.id, finding);
            }
        }
    }
    return [...latest.values()];
}

type Check =
    | "observer reports"
    | "observer receptions"
    | "repeater activity"
    | "forwarding declines"
    | "link declines"
    | "distant links"
    | "overnight gaps"
    | "propagation events"
    | "routing loops"
    | "resolution declines"
    | "route changes";

async function loadFindings(check: Check, after: string | null, signal: AbortSignal) {
    const client = packetGraphQL();
    const options = { variables: { first: 25, after }, signal };
    switch (check) {
        case "observer reports":
            return (await client.request({ ...options, document: NetworkHealthDocument }))
                .observerReportFindings;
        case "observer receptions":
            return (await client.request({ ...options, document: ObserverReceptionHealthDocument }))
                .observerReceptionFindings;
        case "repeater activity":
            return (await client.request({ ...options, document: RepeaterActivityHealthDocument }))
                .repeaterActivityFindings;
        case "forwarding declines":
            return (await client.request({ ...options, document: ForwardingDeclineHealthDocument }))
                .forwardingDeclineFindings;
        case "link declines":
            return (await client.request({ ...options, document: LinkDeclineHealthDocument }))
                .linkDeclineFindings;
        case "distant links":
            return (await client.request({ ...options, document: DistantLinkHealthDocument }))
                .distantLinkFindings;
        case "overnight gaps":
            return (await client.request({ ...options, document: NightGapHealthDocument }))
                .nightGapFindings;
        case "propagation events":
            return (await client.request({ ...options, document: PropagationHealthDocument }))
                .propagationFindings;
        case "routing loops":
            return (await client.request({ ...options, document: RoutingLoopHealthDocument }))
                .routingLoopFindings;
        case "resolution declines":
            return (await client.request({ ...options, document: ResolutionDeclineHealthDocument }))
                .resolutionDeclineFindings;
        case "route changes":
            return (await client.request({ ...options, document: RouteChangeHealthDocument }))
                .routeChangeFindings;
    }
}

export function useFindings(check: Check) {
    const query = useInfiniteQuery({
        queryKey: ["network-health", check],
        initialPageParam: null as string | null,
        queryFn: async ({ signal, pageParam }) => {
            const result = await loadFindings(check, pageParam, signal);
            return {
                findings: result.edges.map(({ node }) => node),
                next: nextPage(result.pageInfo, pageParam),
            };
        },
        getNextPageParam: (page) => page.next,
        retry: false,
        gcTime: 0,
    });
    return { label: check, query, findings: latestFindings(query.data?.pages ?? []) };
}
