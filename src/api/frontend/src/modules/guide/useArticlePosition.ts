// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect } from 'react'

/**
 * Shows the section that the address names, also when the article arrives later than the address. After Back
 * or Forward the browser then returns to the place that was left.
 */
export function useArticlePosition() {
  useEffect(() => {
    const heading = document.getElementById(window.location.hash.slice(1))
    if (!heading) return
    heading.scrollIntoView()
    heading.focus({ preventScroll: true })
  }, [])
}
