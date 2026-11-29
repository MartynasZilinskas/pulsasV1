'use client'

import { Button } from '@ui-sdk/react/button'
import { createFocusRecovery } from '@ui-sdk/core'
import { useLayoutEffect, useRef, useState } from 'react'
import { ChannelDirectoryItem } from '../../components/channels/channel-directory-item'
import { ChannelKindIcon } from '../../components/channels/channel-kind-icon'
import { ChannelMessageRow } from '../../components/channels/channel-message-row'
import { PacketTypeBadge, type PacketTypeCode } from '../../components/packets/packet-type-badge'
import { RouteBadge } from '../../components/packets/route-badge'
import { SectionError, StateRegion } from '../../components/ui/generic-states'
import { useChannels, useChannelMessages, useMessageReceptions, type ChannelSummary, type Message, type Packet, type Reception } from './channel-data'
import './page.css'

function uniqueItems<T extends { id: string }>(items: readonly T[]): T[] {
  return [...new Map(items.map(item => [item.id, item])).values()]
}

function ExactTime({ value }: { value: string | null }) {
  return value ? <time dateTime={value}>{new Intl.DateTimeFormat('en-GB', { dateStyle: 'medium', timeStyle: 'long', timeZone: 'UTC' }).format(Date.parse(value))}</time> : <>Unknown</>
}

function PacketFacts({ packet }: { packet: Packet }) {
  return <>
    <div className="channel-packet-heading"><h4><code>{packet.code}</code></h4><PacketTypeBadge code={packet.payloadType as PacketTypeCode} passive /><RouteBadge route={packet.route} /></div>
    <dl className="channel-evidence-facts">
      <div><dt>{packet.route === 'direct' || packet.route === 'transportDirect' ? 'Remaining route' : 'Flood history'}</dt><dd><code className="channel-packet-prefixes">{packet.path === null ? 'Unavailable' : packet.path.length ? packet.path.join(' → ') : 'Empty path'}</code></dd></div>
      <div><dt>Prefix width</dt><dd>{packet.prefixWidth} {packet.prefixWidth === 1 ? 'byte' : 'bytes'}</dd></div>
    </dl>
  </>
}

function ReceptionRow({ reception }: { reception: Reception }) {
  return <li className="channel-reception" data-reception-id={reception.id}>
    <dl className="channel-evidence-facts">
      <div><dt>Observer</dt><dd>{reception.observer ? <><span>{reception.observer.name ?? 'Unnamed observer'}</span><code className="channel-observer-key">{reception.observer.publicKey}</code></> : 'Unknown observer'}</dd></div>
      <div><dt>Arrived</dt><dd><ExactTime value={reception.arrivedAt} /></dd></div>
      <div><dt>Heard</dt><dd><ExactTime value={reception.heardAt} /></dd></div>
      <div><dt>Signal</dt><dd>RSSI {reception.rssi === null ? 'unknown' : `${reception.rssi} dBm`} · SNR {reception.snr === null ? 'unknown' : `${reception.snr} dB`}</dd></div>
      {reception.decodeError && <div><dt>Decode error</dt><dd>{reception.decodeError}</dd></div>}
    </dl>
  </li>
}

function MessageEvidence({ message, channelId, onClose, returnFocus }: { message: Message; channelId: string; onClose: () => void; returnFocus: () => HTMLElement | null }) {
  const root = useRef<HTMLElement>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  const query = useMessageReceptions(message.id, channelId)
  const receptions = uniqueItems(query.data?.pages.flatMap(page => page.items) ?? [])
  const groups = new Map<string, { packet: Packet | null; receptions: Reception[] }>()
  for (const reception of receptions) {
    const id = reception.packet?.id ?? 'unavailable'
    const group = groups.get(id) ?? { packet: reception.packet, receptions: [] }
    group.receptions.push(reception)
    groups.set(id, group)
  }
  const total = query.data?.pages[0]?.totalCount
  const [recovery] = useState(() => createFocusRecovery({ fallback: returnFocus }))
  useLayoutEffect(() => {
    if (root.current) return recovery.bind(root.current, { key: message.id, props: {} })
  }, [message.id, recovery])
  useLayoutEffect(() => {
    let active = true
    // Strict Mode rebinds recovery before its queued focus restoration completes.
    queueMicrotask(() => { if (active) heading.current?.focus({ preventScroll: true }) })
    return () => { active = false }
  }, [message.id])

  function moreReceptions() {
    if (query.hasNextPage && !query.isFetchingNextPage && !query.isError) void query.fetchNextPage()
  }

  return <section ref={root} id="channel-message-evidence" className="channels-evidence" aria-labelledby="channels-evidence-title">
    <header className="channels-pane-header"><h2 id="channels-evidence-title" ref={heading} tabIndex={-1}>Packet evidence</h2><Button className="channels-control" aria-label="Close packet evidence" onClick={onClose}>Close <span aria-hidden="true">×</span></Button></header>
    <div className="channels-scroll channel-evidence-scroll" tabIndex={0} aria-label="Packet evidence scroll area" onScroll={event => {
      const element = event.currentTarget
      if (element.scrollHeight - element.scrollTop - element.clientHeight < 120) moreReceptions()
    }}>
      <div className="channel-evidence-summary">
        <div className="channel-evidence-sender"><div><h3>{message.sender ?? 'Unknown sender'}</h3><p>{message.sender ? 'Claimed sender · not a verified node identity' : 'No sender name in the message'}</p></div></div>
        <p className="channel-evidence-text">{message.text}</p>
        <dl className="channel-evidence-facts"><div><dt>Sent</dt><dd><ExactTime value={message.sentAt} /></dd></div><div><dt>First arrived</dt><dd><ExactTime value={message.firstArrivedAt} /></dd></div><div><dt>Last arrived</dt><dd><ExactTime value={message.lastArrivedAt} /></dd></div></dl>
      </div>
      <div className="channel-evidence-packets">
        <h3>Loaded receptions</h3>
        <p className="channel-evidence-note">{total === undefined ? 'Observer evidence for this message.' : `${receptions.length} loaded of ${total} ${total === 1 ? 'reception' : 'receptions'}.`} Grouped by exact packet; not a count of all packet variants.</p>
        <StateRegion state={!query.data && query.isPending ? 'loading' : !query.data && query.isError ? 'error' : 'ready'} className="channels-reception-state" label="Reception evidence" error={<SectionError title="Receptions couldn’t load" description="The message remains available. Try loading its evidence again." onRetry={() => { void query.refetch() }} retryLabel="Retry receptions" />}>
          {receptions.length ? [...groups].map(([id, group]) => <article key={id} className="channel-packet" aria-label={group.packet ? `Exact packet ${group.packet.code}` : 'Packet unavailable'}>
            {group.packet ? <PacketFacts packet={group.packet} /> : <h4>Packet unavailable</h4>}
            <ul className="channel-receptions" aria-label="Observer receptions">{group.receptions.map(reception => <ReceptionRow reception={reception} key={reception.id} />)}</ul>
          </article>) : <p className="channels-empty">No reception evidence available</p>}
        </StateRegion>
        {query.data && query.isError ? <SectionError title="More evidence couldn’t load" description="Loaded receptions are still shown." onRetry={() => { void (query.hasNextPage ? query.fetchNextPage() : query.refetch()) }} retryLabel="Retry receptions" /> : query.data && <Button className="channels-control channels-more" onClick={() => query.fetchNextPage()} disabled={query.isFetchingNextPage || !query.hasNextPage} focusableWhenDisabled>More receptions</Button>}
        <p className="channels-page-status" role="status">{query.isFetchingNextPage ? 'Loading more receptions…' : query.data && !query.hasNextPage ? 'All receptions loaded' : ''}</p>
        <p className="channel-evidence-note">Path prefixes are not verified node identities. Arrival and observer hearing times are separate clocks.</p>
      </div>
    </div>
  </section>
}

type ReadingAnchor = { id: string; offset: number }

function ChannelThread({ channel, channelId, query, evidence, onInspect, onBack }: {
  channel: ChannelSummary | null | undefined
  channelId: string | null
  query: ReturnType<typeof useChannelMessages>
  evidence: Message | null
  onInspect: (message: Message, trigger: HTMLElement) => void
  onBack: () => void
}) {
  const [atBottom, setAtBottom] = useState(true)
  const scroll = useRef<HTMLDivElement>(null)
  const title = useRef<HTMLHeadingElement>(null)
  const anchor = useRef<ReadingAnchor | null>(null)
  const following = useRef(true)
  const initialized = useRef(false)
  const historyReady = useRef(false)
  const previousScrollTop = useRef(0)
  const historyIntent = useRef(false)
  const lastRequestedCursor = useRef<string | null>(null)
  const touchY = useRef<number | null>(null)
  const messages = uniqueItems(query.data?.pages.flatMap(page => page.items) ?? []).reverse()
  const hasOlder = Boolean(query.hasNextPage)
  const cursor = query.data?.pages.at(-1)?.nextCursor ?? null

  function requestOlder(retry = false) {
    const element = scroll.current
    if ((!historyIntent.current && !retry) || !historyReady.current || !initialized.current || !element?.clientHeight || evidence || !hasOlder || query.isFetchingNextPage || (!retry && (query.isError || element.scrollTop > 120 || lastRequestedCursor.current === cursor))) return
    historyIntent.current = false
    lastRequestedCursor.current = cursor
    rememberPosition()
    following.current = false
    void query.fetchNextPage()
    return true
  }

  function rememberPosition() {
    const element = scroll.current
    if (!element?.clientHeight) return
    const top = element.getBoundingClientRect().top
    const first = [...element.querySelectorAll<HTMLElement>('[data-message-id]')].find(row => row.getBoundingClientRect().bottom > top)
    anchor.current = first ? { id: first.dataset.messageId!, offset: first.getBoundingClientRect().top - top } : null
  }

  function reconcilePosition() {
    const element = scroll.current
    if (!element?.clientHeight || !messages.length) return
    if (!initialized.current || following.current) {
      element.scrollTop = element.scrollHeight
      initialized.current = true
    } else if (anchor.current) {
      const saved = anchor.current
      const row = [...element.querySelectorAll<HTMLElement>('[data-message-id]')].find(item => item.dataset.messageId === saved.id)
      if (row) element.scrollTop += row.getBoundingClientRect().top - element.getBoundingClientRect().top - saved.offset
    }
    setAtBottom(element.scrollHeight - element.scrollTop - element.clientHeight < 24)
    previousScrollTop.current = element.scrollTop
    historyIntent.current = false
    rememberPosition()
  }

  const reconcile = useRef(reconcilePosition)
  reconcile.current = reconcilePosition
  useLayoutEffect(() => {
    if (channelId) title.current?.focus({ preventScroll: true })
    const element = scroll.current
    if (!element) return
    const observer = new ResizeObserver(() => reconcile.current())
    observer.observe(element)
    // Router scroll restoration runs after mount; a new channel still starts at latest.
    const frame = requestAnimationFrame(() => {
      following.current = true
      reconcile.current()
      historyReady.current = true
    })
    return () => { historyReady.current = false; observer.disconnect(); cancelAnimationFrame(frame) }
  }, [])

  useLayoutEffect(() => { reconcilePosition() }, [messages.length, evidence?.id, query.isPending, query.isFetchingNextPage, query.isError])

  return <section className="channels-thread" aria-labelledby="channels-thread-title">
    <header className="channels-pane-header">
      {channelId && <Button className="channels-control channels-mobile-back" aria-label="Back to channels" onClick={onBack}><span aria-hidden="true">←</span> Channels</Button>}
      {channel && <ChannelKindIcon kind={channel.kind} />}
      <h2 id="channels-thread-title" ref={title} tabIndex={-1}>{channel?.name ?? (channelId ? query.isPending ? 'Loading channel…' : 'Unavailable channel' : 'Messages')}</h2>
      {channel && <span className="channels-readonly">Read only</span>}
    </header>
    <StateRegion className="channels-pane-state" state={channelId && !query.data && query.isPending ? 'loading' : channelId && !query.data && query.isError ? 'error' : 'ready'} label="Channel messages" error={<SectionError title="Messages couldn’t load" description="Try again or choose another channel." onRetry={() => { void query.refetch() }} retryLabel="Retry messages" />}>
      <div ref={scroll} className="channels-scroll channels-message-scroll" tabIndex={0} aria-label="Message timeline" onScroll={() => {
        const element = scroll.current!
        const upward = element.scrollTop < previousScrollTop.current
        following.current = element.scrollHeight - element.scrollTop - element.clientHeight < 24
        setAtBottom(following.current)
        rememberPosition()
        previousScrollTop.current = element.scrollTop
        if (upward) { historyIntent.current = true; requestOlder() }
      }} onWheel={event => {
        historyIntent.current = event.deltaY < 0
        if (historyIntent.current) requestOlder()
      }} onTouchStart={event => { touchY.current = event.touches[0]?.clientY ?? null }} onTouchMove={event => {
        const y = event.touches[0]?.clientY
        if (y !== undefined && touchY.current !== null) historyIntent.current = y > touchY.current
        touchY.current = y ?? null
        if (historyIntent.current) requestOlder()
      }} onKeyDown={event => {
        if (['ArrowUp', 'PageUp', 'Home'].includes(event.key)) {
          historyIntent.current = true
          if (requestOlder()) event.preventDefault()
        }
      }}>
        <div className={`channels-message-content${messages.length ? '' : ' channels-message-content-empty'}`}>
          {!channelId ? <p className="channels-empty">Select a channel</p> : !query.isPending && !query.isError && !channel ? <SectionError title="Channel unavailable" description="Choose another channel from the directory." onRetry={onBack} retryLabel="Back to channels" /> : !messages.length ? <p className="channels-empty">No messages in this channel</p> : <>
            <div className="channels-history">{query.isError ? <><span role="alert">History couldn’t load. Loaded messages remain available.</span><Button className="channels-control" onClick={() => { if (hasOlder) requestOlder(true); else void query.refetch() }}>Retry history</Button></> : <span role="status">{query.isFetchingNextPage ? 'Loading older messages…' : hasOlder ? 'Scroll up for older messages' : 'Beginning of history'}</span>}</div>
            <ol className="channels-messages" aria-label={`${channel?.name ?? 'Channel'} messages`}>{messages.map(message => <li key={message.id} data-message-id={message.id}><ChannelMessageRow sender={message.sender} text={message.text} arrival={message.firstArrivedAt} selected={evidence?.id === message.id} evidenceId="channel-message-evidence" onSelect={trigger => {
              rememberPosition()
              following.current = false
              onInspect(message, trigger)
            }} /></li>)}</ol>
          </>}
        </div>
      </div>
    </StateRegion>
    {!atBottom && messages.length > 0 && <div className="channels-latest"><Button className="channels-control" aria-label="Latest messages" onClick={() => { following.current = true; scroll.current!.scrollTop = scroll.current!.scrollHeight; setAtBottom(true); scroll.current?.focus({ preventScroll: true }); rememberPosition() }}>↓ Latest</Button></div>}
  </section>
}

export default function ChannelsPage({ channelId, onSelectChannel }: { channelId: string | null; onSelectChannel: (id: string | null) => void }) {
  const directory = useChannels()
  const channels = uniqueItems(directory.data?.pages.flatMap(page => page.items) ?? [])
  const messages = useChannelMessages(channelId)
  const channel = messages.data?.pages[0]?.channel
  const [selection, setSelection] = useState<{ channel: string; message: Message } | null>(null)
  const evidence = selection?.channel === channelId ? selection.message : null
  const evidenceTrigger = useRef<HTMLElement | null>(null)
  const channelTriggers = useRef(new Map<string, HTMLButtonElement>())
  const previousChannel = useRef(channelId)

  useLayoutEffect(() => {
    const prior = previousChannel.current
    previousChannel.current = channelId
    if (prior !== channelId) {
      setSelection(null)
      if (!channelId && prior) channelTriggers.current.get(prior)?.focus({ preventScroll: true })
    }
  }, [channelId])

  function moreChannels() {
    if (directory.hasNextPage && !directory.isFetchingNextPage && !directory.isError) void directory.fetchNextPage()
  }

  return <div className="channels-workspace" data-selected={Boolean(channelId)} data-evidence={Boolean(evidence)} role="region" aria-label="Channels workspace" onKeyDown={event => {
    if (event.key !== 'Escape' || event.defaultPrevented) return
    if (evidence) { event.stopPropagation(); setSelection(null) }
    else if (channelId && window.matchMedia('(max-width: 47.999rem)').matches) { event.stopPropagation(); onSelectChannel(null) }
  }}>
    <section className="channels-directory" aria-labelledby="channels-directory-title">
      <header className="channels-pane-header"><h1 id="channels-directory-title">Channels</h1><span className="channels-readonly">Public</span></header>
      <StateRegion className="channels-pane-state" state={!directory.data && directory.isPending ? 'loading' : !directory.data && directory.isError ? 'error' : 'ready'} label="Public channels" error={<SectionError title="Channels couldn’t load" description="Try loading the public channel directory again." onRetry={() => { void directory.refetch() }} retryLabel="Retry channels" />}>
        <nav className="channels-scroll" aria-label="Channel directory" onScroll={event => {
          const element = event.currentTarget
          if (element.scrollHeight - element.scrollTop - element.clientHeight < 120) moreChannels()
        }}>
          <ul className="channels-directory-list">{channels.map(item => <li key={item.id}><ChannelDirectoryItem name={item.name} kind={item.kind} selected={channelId === item.id} latestArrival={item.latestArrival} ref={element => { if (element) channelTriggers.current.set(item.id, element); else channelTriggers.current.delete(item.id) }} onSelect={() => onSelectChannel(item.id)} /></li>)}</ul>
          {!channels.length && <p className="channels-empty">No public channels available</p>}
          {directory.data && directory.isError ? <SectionError title="Directory couldn’t update" description="Loaded channels remain available." onRetry={() => { void (directory.hasNextPage ? directory.fetchNextPage() : directory.refetch()) }} retryLabel="Retry channels" /> : directory.data && channels.length > 0 && <Button className="channels-control channels-more" disabled={directory.isFetchingNextPage || !directory.hasNextPage} focusableWhenDisabled onClick={() => directory.fetchNextPage()}>More channels</Button>}
          <p className="channels-page-status" role="status">{directory.isFetchingNextPage ? 'Loading more channels…' : ''}</p>
        </nav>
      </StateRegion>
    </section>
    <ChannelThread key={channelId ?? 'none'} channel={channel} channelId={channelId} query={messages} evidence={evidence} onInspect={(message, trigger) => { evidenceTrigger.current = trigger; setSelection({ channel: channelId!, message }) }} onBack={() => onSelectChannel(null)} />
    {evidence && <MessageEvidence key={evidence.id} message={evidence} channelId={channelId!} onClose={() => setSelection(null)} returnFocus={() => evidenceTrigger.current} />}
  </div>
}
