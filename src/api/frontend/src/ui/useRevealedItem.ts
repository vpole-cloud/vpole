// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useLayoutEffect, useRef } from 'react'

/**
 * Keeps one item of a horizontally scrolling row in sight, also after a resize. `selector` finds the
 * item, and `layout` changes whenever the row or its current item does.
 */
export function useRevealedItem<Row extends HTMLElement>(selector: string, layout: string) {
  const row = useRef<Row>(null)
  useLayoutEffect(() => {
    const element = row.current
    if (!element) return
    const reveal = () => {
      const item = element.querySelector(selector)
      if (!item) return
      const rowBounds = element.getBoundingClientRect()
      const bounds = item.getBoundingClientRect()
      if (bounds.left < rowBounds.left) element.scrollLeft -= rowBounds.left - bounds.left
      else if (bounds.right > rowBounds.right) element.scrollLeft += bounds.right - rowBounds.right
    }
    reveal()
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(reveal)
    observer?.observe(element)
    window.addEventListener('resize', reveal)
    return () => {
      observer?.disconnect()
      window.removeEventListener('resize', reveal)
    }
  }, [selector, layout])
  return row
}
