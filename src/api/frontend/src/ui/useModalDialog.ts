// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, type RefObject } from 'react'

/** Opens a modal dialog while its component is shown, and then returns the focus to where it was. */
export function useModalDialog(
  dialog: RefObject<HTMLDialogElement | null>,
  /** Gets the focus instead of the first control. */
  initialFocus?: RefObject<HTMLElement | null>,
) {
  useEffect(() => {
    const element = dialog.current!
    const previousFocus = document.activeElement as HTMLElement | null
    element.showModal()
    initialFocus?.current?.focus()
    return () => {
      element.close()
      previousFocus?.focus()
    }
  }, [dialog, initialFocus])
}
