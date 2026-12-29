// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { afterEach, expect, it } from 'vitest'

Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })

let cleanedUp = false
afterEach(() => {
  cleanedUp = true
})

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

it.fails('fails inside act and leaves a render that throws', async () => {
  cleanedUp = false
  const Broken = () => {
    throw new Error('render')
  }
  await act(async () => {
    createRoot(document.createElement('div')).render(<Broken />)
    throw new Error('test')
  })
})

it('cleans up after a test that left a render that throws', () => {
  expect(cleanedUp, 'actToEnd threw, so the afterEach of the file did not run').toBe(true)
})
