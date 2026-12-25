// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useRef, type ReactNode } from 'react'
import { FieldScene, type Sun } from './FieldScene'
import { LogoMark } from './Logo'
import './entry.css'

/**
 * A page outside the console: one panel with a title, a text and the next step. The sun is up to come in,
 * low without a session or a tenant, and absent when sign-in is unavailable.
 */
export function EntryPage({
  title,
  sun,
  error = false,
  delayed = false,
  children,
}: {
  title: string
  sun: Sun
  error?: boolean
  /** Shows the page only after a moment, so a short wait does not flash a full-screen picture. */
  delayed?: boolean
  children?: ReactNode
}) {
  const titleId = useId()
  const panel = useRef<HTMLElement>(null)
  useEffect(() => {
    document.title = `${title} · vPole`
    // The control that led here is gone. Focus lets a screen reader read the page that replaced it, and the
    // key of the panel gives the focus back to the body when a page such as "Loading" gets another title.
    if (document.activeElement === document.body) panel.current?.focus({ preventScroll: true })
  }, [title])
  return (
    <div className={`entry${delayed ? ' entry--delayed' : ''}`}>
      <FieldScene sun={sun} />
      <div className="entry__brand">
        <LogoMark />
        vPole
      </div>
      <main
        key={title}
        ref={panel}
        className="entry__panel"
        aria-labelledby={titleId}
        tabIndex={-1}
      >
        <div className="entry__content" role={error ? 'alert' : undefined}>
          <h1 id={titleId}>{title}</h1>
          {children}
        </div>
      </main>
    </div>
  )
}
