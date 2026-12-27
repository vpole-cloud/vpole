// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'

/** A panel that shows its content only on demand. The caller holds the state, so it can open it too. */
export function Disclosure({
  title,
  closed,
  open,
  onToggle,
  children,
}: {
  title: string
  /** What stands under the title while the panel is closed, such as the values inside. */
  closed?: ReactNode
  open: boolean
  onToggle: (open: boolean) => void
  children: ReactNode
}) {
  const id = useId()
  const told = !open && closed
  return (
    <details className="panel disclosure" open={open}>
      <summary
        aria-labelledby={id}
        aria-describedby={told ? `${id}-closed` : undefined}
        onClick={(event) => {
          // React alone changes `open`: the browser would do it a second time.
          event.preventDefault()
          onToggle(!open)
        }}
      >
        <h2 id={id} className="panel__title">
          {title}
        </h2>
        {told && (
          <span id={`${id}-closed`} className="field__hint disclosure__closed">
            {closed}
          </span>
        )}
      </summary>
      {open && children}
    </details>
  )
}
