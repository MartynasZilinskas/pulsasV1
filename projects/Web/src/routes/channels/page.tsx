"use client";

import { createFocusRecovery } from "@ui-sdk/core";
import { Button } from "@ui-sdk/react/button";
import {
    Drawer,
    DrawerBackdrop,
    DrawerClose,
    DrawerContent,
    DrawerTitle,
} from "@ui-sdk/react/drawer";
import {
    Fragment,
    useImperativeHandle,
    useLayoutEffect,
    useRef,
    useState,
    useSyncExternalStore,
    type KeyboardEvent,
    type ReactElement,
    type Ref,
} from "react";
import { ChannelDirectoryItem } from "../../components/channels/channel-directory-item";
import { ChannelKindIcon } from "../../components/channels/channel-kind-icon";
import {
    ChannelMessageRow,
    ChannelScopeBadge,
} from "../../components/channels/channel-message-row";
import { ObserverNodeFact } from "../../components/packets/observer-node-fact";
import { PacketTypeBadge, type PacketTypeCode } from "../../components/packets/packet-type-badge";
import { RouteBadge } from "../../components/packets/route-badge";
import { LoadingState, SectionError, StateRegion } from "../../components/ui/generic-states";
import { Panel, PanelHeader } from "../../components/ui/panel";
import {
    useChannels,
    useChannelMessages,
    useChannelTimeline,
    useLinkedMessage,
    useMessageReceptions,
    type ChannelSummary,
    type Message,
    type Packet,
    type Reception,
} from "./channel-data";
import { ChannelsSplitLayout } from "./channels-split-layout";
import "./page.css";

const inlineEvidenceQuery = "(min-width: 64rem)";
const phoneQuery = "(width < 48rem)";
const evidenceId = "channel-message-evidence";
const evidenceTitleId = "channels-evidence-title";
const drawerPhysics = { response: 0.07 };

function subscribeToLayout(notify: () => void) {
    const queries = [inlineEvidenceQuery, phoneQuery].map((query) => window.matchMedia(query));
    for (const query of queries) query.addEventListener("change", notify);
    return () => {
        for (const query of queries) query.removeEventListener("change", notify);
    };
}

function channelsLayout() {
    if (window.matchMedia(inlineEvidenceQuery).matches) return "inline";
    return window.matchMedia(phoneQuery).matches ? "phone" : "compact";
}

function uniqueItems<T extends { id: string }>(items: readonly T[]): T[] {
    return [...new Map(items.map((item) => [item.id, item])).values()];
}

function ExactTime({ value }: { value: string | null }) {
    return value ? (
        <time dateTime={value}>
            {new Intl.DateTimeFormat("en-GB", {
                dateStyle: "medium",
                timeStyle: "long",
                timeZone: "UTC",
            }).format(Date.parse(value))}
        </time>
    ) : (
        <>Unknown</>
    );
}

function PacketFacts({ packet }: { packet: Packet }) {
    return (
        <>
            <div className="channel-packet-heading">
                <h4>
                    <code>{packet.code}</code>
                </h4>
                <PacketTypeBadge code={packet.payloadType as PacketTypeCode} passive />
                <RouteBadge route={packet.route} />
                <ChannelScopeBadge name={packet.scopeName} code={packet.unresolvedScopeCode} />
            </div>
            <dl className="channel-evidence-facts">
                <div>
                    <dt>
                        {packet.route === "direct" || packet.route === "transportDirect"
                            ? "Remaining route"
                            : "Flood history"}
                    </dt>
                    <dd>
                        <code className="channel-packet-prefixes">
                            {packet.path === null
                                ? "Unavailable"
                                : packet.path.length
                                  ? packet.path.join(" → ")
                                  : "Empty path"}
                        </code>
                    </dd>
                </div>
                <div>
                    <dt>Prefix width</dt>
                    <dd>
                        {packet.prefixWidth} {packet.prefixWidth === 1 ? "byte" : "bytes"}
                    </dd>
                </div>
            </dl>
        </>
    );
}

function ReceptionRow({ reception }: { reception: Reception }) {
    return (
        <li className="channel-reception" data-reception-id={reception.id}>
            <dl className="channel-evidence-facts">
                <div>
                    <dt>Observer</dt>
                    <dd>
                        {reception.observer ? (
                            <>
                                <span>{reception.observer.name ?? "Unnamed observer"}</span>
                                <code className="channel-observer-key">
                                    {reception.observer.publicKey}
                                </code>
                            </>
                        ) : (
                            "Unknown observer"
                        )}
                    </dd>
                </div>
                {reception.observer && <ObserverNodeFact node={reception.observer.matchingNode} />}
                <div>
                    <dt>Arrived</dt>
                    <dd>
                        <ExactTime value={reception.arrivedAt} />
                    </dd>
                </div>
                <div>
                    <dt>Heard</dt>
                    <dd>
                        <ExactTime value={reception.heardAt} />
                    </dd>
                </div>
                <div>
                    <dt>Signal</dt>
                    <dd>
                        RSSI {reception.rssi === null ? "unknown" : `${reception.rssi} dBm`} · SNR{" "}
                        {reception.snr === null ? "unknown" : `${reception.snr} dB`}
                    </dd>
                </div>
                {reception.decodeError && (
                    <div>
                        <dt>Decode error</dt>
                        <dd>{reception.decodeError}</dd>
                    </div>
                )}
            </dl>
        </li>
    );
}

const closeEvidenceIcon = (
    <svg
        aria-hidden="true"
        focusable="false"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        strokeWidth="2"
        strokeLinecap="round"
    >
        <path d="m6 6 12 12M6 18 18 6" />
    </svg>
);

function EvidenceHeader({ title, close }: { title: ReactElement; close: ReactElement }) {
    return (
        <PanelHeader
            className="channels-pane-header channels-evidence-header"
            title={title}
            trailing={close}
        />
    );
}

function InlineEvidence({
    children,
    focusHeading,
    onClose,
}: {
    children: ReactElement;
    focusHeading: boolean;
    onClose: () => void;
}) {
    const heading = useRef<HTMLHeadingElement>(null);
    useLayoutEffect(() => {
        if (focusHeading) heading.current?.focus({ preventScroll: true });
    }, [focusHeading]);

    return (
        <Panel id={evidenceId} className="channels-evidence" aria-labelledby={evidenceTitleId}>
            <EvidenceHeader
                title={
                    <h2 id={evidenceTitleId} ref={heading} tabIndex={-1}>
                        Packet evidence
                    </h2>
                }
                close={
                    <Button
                        className="channels-control channels-evidence-close"
                        aria-label="Close packet evidence"
                        onClick={onClose}
                    >
                        {closeEvidenceIcon}
                    </Button>
                }
            />
            {children}
        </Panel>
    );
}

function MessageEvidence({
    message,
    query,
    outsideHistory,
}: {
    message: Message;
    query: ReturnType<typeof useMessageReceptions>;
    outsideHistory: boolean;
}) {
    const receptions = uniqueItems(query.data?.pages.flatMap((page) => page.items) ?? []);
    const groups = new Map<string, { packet: Packet | null; receptions: Reception[] }>();
    for (const reception of receptions) {
        const id = reception.packet?.id ?? "unavailable";
        const group = groups.get(id) ?? { packet: reception.packet, receptions: [] };
        group.receptions.push(reception);
        groups.set(id, group);
    }
    const total = query.data?.pages[0]?.totalCount;

    function moreReceptions() {
        if (query.hasNextPage && !query.isFetchingNextPage && !query.isError)
            void query.fetchNextPage();
    }

    return (
        <div
            className="channels-scroll channel-evidence-scroll"
            tabIndex={0}
            aria-label="Packet evidence scroll area"
            data-drawer-no-drag=""
            onScroll={(event) => {
                const element = event.currentTarget;
                if (element.scrollHeight - element.scrollTop - element.clientHeight < 120)
                    moreReceptions();
            }}
        >
            <div className="channel-evidence-summary">
                {outsideHistory && (
                    <p className="channel-evidence-note">
                        This message is outside the loaded history.
                    </p>
                )}
                <div className="channel-evidence-sender">
                    <div>
                        <h3>{message.sender ?? "Unknown sender"}</h3>
                        <p>
                            {message.sender
                                ? "Claimed sender · not a verified node identity"
                                : "No sender name in the message"}
                        </p>
                    </div>
                </div>
                <p className="channel-evidence-text">{message.text}</p>
                <dl className="channel-evidence-facts">
                    <div>
                        <dt>Sent</dt>
                        <dd>
                            <ExactTime value={message.sentAt} />
                        </dd>
                    </div>
                    <div>
                        <dt>First arrived</dt>
                        <dd>
                            <ExactTime value={message.firstArrivedAt} />
                        </dd>
                    </div>
                    <div>
                        <dt>Last arrived</dt>
                        <dd>
                            <ExactTime value={message.lastArrivedAt} />
                        </dd>
                    </div>
                </dl>
            </div>
            <div className="channel-evidence-packets">
                <h3>Loaded receptions</h3>
                <p className="channel-evidence-note">
                    {total === undefined
                        ? "Observer evidence for this message."
                        : `${receptions.length} loaded of ${total} ${total === 1 ? "reception" : "receptions"}.`}{" "}
                    Grouped by exact packet; not a count of all packet variants.
                </p>
                <StateRegion
                    state={
                        !query.data && query.isPending
                            ? "loading"
                            : !query.data && query.isError
                              ? "error"
                              : "ready"
                    }
                    className="channels-reception-state"
                    label="Reception evidence"
                    error={
                        <SectionError
                            title="Receptions couldn’t load"
                            description="The message remains available. Try loading its evidence again."
                            onRetry={() => {
                                void query.refetch();
                            }}
                            retryLabel="Retry receptions"
                        />
                    }
                >
                    {receptions.length ? (
                        [...groups].map(([id, group]) => (
                            <article
                                key={id}
                                className="channel-packet"
                                aria-label={
                                    group.packet
                                        ? `Exact packet ${group.packet.code}`
                                        : "Packet unavailable"
                                }
                            >
                                {group.packet ? (
                                    <PacketFacts packet={group.packet} />
                                ) : (
                                    <h4>Packet unavailable</h4>
                                )}
                                <ul className="channel-receptions" aria-label="Observer receptions">
                                    {group.receptions.map((reception) => (
                                        <ReceptionRow reception={reception} key={reception.id} />
                                    ))}
                                </ul>
                            </article>
                        ))
                    ) : (
                        <p className="channels-empty">No reception evidence available</p>
                    )}
                </StateRegion>
                {query.data && query.isError ? (
                    <SectionError
                        title="More evidence couldn’t load"
                        description="Loaded receptions are still shown."
                        onRetry={() => {
                            void (query.hasNextPage ? query.fetchNextPage() : query.refetch());
                        }}
                        retryLabel="Retry receptions"
                    />
                ) : (
                    query.data && (
                        <Button
                            className="channels-control channels-more"
                            onClick={() => query.fetchNextPage()}
                            disabled={query.isFetchingNextPage || !query.hasNextPage}
                            focusableWhenDisabled
                        >
                            More receptions
                        </Button>
                    )
                )}
                <p className="channels-page-status" role="status">
                    {query.isFetchingNextPage
                        ? "Loading more receptions…"
                        : query.data && !query.hasNextPage
                          ? "All receptions loaded"
                          : ""}
                </p>
                <p className="channel-evidence-note">
                    Path prefixes are not verified node identities. Arrival and observer hearing
                    times are separate clocks.
                </p>
            </div>
        </div>
    );
}

type ReadingAnchor = { id: string; offset: number };

type ChannelThreadHandle = { preloadOlder: () => boolean };

function ChannelThread({
    ref,
    channel,
    channelId,
    query,
    evidence,
    linkedMessageId,
    evidenceTrigger,
    opensDialog,
    previewScopeNames,
    recommendedScopes,
    onInspect,
    onBack,
}: {
    ref: Ref<ChannelThreadHandle>;
    channel: ChannelSummary | null | undefined;
    channelId: string | null;
    query: ReturnType<typeof useChannelMessages>;
    evidence: Message | null;
    linkedMessageId?: string;
    evidenceTrigger: { current: HTMLElement | null };
    opensDialog: boolean;
    previewScopeNames?: ReadonlyMap<string, string>;
    recommendedScopes?: readonly string[];
    onInspect: (message: Message, trigger: HTMLElement, focusHeading: boolean) => void;
    onBack: () => void;
}) {
    const [atBottom, setAtBottom] = useState(true);
    const scroll = useRef<HTMLDivElement>(null);
    const title = useRef<HTMLHeadingElement>(null);
    const linkedRow = useRef<HTMLButtonElement>(null);
    const scrolledTo = useRef<string | undefined>(undefined);
    const anchor = useRef<ReadingAnchor | null>(null);
    const following = useRef(true);
    const initialized = useRef(false);
    const historyReady = useRef(false);
    const previousScrollTop = useRef(0);
    const historyIntent = useRef(false);
    const lastRequestedCursor = useRef<string | null>(null);
    const touchY = useRef<number | null>(null);
    const messages = useChannelTimeline(channelId, query.data);
    const unavailable = channel === null;
    const hasMessages = !unavailable && messages.length > 0;
    const needsInitialHistory = Boolean(channelId && !hasMessages && !query.data);
    const hasOlder = Boolean(query.hasNextPage);
    const cursor = query.data?.pages.at(-1)?.nextCursor ?? null;
    const scopes = channel ? recommendedScopes : undefined;
    const hasScopes = Boolean(scopes?.length);

    function requestOlder(source: "scroll" | "keyboard" | "retry" = "scroll") {
        const element = scroll.current;
        if (
            (source === "scroll" && !historyIntent.current) ||
            !historyReady.current ||
            !initialized.current ||
            !element?.clientHeight ||
            (evidence && source === "scroll") ||
            !hasOlder ||
            query.isFetchingNextPage ||
            (source !== "retry" &&
                (query.isError ||
                    element.scrollTop > 120 ||
                    lastRequestedCursor.current === cursor))
        )
            return false;
        historyIntent.current = false;
        lastRequestedCursor.current = cursor;
        rememberPosition();
        following.current = false;
        void query.fetchNextPage();
        return true;
    }

    useImperativeHandle(ref, () => ({ preloadOlder: () => requestOlder("keyboard") }));

    function rememberPosition() {
        const element = scroll.current;
        if (!element?.clientHeight) return;
        const top = element.getBoundingClientRect().top;
        const first = [...element.querySelectorAll<HTMLElement>("[data-message-id]")].find(
            (row) => row.getBoundingClientRect().bottom > top,
        );
        anchor.current = first
            ? { id: first.dataset.messageId!, offset: first.getBoundingClientRect().top - top }
            : null;
    }

    function reconcilePosition() {
        const element = scroll.current;
        if (!element?.clientHeight || !hasMessages) return;
        if (historyReady.current && linkedRow.current && linkedMessageId !== scrolledTo.current) {
            scrolledTo.current = linkedMessageId;
            following.current = false;
            initialized.current = true;
            linkedRow.current.scrollIntoView({ block: "center" });
        } else if (!initialized.current || following.current) {
            element.scrollTop = element.scrollHeight;
            initialized.current = true;
        } else if (anchor.current) {
            const saved = anchor.current;
            const row = [...element.querySelectorAll<HTMLElement>("[data-message-id]")].find(
                (item) => item.dataset.messageId === saved.id,
            );
            if (row)
                element.scrollTop +=
                    row.getBoundingClientRect().top -
                    element.getBoundingClientRect().top -
                    saved.offset;
        }
        setAtBottom(element.scrollHeight - element.scrollTop - element.clientHeight < 24);
        previousScrollTop.current = element.scrollTop;
        historyIntent.current = false;
        rememberPosition();
    }

    const reconcile = useRef(reconcilePosition);
    reconcile.current = reconcilePosition;
    useLayoutEffect(() => {
        if (channelId) title.current?.focus({ preventScroll: true });
        const element = scroll.current;
        if (!element) return;
        const observer = new ResizeObserver(() => reconcile.current());
        observer.observe(element);
        // Router scroll restoration runs after mount; a new channel still starts at latest.
        const frame = requestAnimationFrame(() => {
            following.current = true;
            historyReady.current = true;
            reconcile.current();
        });
        return () => {
            historyReady.current = false;
            observer.disconnect();
            cancelAnimationFrame(frame);
        };
    }, []);

    useLayoutEffect(() => {
        if (linkedMessageId) evidenceTrigger.current = linkedRow.current ?? title.current;
        else scrolledTo.current = undefined;
        reconcilePosition();
    }, [
        messages,
        hasMessages,
        evidence?.id,
        linkedMessageId,
        query.isPending,
        query.isFetchingNextPage,
        query.isError,
    ]);

    return (
        <section className="channels-thread" aria-labelledby="channels-thread-title">
            <header className="channels-pane-header">
                {channelId && (
                    <Button
                        className="channels-control channels-mobile-back"
                        aria-label="Back to channels"
                        onClick={onBack}
                    >
                        <span aria-hidden="true">←</span>
                    </Button>
                )}
                {channel && <ChannelKindIcon kind={channel.kind} />}
                <div className="channels-thread-heading">
                    <h2
                        id="channels-thread-title"
                        ref={title}
                        tabIndex={-1}
                        aria-describedby={hasScopes ? "channels-recommended-scopes" : undefined}
                    >
                        {channel?.name ??
                            (unavailable
                                ? "Unavailable channel"
                                : channelId && !hasMessages && query.isPending
                                  ? "Loading channel…"
                                  : "Messages")}
                    </h2>
                    {hasScopes && (
                        <p className="channels-recommended-scopes" id="channels-recommended-scopes">
                            Recommended scopes:{" "}
                            {scopes?.map((scope, index) => (
                                <Fragment key={scope}>
                                    {index > 0 && ", "}
                                    <span className="channels-recommended-scope" data-tone="green">
                                        {scope}
                                    </span>
                                </Fragment>
                            ))}
                        </p>
                    )}
                </div>
                {channel && <span className="channels-readonly">Read only</span>}
            </header>
            <StateRegion
                className="channels-pane-state"
                state={
                    needsInitialHistory && query.isPending
                        ? "loading"
                        : needsInitialHistory && query.isError
                          ? "error"
                          : "ready"
                }
                label="Channel messages"
                error={
                    <SectionError
                        title="Messages couldn’t load"
                        description="Try again or choose another channel."
                        onRetry={() => {
                            void query.refetch();
                        }}
                        retryLabel="Retry messages"
                    />
                }
            >
                <div
                    ref={scroll}
                    className="channels-scroll channels-message-scroll"
                    tabIndex={0}
                    aria-label="Message timeline"
                    onScroll={() => {
                        const element = scroll.current!;
                        const upward = element.scrollTop < previousScrollTop.current;
                        following.current =
                            element.scrollHeight - element.scrollTop - element.clientHeight < 24;
                        setAtBottom(following.current);
                        rememberPosition();
                        previousScrollTop.current = element.scrollTop;
                        if (upward) {
                            historyIntent.current = true;
                            requestOlder();
                        }
                    }}
                    onWheel={(event) => {
                        historyIntent.current = event.deltaY < 0;
                        if (historyIntent.current) requestOlder();
                    }}
                    onTouchStart={(event) => {
                        touchY.current = event.touches[0]?.clientY ?? null;
                    }}
                    onTouchMove={(event) => {
                        const y = event.touches[0]?.clientY;
                        if (y !== undefined && touchY.current !== null)
                            historyIntent.current = y > touchY.current;
                        touchY.current = y ?? null;
                        if (historyIntent.current) requestOlder();
                    }}
                    onKeyDown={(event) => {
                        if (["ArrowUp", "PageUp", "Home"].includes(event.key)) {
                            historyIntent.current = true;
                            if (requestOlder()) event.preventDefault();
                        }
                    }}
                >
                    <div
                        className={`channels-message-content${hasMessages ? "" : " channels-message-content-empty"}`}
                    >
                        {!channelId ? (
                            <p className="channels-empty">Select a channel</p>
                        ) : unavailable ? (
                            <SectionError
                                title="Channel unavailable"
                                description="Choose another channel from the directory."
                                onRetry={onBack}
                                retryLabel="Back to channels"
                            />
                        ) : !hasMessages ? (
                            <p className="channels-empty">No messages in this channel</p>
                        ) : (
                            <>
                                <div className="channels-history">
                                    {query.isError ? (
                                        <>
                                            <span role="alert">
                                                History couldn’t load. Loaded messages remain
                                                available.
                                            </span>
                                            <Button
                                                className="channels-control"
                                                onClick={(event) => {
                                                    if (hasOlder) requestOlder("retry");
                                                    else {
                                                        if (event.currentTarget.matches(":focus"))
                                                            scroll.current?.focus({
                                                                preventScroll: true,
                                                            });
                                                        void query.refetch();
                                                    }
                                                }}
                                            >
                                                Retry history
                                            </Button>
                                        </>
                                    ) : (
                                        <span role="status">
                                            {query.isPending
                                                ? "Loading message history…"
                                                : query.isFetchingNextPage
                                                  ? "Loading older messages…"
                                                  : hasOlder
                                                    ? "Scroll up for older messages"
                                                    : "Beginning of history"}
                                        </span>
                                    )}
                                </div>
                                <ol
                                    className="channels-messages"
                                    aria-label={`${channel?.name ?? "Channel"} messages`}
                                >
                                    {messages.map((message) => (
                                        <li
                                            key={message.id}
                                            data-message-id={message.id}
                                            onFocus={(event) => {
                                                const trigger = event.target;
                                                if (
                                                    !opensDialog &&
                                                    evidence &&
                                                    evidence.id !== message.id &&
                                                    trigger.matches(
                                                        ".channel-message-row:focus-visible",
                                                    )
                                                ) {
                                                    rememberPosition();
                                                    following.current = false;
                                                    onInspect(message, trigger, false);
                                                }
                                            }}
                                        >
                                            <ChannelMessageRow
                                                ref={
                                                    message.id === linkedMessageId &&
                                                    evidence?.id === linkedMessageId
                                                        ? linkedRow
                                                        : undefined
                                                }
                                                sender={message.sender}
                                                text={message.text}
                                                arrival={message.firstArrivedAt}
                                                receptionCount={message.receptionCount}
                                                scopeName={
                                                    message.firstPacket.scopeName ??
                                                    previewScopeNames?.get(message.id)
                                                }
                                                unresolvedScopeCode={
                                                    message.firstPacket.unresolvedScopeCode ??
                                                    undefined
                                                }
                                                selected={evidence?.id === message.id}
                                                evidenceId={evidenceId}
                                                opensDialog={opensDialog}
                                                onSelect={(trigger) => {
                                                    rememberPosition();
                                                    following.current = false;
                                                    onInspect(message, trigger, true);
                                                }}
                                            />
                                        </li>
                                    ))}
                                </ol>
                            </>
                        )}
                    </div>
                </div>
            </StateRegion>
            {!atBottom && hasMessages && (
                <div className="channels-latest">
                    <Button
                        className="channels-control"
                        aria-label="Latest messages"
                        onClick={() => {
                            following.current = true;
                            scroll.current!.scrollTop = scroll.current!.scrollHeight;
                            setAtBottom(true);
                            scroll.current?.focus({ preventScroll: true });
                            rememberPosition();
                        }}
                    >
                        ↓ Latest
                    </Button>
                </div>
            )}
        </section>
    );
}

export default function ChannelsPage({
    channelId,
    linkedMessageId,
    onClearLinkedMessage,
    onSelectChannel,
    previewScopeNames,
    recommendedScopes,
}: {
    channelId: string | null;
    linkedMessageId?: string;
    onClearLinkedMessage?: () => void;
    onSelectChannel: (id: string | null) => void;
    previewScopeNames?: ReadonlyMap<string, string>;
    recommendedScopes?: readonly string[];
}) {
    const layout = useSyncExternalStore(subscribeToLayout, channelsLayout, () => "compact");
    const inline = layout === "inline";
    const directory = useChannels();
    const channels = uniqueItems(directory.data?.pages.flatMap((page) => page.items) ?? []);
    const messages = useChannelMessages(channelId);
    const channel = messages.data?.pages[0]?.channel;
    const linked = useLinkedMessage(channelId, linkedMessageId, messages.data);
    const [selection, setSelection] = useState<{
        channel: string;
        message: Message;
        focusHeading: boolean;
    } | null>(null);
    const evidence = linkedMessageId
        ? (linked.data ?? null)
        : selection?.channel === channelId
          ? selection.message
          : null;
    const receptions = useMessageReceptions(evidence?.id ?? null, channelId);
    const evidenceTrigger = useRef<HTMLElement | null>(null);
    const thread = useRef<ChannelThreadHandle>(null);
    const channelTriggers = useRef(new Map<string, HTMLButtonElement>());
    const previousChannel = useRef(channelId);
    const directoryNav = useRef<HTMLElement>(null);
    const paging = useRef<HTMLButtonElement>(null);
    const [pagingFocus] = useState(() =>
        createFocusRecovery<{ count: number }>({
            fallback: ({ props }) => {
                const nav = directoryNav.current;
                const items = nav?.querySelectorAll<HTMLButtonElement>("li button");
                return (
                    nav?.querySelector<HTMLButtonElement>(".ui-state-retry") ??
                    items?.[props.count] ??
                    items?.[props.count - 1]
                );
            },
        }),
    );
    const canPage = !directory.isError && channels.length > 0 && directory.hasNextPage;
    useLayoutEffect(() => {
        if (paging.current)
            return pagingFocus.bind(paging.current, {
                key: "more",
                props: { count: channels.length },
            });
    }, [canPage, channels.length, pagingFocus]);

    useLayoutEffect(() => {
        const prior = previousChannel.current;
        previousChannel.current = channelId;
        if (prior !== channelId || linkedMessageId) {
            setSelection(null);
            if (!channelId && prior)
                channelTriggers.current.get(prior)?.focus({ preventScroll: true });
        }
    }, [channelId, linkedMessageId]);

    function moreChannels() {
        if (directory.hasNextPage && !directory.isFetchingNextPage && !directory.isError)
            void directory.fetchNextPage();
    }

    function dismissEvidence() {
        setSelection(null);
        if (linkedMessageId) onClearLinkedMessage?.();
    }

    function closeInlineEvidence() {
        dismissEvidence();
        evidenceTrigger.current?.focus({ preventScroll: true });
    }

    function browseEvidence(event: KeyboardEvent<HTMLElement>) {
        if (
            !evidence ||
            event.defaultPrevented ||
            event.altKey ||
            event.ctrlKey ||
            event.metaKey ||
            event.shiftKey ||
            (event.key !== "ArrowUp" && event.key !== "ArrowDown") ||
            !(event.target instanceof HTMLElement)
        )
            return;

        const target = event.target;
        const inspector = target.closest<HTMLElement>(`#${evidenceId}`);
        if (!inspector && !target.matches(".channels-message-scroll, .channel-message-row")) return;

        const activeRow = evidenceTrigger.current?.closest("[data-message-id]");
        const adjacent =
            event.key === "ArrowUp"
                ? activeRow?.previousElementSibling
                : activeRow?.nextElementSibling;
        const button = adjacent?.querySelector<HTMLButtonElement>(".channel-message-row");
        if (!button) {
            if (event.key === "ArrowUp" && thread.current?.preloadOlder()) event.preventDefault();
            return;
        }

        event.preventDefault();
        if (!inline) inspector?.focus({ preventScroll: true });
        button.scrollIntoView({ block: "nearest" });
        if (event.key === "ArrowUp") thread.current?.preloadOlder();
        button.click();
    }

    const channelDirectory = (
        <section className="channels-directory" aria-labelledby="channels-directory-title">
            <header className="channels-pane-header">
                <h1 id="channels-directory-title">Channels</h1>
            </header>
            <StateRegion
                className="channels-pane-state"
                state={
                    !directory.data && directory.isPending
                        ? "loading"
                        : !directory.data && directory.isError
                          ? "error"
                          : "ready"
                }
                label="Public channels"
                error={
                    <SectionError
                        title="Channels couldn’t load"
                        description="Try loading the public channel directory again."
                        onRetry={() => {
                            void directory.refetch();
                        }}
                        retryLabel="Retry channels"
                    />
                }
            >
                <nav
                    ref={directoryNav}
                    className="channels-scroll"
                    aria-label="Channel directory"
                    onScroll={(event) => {
                        const element = event.currentTarget;
                        if (element.scrollHeight - element.scrollTop - element.clientHeight < 120)
                            moreChannels();
                    }}
                >
                    <ul className="channels-directory-list">
                        {channels.map((item) => (
                            <li key={item.id}>
                                <ChannelDirectoryItem
                                    name={item.name}
                                    kind={item.kind}
                                    selected={channelId === item.id}
                                    latestArrival={item.latestArrival}
                                    ref={(element) => {
                                        if (element) channelTriggers.current.set(item.id, element);
                                        else channelTriggers.current.delete(item.id);
                                    }}
                                    onSelect={() => onSelectChannel(item.id)}
                                />
                            </li>
                        ))}
                    </ul>
                    {!channels.length && (
                        <p className="channels-empty">No public channels available</p>
                    )}
                    {directory.data && directory.isError ? (
                        <SectionError
                            title="Directory couldn’t update"
                            description="Loaded channels remain available."
                            onRetry={() => {
                                void (directory.hasNextPage
                                    ? directory.fetchNextPage()
                                    : directory.refetch());
                            }}
                            retryLabel="Retry channels"
                        />
                    ) : canPage ? (
                        <Button
                            ref={paging}
                            className="channels-control channels-directory-more"
                            disabled={directory.isFetchingNextPage}
                            focusableWhenDisabled
                            onClick={moreChannels}
                        >
                            {directory.isFetchingNextPage
                                ? "Loading more channels…"
                                : "More channels"}
                        </Button>
                    ) : null}
                    {channels.length > 0 && !directory.isError && (
                        <p
                            className={canPage ? "ks-visually-hidden" : "channels-directory-end"}
                            role="status"
                        >
                            {directory.isFetchingNextPage
                                ? "Loading more channels…"
                                : !canPage
                                  ? "All channels shown."
                                  : ""}
                        </p>
                    )}
                </nav>
            </StateRegion>
        </section>
    );

    const evidenceBody = evidence ? (
        <MessageEvidence
            key={evidence.id}
            message={evidence}
            query={receptions}
            outsideHistory={Boolean(
                linkedMessageId &&
                !messages.data?.pages.some((page) =>
                    page.items.some((item) => item.id === linkedMessageId),
                ),
            )}
        />
    ) : linkedMessageId && channel ? (
        linked.isPending ? (
            <LoadingState label="Loading linked message…" />
        ) : linked.isError ? (
            <SectionError
                title="Linked message couldn’t load"
                description="Try again or close packet evidence to read the channel."
                onRetry={() => {
                    void linked.refetch();
                }}
                retryLabel="Retry linked message"
            />
        ) : (
            <SectionError
                title="Linked message unavailable"
                description="This message is not available in this channel."
            />
        )
    ) : null;
    const inspector = inline && evidenceBody && (
        <InlineEvidence
            key={linkedMessageId ?? evidence?.id}
            focusHeading={Boolean(linkedMessageId || selection?.focusHeading)}
            onClose={closeInlineEvidence}
        >
            {evidenceBody}
        </InlineEvidence>
    );

    return (
        <>
            <section
                className="channels-workspace"
                data-selected={Boolean(channelId)}
                aria-label="Channels workspace"
                onKeyDown={(event) => {
                    browseEvidence(event);
                    if (event.key !== "Escape" || event.defaultPrevented) return;
                    if (inline && evidenceBody) {
                        event.preventDefault();
                        event.stopPropagation();
                        closeInlineEvidence();
                    } else if (!evidenceBody && channelId && layout === "phone") {
                        event.stopPropagation();
                        onSelectChannel(null);
                    }
                }}
            >
                <ChannelsSplitLayout
                    phone={layout === "phone"}
                    directory={channelDirectory}
                    evidence={inspector || undefined}
                >
                    <ChannelThread
                        key={channelId ?? "none"}
                        ref={thread}
                        channel={channel}
                        channelId={channelId}
                        query={messages}
                        evidence={evidence}
                        linkedMessageId={linkedMessageId}
                        evidenceTrigger={evidenceTrigger}
                        opensDialog={!inline}
                        previewScopeNames={previewScopeNames}
                        recommendedScopes={recommendedScopes}
                        onInspect={(message, trigger, focusHeading) => {
                            if (linkedMessageId && linkedMessageId !== message.id)
                                onClearLinkedMessage?.();
                            evidenceTrigger.current = trigger;
                            setSelection({ channel: channelId!, message, focusHeading });
                        }}
                        onBack={() => onSelectChannel(null)}
                    />
                </ChannelsSplitLayout>
            </section>
            {!inline && (
                <Drawer
                    side="right"
                    modal
                    closeOnOutsidePress
                    physics={drawerPhysics}
                    open={Boolean(evidenceBody)}
                    onOpenChange={(open) => {
                        if (!open) dismissEvidence();
                    }}
                >
                    <DrawerBackdrop className="channels-evidence-backdrop" />
                    <DrawerContent
                        id={evidenceId}
                        className="channels-evidence channels-evidence-drawer"
                        render={<Panel />}
                        initialFocus="content"
                        finalFocus={() => evidenceTrigger.current}
                        onKeyDown={browseEvidence}
                    >
                        <EvidenceHeader
                            title={<DrawerTitle render={<h2 />}>Packet evidence</DrawerTitle>}
                            close={
                                <DrawerClose
                                    className="channels-control channels-evidence-close"
                                    aria-label="Close packet evidence"
                                    data-drawer-no-drag=""
                                >
                                    {closeEvidenceIcon}
                                </DrawerClose>
                            }
                        />
                        {evidenceBody}
                    </DrawerContent>
                </Drawer>
            )}
        </>
    );
}
