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
  children,
}: {
  label: string
  startAtEnd?: boolean
  children: ReactNode
}) {
  const box = useRef<HTMLDivElement>(null)
  const following = useRef(startAtEnd)
  const [away, setAway] = useState(false)
  const toEnd = () => {
    if (box.current) box.current.scrollTop = box.current.scrollHeight
  }
  useLayoutEffect(() => {
    if (following.current) toEnd()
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
          following.current = scrollHeight - scrollTop - clientHeight < 16
          setAway(!following.current)
        }}
      >
        {children}
      </div>
      {away && (
        <div className="log__end">
          <Button
            onClick={() => {
              following.current = true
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
