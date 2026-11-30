'use client'

import { Button } from '@ui-sdk/react/button'
import type { Ref } from 'react'
import './channel-browser.css'

export function ChannelMessageRow({ sender, text, arrival, referenceTime, variants, observers, selected, onSelect, evidenceId, ref }: {
  sender: string | null
  text: string
  arrival: string
  referenceTime?: number
  variants?: number
  observers?: number
  selected: boolean
  evidenceId?: string
  onSelect: (trigger: HTMLElement) => void
  ref?: Ref<HTMLButtonElement>
}) {
  const arrivedAt = new Date(arrival)
  const minutes = Math.round((arrivedAt.getTime() - (referenceTime ?? Date.now())) / 60_000)
  const [amount, unit] = Math.abs(minutes) < 60 ? [minutes, 'minute'] as const : Math.abs(minutes) < 1440 ? [Math.round(minutes / 60), 'hour'] as const : [Math.round(minutes / 1440), 'day'] as const
  const hasCounts = variants !== undefined && observers !== undefined
  return <Button ref={ref} className="channel-message-row" aria-description={`First arrived ${arrivedAt.toISOString()}`} aria-expanded={evidenceId ? selected : undefined} aria-pressed={evidenceId ? undefined : selected} aria-controls={selected ? evidenceId : undefined} onClick={event => onSelect(event.currentTarget)}>
    <span className="channel-message-top">
      <span className="channel-message-sender"><span className="ks-visually-hidden">Inspect message from </span>{sender ?? 'Unknown sender'}</span>{' '}
      {hasCounts && <><span className="channel-message-counts">{variants} {variants === 1 ? 'variant' : 'variants'} · {observers} {observers === 1 ? 'observer' : 'observers'}</span>{' '}</>}
      <time className="channel-message-age" dateTime={arrival} title={`First arrived ${arrivedAt.toUTCString()}`}>{new Intl.RelativeTimeFormat('en', { numeric: 'auto', style: 'narrow' }).format(amount, unit)}</time>
    </span>{' '}
    <span className="channel-message-text">{text}</span>
  </Button>
}
