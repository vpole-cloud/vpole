// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it, vi } from 'vitest'
import { useRevealedItem } from './useRevealedItem'

function Row() {
  const row = useRevealedItem<HTMLDivElement>('[aria-current]', 'domains')
  return (
    <div ref={row}>
      <a href="/overview">Overview</a>
      <a href="/domains" aria-current="page">
        Domains
      </a>
    </div>
  )
}

it('keeps the current section visible when the viewport narrows and removes resize work on close', async () => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  const container = document.createElement('div')
  document.body.append(container)
  const root = createRoot(container)
  let width = 500
  const bounds = vi
    .spyOn(HTMLElement.prototype, 'getBoundingClientRect')
    .mockImplementation(function (this: HTMLElement) {
      return {
        left: this.hasAttribute('aria-current') ? 210 : 0,
        right: this.hasAttribute('aria-current') ? 280 : width,
      } as DOMRect
    })
  try {
    await act(async () => root.render(<Row />))
    const list = container.querySelector<HTMLDivElement>('div')!
    expect(list.scrollLeft).toBe(0)
    width = 200
    await act(async () => window.dispatchEvent(new Event('resize')))
    expect(list.scrollLeft).toBe(80)
    await act(async () => root.unmount())
    bounds.mockClear()
    window.dispatchEvent(new Event('resize'))
    expect(bounds).not.toHaveBeenCalled()
  } finally {
    bounds.mockRestore()
    container.remove()
  }
})
