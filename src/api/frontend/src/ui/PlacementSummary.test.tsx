// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { createTestApp } from '../test/TestApp'
import type { ResourcePlacement } from '../types'
import { webService } from '../test/fixtures'
import { PlacementFailure, PlacementSummary, ResourceStatus } from './PlacementSummary'

let app: ReturnType<typeof createTestApp>
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  app = createTestApp()
})
afterEach(async () => {
  await act(async () => app.root.unmount())
  app.container.remove()
})
const retryAt = new Date(2026, 11, 24, 10, 32, 15)
const failing = (changes: Partial<ResourcePlacement>): ResourcePlacement => ({
  ...webService().placement!,
  status: 'Failed',
  failureCode: 'TargetUnavailable',
  failedAttempts: 2,
  retryable: true,
  retryNotBeforeUtc: retryAt.toISOString(),
  ...changes,
})
const show = (placement: ResourcePlacement, onRetry?: () => void) =>
  act(async () => app.root.render(<PlacementFailure placement={placement} onRetry={onRetry} />))
const notice = () => app.container.querySelector('.ui-notice')
const button = () => app.container.querySelector('button')

it('says why the last attempt failed, when the next one is due and how many failed', async () => {
  const retry = vi.fn()
  await show(failing({}), retry)
  expect(notice()?.textContent).toContain('The last attempt failed: TargetUnavailable.')
  expect(notice()?.textContent).toContain(`Next attempt after ${retryAt.toLocaleTimeString()}.`)
  expect(notice()?.textContent).toContain('Failed attempts in a row: 2.')
  expect(notice()?.className).toContain('info')
  await act(async () => button()!.click())
  expect(retry).toHaveBeenCalledOnce()
})

it('offers no retry without the permission, or while the next attempt runs', async () => {
  await show(failing({}))
  expect(button()).toBeNull()
  await show(
    failing({
      status: 'Reconciling',
      failureCode: null,
      retryable: false,
      retryNotBeforeUtc: null,
    }),
    () => {},
  )
  expect(button()).toBeNull()
  expect(notice()?.textContent).toContain(
    'The last attempt failed. The next attempt is in progress.',
  )
})

it('warns from five failed attempts', async () => {
  await show(failing({ failedAttempts: 4 }))
  expect(notice()?.className).toContain('info')
  await show(failing({ failedAttempts: 5 }))
  expect(notice()?.className).toContain('warning')
  expect(notice()?.textContent).toContain('the problem lasts')
})

it.each([
  ['Apply', 'Change the configuration to start a new attempt.'],
  ['Delete', 'Ask a platform administrator to check the cluster.'],
] as const)(
  'shows a final failure of %s as an error, with the way out and no retry',
  async (op, text) => {
    await show(
      failing({ retryable: false, retryNotBeforeUtc: null, desiredOperation: op }),
      () => {},
    )
    expect(notice()?.getAttribute('role')).toBe('alert')
    expect(notice()?.textContent).toContain('vPole does not retry this failure.')
    expect(notice()?.textContent).toContain(text)
    expect(button()).toBeNull()
  },
)

it('shows nothing for a deployment that does not fail', async () => {
  await show(failing({ status: 'Applied', failedAttempts: 0, retryable: false, failureCode: null }))
  expect(app.container.textContent).toBe('')
})

it('adds the state of the server only as a step of the work, never as a second status', async () => {
  const facts = async (changes: Partial<ResourcePlacement>) => {
    await act(async () => app.root.render(<PlacementSummary placement={failing(changes)} />))
    return app.container.querySelector('dl')!.textContent
  }
  const healthy = { failedAttempts: 0, retryable: false, failureCode: null }
  for (const status of ['Failed', 'Pending', 'Reconciling'])
    expect(await facts({ status })).not.toContain(status)
  expect(await facts({ retryable: false })).not.toContain('Failed')
  expect(await facts({ ...healthy, status: 'Applied' })).not.toContain('Applied')
  for (const status of ['Pending', 'Reconciling'])
    expect(await facts({ ...healthy, status })).toContain(`Last recorded server state${status}`)
})

it('shows the state of the resource only when it says something else', async () => {
  const badges = async (lifecycle: string, placement: ResourcePlacement | null) => {
    await act(async () =>
      app.root.render(<ResourceStatus lifecycle={lifecycle} placement={placement} />),
    )
    return [...app.container.querySelectorAll('.status')].map((item) => item.textContent)
  }
  expect(await badges('Active', failing({}))).toEqual(['Retrying'])
  expect(await badges('Deleting', failing({ status: 'DeleteFailed' }))).toEqual([
    'Deleting',
    'Retrying',
  ])
  expect(
    await badges(
      'Deleting',
      failing({ status: 'Deleting', desiredOperation: 'Delete', failedAttempts: 0 }),
    ),
  ).toEqual(['Deleting'])
  expect(await badges('Active', null)).toEqual(['Deployment unavailable'])
  const deployed = {
    status: 'Applied',
    desiredGeneration: 1,
    observedGeneration: 1,
    failedAttempts: 0,
    retryable: false,
  }
  expect(await badges('Active', failing(deployed))).toEqual(['Deployed'])
  expect(await badges('Prepared', failing(deployed))).toEqual(['Prepared', 'Deployed'])
  expect(await badges('Deleting', failing(deployed))).toEqual(['Deleting'])
  expect(await badges('Deleted', failing(deployed))).toEqual(['Deleted'])
  expect(
    await badges('Deleted', failing({ status: 'Failed', retryable: false, failedAttempts: 1 })),
  ).toEqual(['Deleted', 'Failed'])
})
