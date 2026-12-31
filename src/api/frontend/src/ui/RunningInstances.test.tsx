// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it } from 'vitest'
import type { ObservedPods } from '../modules/operations/useObservedPods'
import { createTestApp } from '../test/TestApp'
import { RunningInstances } from './RunningInstances'

let root: Root
let container: HTMLDivElement
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  ;({ container, root } = createTestApp())
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
})

async function instances(...items: { ready: boolean; reasons: string[] }[]) {
  const pods = {
    current: {
      desiredReplicas: items.length,
      pods: items.map((item, index) => ({ name: `web-${index}`, ...item })),
      podsTruncated: false,
    },
  } as unknown as ObservedPods
  await act(async () => root.render(<RunningInstances pods={pods} />))
  return container.textContent ?? ''
}

it('says once that starting instances wait for their network rules and need no action', async () => {
  const waiting = { ready: false, reasons: ['WaitingForNetworkPolicy', 'PodInitializing'] }
  const shown = await instances(waiting, waiting)
  expect(shown).toContain('Starting')
  expect(shown.split('An instance waits for its network rules.')).toHaveLength(2)
  expect(shown).toContain(
    'This normally takes a few seconds and needs no action. If it lasts longer, ask your platform administrator.',
  )
})

it.each(['Error', 'CrashLoopBackOff'])(
  'explains %s without the logs, which most kinds of resources do not show',
  async (reason) => {
    const shown = await instances({ ready: false, reasons: [reason] })
    expect(shown).toContain('The container stop')
    expect(shown).not.toMatch(/logs/i)
  },
)

it('says nothing about network rules when the instance is ready or has an error', async () => {
  const reasons = ['WaitingForNetworkPolicy']
  expect(await instances({ ready: true, reasons })).not.toContain('network rules')
  const failed = await instances({ ready: false, reasons: [...reasons, 'CrashLoopBackOff'] })
  expect(failed).toContain('Not ready')
  expect(failed).not.toContain('network rules')
})
