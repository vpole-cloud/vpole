// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useVisibleRefresh } from './useVisibleRefresh'

beforeEach(() => {
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true)
  vi.useFakeTimers()
})
afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

function Probe({ active = true, refresh }: { active?: boolean; refresh: () => void }) {
  // A new function at each render, as most pages pass it.
  useVisibleRefresh(active, async () => refresh(), 1000)
  return null
}

it('refreshes on time although the page renders more often, with the function of the last render', async () => {
  const root = createRoot(document.createElement('div'))
  const calls: number[] = []
  for (let render = 0; render < 5; render++) {
    await act(async () => root.render(<Probe refresh={() => calls.push(render)} />))
    await act(async () => vi.advanceTimersByTime(400))
  }
  // After 1,000 and 2,000 ms: in the time of the third render and at the end of the fifth.
  expect(calls).toEqual([2, 4])

  await act(async () => root.render(<Probe active={false} refresh={() => calls.push(5)} />))
  await act(async () => vi.advanceTimersByTime(5000))
  expect(calls).toEqual([2, 4])
  await act(async () => root.unmount())
})
