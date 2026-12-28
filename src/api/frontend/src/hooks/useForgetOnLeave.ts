// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'

/**
 * Calls `forget` when the reader leaves the window or the tab, so that shown or typed credentials do not
 * stay on a screen that nobody looks at. Pass a stable function.
 */
export function useForgetOnLeave(forget: () => void) {
  useEffect(() => {
    const hidden = () => {
      if (document.visibilityState === 'hidden') forget()
    }
    window.addEventListener('blur', forget)
    document.addEventListener('visibilitychange', hidden)
    return () => {
      window.removeEventListener('blur', forget)
      document.removeEventListener('visibilitychange', hidden)
    }
  }, [forget])
}
