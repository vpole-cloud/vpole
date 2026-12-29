// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useEffectEvent, type RefObject } from 'react'

/** The nearest element around the dialog that has a box, because only a box has a size to observe. */
function boxAround(dialog: HTMLElement) {
  let box = dialog.parentElement!
  while (box.parentElement && getComputedStyle(box).display === 'contents') box = box.parentElement
  return box
}

/**
 * Opens a modal dialog while its component is shown, and then returns the focus to where it was.
 *
 * A section that keeps its draft is only hidden when another one is shown, and an open dialog inside it would block the
 * whole page. So the dialog closes together with its section, and opens again with it when its component still exists.
 * This needs an element around the dialog that takes some space on the page: one of the size 0 × 0 keeps its size when it
 * is hidden, so nothing reports it and the page stays blocked.
 */
export function useModalDialog(
  dialog: RefObject<HTMLDialogElement | null>,
  /** Runs once each time the dialog closes with its section. The owner decides whether its question ends too. */
  onHidden: () => void,
  /** Gets the focus instead of the first control. */
  initialFocus?: RefObject<HTMLElement | null>,
) {
  const hidden = useEffectEvent(onHidden)
  useEffect(() => {
    const element = dialog.current!
    const previousFocus = document.activeElement as HTMLElement | null
    const box = boxAround(element)
    const open = () => {
      element.showModal()
      initialFocus?.current?.focus()
    }
    const observer =
      typeof ResizeObserver === 'undefined'
        ? null
        : new ResizeObserver(() => {
            const shown = box.checkVisibility()
            if (shown === element.open) return
            if (shown) {
              open()
              return
            }
            element.close()
            // The browser takes the focus from a hidden control only later, so it can still be inside.
            const focused = document.activeElement
            if (focused === document.body || box.contains(focused))
              document.getElementById('app-content')?.focus({ preventScroll: true })
            hidden()
          })
    observer?.observe(box)
    if (observer && !box.checkVisibility()) hidden()
    else open()
    return () => {
      observer?.disconnect()
      // Closed with its section, it has no focus to return, and the reader works somewhere else.
      if (!element.open) return
      element.close()
      previousFocus?.focus()
    }
  }, [dialog, initialFocus])
}
