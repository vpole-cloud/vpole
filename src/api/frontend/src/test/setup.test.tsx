// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it } from 'vitest'

Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })

it.fails(
  'passes its time limit inside act',
  () => act(() => new Promise<void>((resolve) => setTimeout(resolve, 200))),
  20,
)

it('renders after a test that passed its time limit', async () => {
  const container = document.createElement('div')
  const root = createRoot(container)
  await act(async () => root.render('shown'))
  expect(container.textContent, 'actToEnd did not wait for the act call of the last test').toBe(
    'shown',
  )
  await act(async () => root.unmount())
})
