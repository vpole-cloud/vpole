// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect } from 'react'
import { createRoot } from 'react-dom/client'
import { beforeAll, expect, it, vi } from 'vitest'
import { useScopedMutation } from './useScopedMutation'

beforeAll(() => {
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true)
})

let mutation: ReturnType<typeof useScopedMutation>
function Probe() {
  const current = useScopedMutation('service')
  useLayoutEffect(() => {
    mutation = current
  })
  return null
}
const mount = async () => {
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<Probe />))
  return root
}

it('stays busy when the error is cleared during a request, because it takes no other one', async () => {
  const root = await mount()
  await act(async () => {
    await mutation.run(() => Promise.reject(new Error('refused'))).catch(() => {})
  })
  expect(mutation.error).toEqual(new Error('refused'))

  let answer = () => {}
  await act(async () => {
    void mutation.run(
      () => Promise.resolve(),
      () => new Promise<void>((resolve) => (answer = resolve)),
    )
  })
  await act(async () => mutation.clearError())
  let sent = false
  await act(async () => {
    await mutation.run(async () => {
      sent = true
    })
  })
  expect({ sent, busy: mutation.busy }).toEqual({ sent: false, busy: true })

  await act(async () => answer())
  expect({ busy: mutation.busy, error: mutation.error }).toEqual({ busy: false, error: null })
  await act(async () => root.unmount())
})
