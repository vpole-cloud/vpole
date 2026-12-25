// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'

/** A panel that shows its content only on demand. The caller holds the state, so it can open it too. */
export function Disclosure({
  title,
  open,
  onToggle,
  children,
}: {
  title: string
  open: boolean
  onToggle: (open: boolean) => void
  children: ReactNode
}) {
  return (
    <details className="panel disclosure" open={open}>
      <summary
        onClick={(event) => {
          // React alone changes `open`: the browser would do it a second time.
          event.preventDefault()
          onToggle(!open)
        }}
      >
        <h2 className="panel__title">{title}</h2>
      </summary>
      {open && children}
    </details>
  )
}
