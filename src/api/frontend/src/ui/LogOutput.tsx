// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { Button } from './components'
import './log.css'

const fromEnd = ({ scrollHeight, scrollTop, clientHeight }: HTMLElement) =>
  scrollHeight - scrollTop - clientHeight

/**
 * Output that grows at its end. New lines move the view only while the reader is at the end; who scrolled
 * up to read stays there. A log that is read from its beginning starts at the top instead.
 */
export function LogOutput({
  label,
  startAtEnd = true,
  growing = true,
  onFollow,
  children,
}: {
  label: string
  startAtEnd?: boolean
  /** False while the reader asks for each next part, which then has to appear below what they see. */
  growing?: boolean
  /** Whether the view moves with new lines now, so nobody reads the old ones. */
  onFollow?: (following: boolean) => void
  children: ReactNode
}) {
  const box = useRef<HTMLDivElement>(null)
  const atEnd = useRef(startAtEnd)
  const place = useRef(0)
  const [away, setAway] = useState(false)
  const toEnd = () => {
    // Setting the place moves the target of a scroll that the reader has just started, so it needs a reason.
    if (box.current && fromEnd(box.current) >= 1) box.current.scrollTop = box.current.scrollHeight
  }
  /** After a draw or another size: goes back to the end, and remembers a place that the reader did not choose. */
  const settle = () => {
    if (growing && atEnd.current) toEnd()
    if (box.current) place.current = box.current.scrollTop
  }
  const settled = useRef(settle)
  useLayoutEffect(() => {
    settled.current = settle
    // The page can draw before it hears of a scroll. Shorter output moves the view up too, but only to its end:
    // the browser does not hold a line in place while the view follows, see log.css. That end can be almost
    // 2 px away, because the browser rounds the heights of a zoomed page but not the place, so 3 px are a scroll.
    if (box.current && box.current.scrollTop < place.current && fromEnd(box.current) >= 3)
      atEnd.current = false
    settle()
    onFollow?.(growing && atEnd.current)
  })
  useEffect(() => {
    // The tests in jsdom have no layout and no observer.
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => settled.current())
    observer.observe(box.current!)
    return () => observer.disconnect()
  }, [])
  return (
    <div className="log">
      {/* A keyboard has to reach the box to scroll it. New lines are not read out: there can be many. */}
      <div
        ref={box}
        className={`log__output${growing && !away ? ' log__output--following' : ''}`}
        role="log"
        aria-live="off"
        aria-label={label}
        tabIndex={0}
        onScroll={({ currentTarget }) => {
          const moved = currentTarget.scrollTop - place.current
          const rest = fromEnd(currentTarget)
          place.current = currentTarget.scrollTop
          // The browser scrolls in small steps, so the first one up already leaves the end.
          if (rest < 1) atEnd.current = true
          else if (moved) atEnd.current = moved > 0 && rest < 16
          setAway(!atEnd.current)
          onFollow?.(growing && atEnd.current)
        }}
      >
        {children}
      </div>
      {away && (
        <div className="log__end">
          <Button
            onClick={() => {
              atEnd.current = true
              toEnd()
              // The page can draw before it hears of this scroll, and must not take the old place for the reader's.
              if (box.current) place.current = box.current.scrollTop
              setAway(false)
              box.current?.focus()
            }}
          >
            Go to the newest lines
          </Button>
        </div>
      )}
    </div>
  )
}
