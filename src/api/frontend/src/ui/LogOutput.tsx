// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { Button } from './components'
import './log.css'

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
  const [away, setAway] = useState(false)
  const toEnd = () => {
    if (box.current) box.current.scrollTop = box.current.scrollHeight
  }
  useLayoutEffect(() => {
    if (growing && atEnd.current) toEnd()
    onFollow?.(growing && atEnd.current)
  })
  return (
    <div className="log">
      {/* A keyboard has to reach the box to scroll it. New lines are not read out: there can be many. */}
      <div
        ref={box}
        className="log__output"
        role="log"
        aria-live="off"
        aria-label={label}
        tabIndex={0}
        onScroll={({ currentTarget: { scrollHeight, scrollTop, clientHeight } }) => {
          atEnd.current = scrollHeight - scrollTop - clientHeight < 16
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
