import { useLocation, useRouter } from "@tanstack/react-router";
import { useEffect, useEffectEvent, useState } from "react";
import { useInvestigationSearch } from "../../receptions/investigation-search";
import { groupSelection } from "../../receptions/packet-groups";
import { useReceptionDetail } from "./packet-overview";
import { useExactPath, usePathPages, useSelectedReception } from "./use-group-evidence";

export function usePathBrowse(path: string | undefined) {
    const { search, updateSearch } = useInvestigationSearch();
    const location = useLocation();
    const { history } = useRouter();
    const full = search.evidence === "all";
    const id = search.group;
    // The overview may pin an off-page selection at the end. Only server pages establish order.
    const page = usePathPages(id, full, path);
    const index = page.items.findIndex((item) => item.id === search.reception);
    const count = useExactPath(
        { id: id!, ...groupSelection(search), scope: full ? "FULL" : "MATCHING" },
        path,
        !!path && page.more && index >= 0,
    );
    const countKnown = count.isSuccess && !count.isFetching && count.data?.key === path;
    const total = page.more
        ? countKnown
            ? count.data?.receptionCount
            : undefined
        : page.items.length;
    const position =
        index >= 0 && total && (!page.more || total > page.items.length)
            ? `${index + 1} of ${total}`
            : undefined;
    const previous = page.items[index - 1]?.id;
    const next = index >= 0 ? page.items[index + 1]?.id : undefined;
    const [pending, setPending] = useState<{
        location: typeof location;
        path: string;
        step: { reception: string } | { cursor: string };
    }>();
    const step =
        pending?.location === location && pending.path === path && !page.refreshing
            ? pending.step
            : undefined;
    const waitingForPage =
        step &&
        "cursor" in step &&
        (page.loading || (!page.error && page.nextCursor === step.cursor));
    const target =
        step && "reception" in step
            ? step.reception
            : step && page.lastPageAfter === step.cursor
              ? next
              : undefined;
    const adjacent =
        !page.error && target && (target === previous || target === next) ? target : undefined;

    // Warm both URL-bound queries before committing. A partial preview would collapse the inspector.
    const member = useSelectedReception(adjacent ? id : undefined, full, adjacent);
    const verified =
        member.isSuccess &&
        !member.isStale &&
        member.fetchStatus === "idle" &&
        member.data?.id === adjacent &&
        member.data?.pathKey === path &&
        (full || member.data?.matchesSelection);
    const detail = useReceptionDetail(verified ? adjacent : undefined);
    const ready =
        verified &&
        detail.isSuccess &&
        !detail.isStale &&
        detail.fetchStatus === "idle" &&
        detail.data?.id === adjacent;
    const commit = useEffectEvent((reception: string) => {
        if (history.location.state.__TSR_key !== location.state.__TSR_key) return;
        updateSearch((current) => ({ ...current, path, reception }), { replace: true });
    });
    useEffect(() => {
        if (!pending || waitingForPage) return;
        if (adjacent) {
            if (!ready) return;
            commit(adjacent);
        }
        setPending(undefined);
    }, [pending, waitingForPage, adjacent, ready]);

    if (!path) return undefined;
    const advancePage = () => {
        if (!page.nextCursor) return;
        setPending({ location, path, step: { cursor: page.nextCursor } });
        page.loadMore();
    };
    if (page.error && !page.loading && !page.refreshing)
        return { position, retry: page.nextPageFailed && index >= 0 ? advancePage : page.retry };
    if (adjacent && !ready) {
        const query = verified ? detail : member;
        if (!query.isPending && query.fetchStatus === "idle")
            return { position, retry: () => void query.refetch() };
    }
    if (step) {
        const direction = "reception" in step && step.reception === previous ? "previous" : "next";
        return { position, loading: true, direction } as const;
    }
    if (page.loading || page.refreshing || pending) return { position, loading: true };
    if (index < 0) return page.more ? { loadMore: page.loadMore } : { retry: page.retry };
    const open = (reception: string) => setPending({ location, path, step: { reception } });
    return {
        previous: previous ? () => open(previous) : undefined,
        next: next ? () => open(next) : page.more ? advancePage : undefined,
        position,
    };
}
