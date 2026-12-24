import { useQuery } from "@tanstack/react-query";
import { useNavigate, useSearch } from "@tanstack/react-router";
import type { ComponentProps, ReactNode } from "react";
import { LoadingState, SectionError } from "../../components/ui/generic-states";
import { InspectorSearch, type InvestigationSearch } from "../../receptions/investigation-search";
import { groupRow, groupSelection } from "../../receptions/packet-groups";
import { useReceptionTime } from "../../receptions/use-reception-traffic";
import { PacketInspector } from "../packets/packet-inspector";
import { overviewOptions, useSubmission } from "../packets/use-group-evidence";
import { useMessageGroup, type Message } from "./channel-data";

// Keep both reads attached to the selection while the inspector moves between panel and drawer.
export function useChannelGroup(channelId: string | null, messageId?: string) {
    const lookup = useMessageGroup(channelId, messageId);
    const id = lookup.data ?? undefined;
    const detail = useQuery({
        ...overviewOptions(
            { id: id!, ...groupSelection({}), scope: "FULL", includeSummary: true },
            useSubmission(),
        ),
        enabled: !!id,
        refetchOnMount: "always",
        select: (data) => (data && data.id === id ? groupRow(data) : null),
    });
    return { id, row: detail.data ?? undefined, query: id ? detail : lookup };
}

export function ChannelInspector({
    channelId,
    message,
    group: { id: group, row, query },
    children,
    drawer,
    onTitleIdChange,
    onClose,
    focusHeading,
    browse,
}: {
    message: Message;
    channelId: string;
    group: ReturnType<typeof useChannelGroup>;
    children: ReactNode;
} & Pick<
    ComponentProps<typeof PacketInspector>,
    "drawer" | "onTitleIdChange" | "onClose" | "focusHeading" | "browse"
>) {
    const route = useSearch({ from: "/app/channels" });
    const navigate = useNavigate();
    const now = useReceptionTime();
    const search: InvestigationSearch = { group };
    if (group && route.channel === channelId && route.message === message.id) {
        search.path = route.path;
        search.reception = route.reception;
        search.inspect = route.inspect;
    }
    return (
        <InspectorSearch
            value={{
                search,
                updateSearch(update, { replace = false } = {}) {
                    const { path, reception, inspect } = update(search);
                    void navigate({
                        to: "/channels",
                        search: {
                            channel: channelId,
                            message: message.id,
                            path,
                            reception,
                            inspect,
                        },
                        replace,
                        resetScroll: false,
                    });
                },
            }}
        >
            <PacketInspector
                row={row}
                now={now}
                drawer={drawer}
                onTitleIdChange={onTitleIdChange}
                focusHeading={focusHeading}
                browse={browse}
                onClose={onClose}
                onViewGroupMap={() =>
                    void navigate({ to: "/map", search: { group, evidence: "all" } })
                }
                onViewMap={() =>
                    void navigate({
                        to: "/map",
                        search: { packetMode: "receptions", reception: search.reception },
                    })
                }
                messageContext={children}
                unresolvedDetails={
                    <div className="ks-reception-details-scroll" data-drawer-no-drag="">
                        {children}
                        {query.isPending ? (
                            <LoadingState label="Loading packet group" />
                        ) : (
                            <SectionError
                                title="Group unavailable"
                                description={
                                    query.isError
                                        ? "Couldn’t load the packet group."
                                        : "No packet group is available for this message."
                                }
                                onRetry={query.isError ? () => void query.refetch() : undefined}
                                retryLabel="Retry packet group"
                            />
                        )}
                    </div>
                }
            />
        </InspectorSearch>
    );
}
