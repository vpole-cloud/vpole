// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, useLayoutEffect } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { AppContext } from '../../shell/AppContext'
import type { AppServices } from '../../shell/contracts'
import { createTestApp } from '../../test/TestApp'
import { useGroupWrites } from './useGroupWrites'

let root: Root
let container: HTMLDivElement
let writes: ReturnType<typeof useGroupWrites>
function Probe() {
  const value = useGroupWrites('group')
  useLayoutEffect(() => {
    writes = value
  })
  return null
}
const render = (tenantId = 'tenant', allowed = true) =>
  act(async () =>
    root.render(
      <AppContext.Provider
        value={
          {
            api: { baseUrl: '/api', token: 'token', tenantId },
            tenant: { can: () => allowed },
          } as unknown as AppServices
        }
      >
        <Probe />
      </AppContext.Provider>,
    ),
  )
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  ;({ root, container } = createTestApp())
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
})

it.each([
  ['the tenant', 'other', true],
  ['the permission', 'tenant', false],
])('ignores the late answer of a write after %s changed', async (_, tenantId, allowed) => {
  await render()
  let answer!: (value: string) => void
  let signal!: AbortSignal
  const accepted = vi.fn()
  let writing!: Promise<void>
  await act(async () => {
    writing = writes.run((_token, current) => {
      signal = current
      return new Promise<string>((resolve) => (answer = resolve))
    }, accepted)
  })
  expect(writes.busy).toBe(true)
  const old = writes.run
  await render(tenantId, allowed)
  expect(signal.aborted).toBe(true)
  await act(async () => {
    answer('done')
    await writing
  })
  expect(accepted).not.toHaveBeenCalled()
  expect(writes.busy).toBe(false)
  const command = vi.fn()
  await act(async () => old(command, accepted))
  expect(command).not.toHaveBeenCalled()
})

it('runs one write at a time and keeps the reason of a refusal', async () => {
  await render()
  let refuse!: (error: Error) => void
  const second = vi.fn()
  let writing!: Promise<unknown>
  await act(async () => {
    writing = writes
      .run(() => new Promise((_, reject) => (refuse = reject)))
      .catch((error: Error) => error.message)
    await writes.run(second)
  })
  expect(second).not.toHaveBeenCalled()
  await act(async () => {
    refuse(new Error('The group still has resources.'))
    expect(await writing).toBe('The group still has resources.')
  })
  expect(writes.error).toBe('The group still has resources.')
  await act(async () => writes.clearError())
  expect(writes.error).toBe('')
})
