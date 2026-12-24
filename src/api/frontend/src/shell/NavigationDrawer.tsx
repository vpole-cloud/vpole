// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useRef, type ReactNode } from 'react'
import { Button } from '../ui/components'
import { CloseIcon } from '../ui/icons'

/** The navigation on a narrow screen, where the sidebar has no room. */
export function NavigationDrawer({
  onClose,
  children,
}: {
  onClose: () => void
  children: ReactNode
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  useEffect(() => {
    const element = dialog.current!
    const previousFocus = document.activeElement as HTMLElement | null
    element.showModal()
    // On a screen that becomes wide the sidebar returns, and the drawer would cover it.
    const wide = window.matchMedia?.('(min-width: 1001px)')
    wide?.addEventListener('change', onClose)
    return () => {
      wide?.removeEventListener('change', onClose)
      element.close()
      previousFocus?.focus()
    }
  }, [onClose])
  return (
    <dialog
      ref={dialog}
      className="navigation-drawer"
      aria-label="Navigation"
      onCancel={(event) => {
        event.preventDefault()
        onClose()
      }}
      onClick={(event) => {
        if (event.target === event.currentTarget) onClose()
      }}
    >
      <Button className="navigation-drawer__close" aria-label="Close navigation" onClick={onClose}>
        <CloseIcon />
      </Button>
      {children}
    </dialog>
  )
}
