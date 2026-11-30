import { Resizable, ResizableHandle, ResizablePanel } from '@ui-sdk/react/resizable'
import { useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react'

const gripWidth = 8
const splitLayoutStyle = { '--packets-grip-width': `${gripWidth}px` } as CSSProperties

function PacketResizeGrip() {
  return <svg className="packets-split-grip" viewBox="0 0 6 18" aria-hidden="true" focusable="false" fill="currentColor">
    <circle cx="1.35" cy="4" r="1.1" /><circle cx="4.65" cy="4" r="1.1" />
    <circle cx="1.35" cy="9" r="1.1" /><circle cx="4.65" cy="9" r="1.1" />
    <circle cx="1.35" cy="14" r="1.1" /><circle cx="4.65" cy="14" r="1.1" />
  </svg>
}

function clamp(width: number, min: number, max: number) {
  return Math.min(Math.max(width, min), max)
}

export function PacketSplitLayout({ filters, details, children }: {
  filters?: ReactNode
  details?: ReactNode
  children: ReactNode
}) {
  const group = useRef<HTMLDivElement>(null)
  const unit = useRef<HTMLSpanElement>(null)
  const [{ width, rem }, setGeometry] = useState({ width: 1024, rem: 16 })
  const [preferred, setPreferred] = useState<{ filters?: number; details?: number }>({})
  const [draft, setDraft] = useState<{ key: string; layout: number[] }>()

  useLayoutEffect(() => {
    const root = group.current
    const probe = unit.current
    if (!root || !probe) return
    const measure = () => {
      const width = root.getBoundingClientRect().width
      const rem = probe.getBoundingClientRect().width
      setGeometry(current => current.width === width && current.rem === rem ? current : { width, rem })
    }
    const observer = new ResizeObserver(measure)
    observer.observe(root)
    observer.observe(probe)
    measure()
    return () => observer.disconnect()
  }, [])

  const hasFilters = filters != null
  const hasDetails = details != null
  const canResize = hasFilters || hasDetails
  const available = Math.max(1, width - gripWidth * (Number(hasFilters) + Number(hasDetails)))
  const filterMin = hasFilters ? 14 * rem : 0
  const detailMin = hasDetails ? 13.5 * rem : 0
  const filterHeadroom = hasFilters ? 6 * rem : 0
  const detailHeadroom = hasDetails ? 9.5 * rem : 0
  // Reserve a 34rem table at standard text size; enlarged text can scroll inside the table.
  const defaultSideSpace = (Number(hasFilters) + Number(hasDetails)) * 14.5 * rem
  const centerMin = Math.max(0, Math.min(34 * Math.min(rem, 16), available - defaultSideSpace))
  const headroom = Math.max(0, Math.min(available - filterMin - detailMin - centerMin, filterHeadroom + detailHeadroom))
  // Split scarce room up front so a separator never has to move the opposite pane.
  const filterMax = filterMin + (hasFilters ? headroom * filterHeadroom / (filterHeadroom + detailHeadroom) : 0)
  const detailMax = detailMin + (hasDetails ? headroom * detailHeadroom / (filterHeadroom + detailHeadroom) : 0)
  const filterWidth = clamp(preferred.filters === undefined ? clamp(width * 0.2, 14.5 * rem, 15.5 * rem) : preferred.filters * rem, filterMin, filterMax)
  const detailWidth = clamp(preferred.details === undefined ? clamp(width * 0.19, 14.5 * rem, 17 * rem) : preferred.details * rem, detailMin, detailMax)
  const percent = (size: number) => size * 100 / available
  const layoutKey = `${width}/${rem}/${hasFilters}/${hasDetails}`
  const layout = draft?.key === layoutKey ? draft.layout : [percent(filterWidth), percent(available - filterWidth - detailWidth), percent(detailWidth)]

  // Disabled SDK parts still appear in the agent snapshot; bind them only when there is a handle.
  return <Resizable className="packets-split-layout" ref={group} layout={layout} style={splitLayoutStyle} disabled={!canResize}
    render={props => canResize ? <div {...props} /> : <div className="packets-split-layout packets-single-pane" ref={group}>{props.children}</div>}
    step={percent(16)} largeStep={percent(48)}
    onLayoutChange={(next, { reason }) => {
      if (reason !== 'resize') setDraft({ key: layoutKey, layout: next })
    }}
    onLayoutCommit={(next) => {
      const resizedFilters = next[0] * available / 100
      const resizedDetails = next[2] * available / 100
      setPreferred(current => ({
        filters: Math.abs(resizedFilters - filterWidth) > 0.5 ? resizedFilters / rem : current.filters,
        details: Math.abs(resizedDetails - detailWidth) > 0.5 ? resizedDetails / rem : current.details,
      }))
      setDraft(undefined)
    }}>
    <span className="packets-split-unit" ref={unit} aria-hidden="true" />
    {canResize && <ResizablePanel className="packets-split-pane" minSize={percent(filterMin)} maxSize={percent(filterMax)} hidden={!hasFilters}>{filters}</ResizablePanel>}
    {hasFilters && <ResizableHandle className="packets-split-handle" data-packets-resize="filters" aria-label="Resize packet filters"><PacketResizeGrip /></ResizableHandle>}
    <ResizablePanel className="packets-split-pane" minSize={percent(centerMin)}
      render={props => canResize ? <div {...props} /> : <div className="packets-split-pane">{props.children}</div>}>{children}</ResizablePanel>
    {hasDetails && <ResizableHandle className="packets-split-handle" data-packets-resize="details" aria-label="Resize reception details"><PacketResizeGrip /></ResizableHandle>}
    {canResize && <ResizablePanel className="packets-split-pane" minSize={percent(detailMin)} maxSize={percent(detailMax)} hidden={!hasDetails}>{details}</ResizablePanel>}
  </Resizable>
}
