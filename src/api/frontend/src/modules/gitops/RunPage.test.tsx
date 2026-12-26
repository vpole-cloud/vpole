// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { expect, it } from 'vitest'
import { gitOpsConsole } from './testConsole'
import type { GitOpsOperation } from './types'

const view = gitOpsConsole()
const { server } = view
const path = '/gitops/source/runs/run'
const operation = (changes: Partial<GitOpsOperation> = {}): GitOpsOperation => ({
  kind: 'ResourceGroup',
  name: 'group',
  resourceId: 'group',
  phase: 'Prepare',
  status: 'Pending',
  blocker: null,
  changed: true,
  plan: {
    action: 'Create',
    revision: 1,
    evaluatedAtUtc: '2026-11-01T00:00:00Z',
    changedFields: [],
  },
  lifecycle: null,
  ...changes,
})
const row = () => view.row('gitops-operation-group')?.textContent

it('reads the resources again when the run ends after their last read', async () => {
  server.run = { ...server.run, status: 'Applying' }
  server.operations = [operation()]
  await view.open(path)
  expect(row()).toContain('In progress')
  server.run = { ...server.run, status: 'ConfigurationApplied' }
  server.operations = [operation({ status: 'Succeeded' })]
  await view.refresh()
  expect(row()).toContain('Done')
})

it('says that a run which ended did not reach the rest', async () => {
  // The branch was read, but its plan was refused before any step was planned.
  server.run = { ...server.run, status: 'Blocked' }
  server.operations = [operation({ plan: null, changed: false })]
  await view.open(path)
  expect(row()).toContain('Not reached')
  expect(row()).not.toContain('In progress')
})

it('shows one row for a resource with several steps, and its blocker', async () => {
  server.operations = [
    operation({ status: 'Succeeded' }),
    operation({ phase: 'Configure', status: 'Blocked', blocker: 'QuotaExceeded' }),
  ]
  await view.open(path)
  expect(view.all('[data-testid^=gitops-operation-]')).toHaveLength(1)
  expect(row()).toContain('Blocked')
  expect(row()).toContain('QuotaExceeded')
})

it('leads to the plan of the run and to the runs', async () => {
  server.run = {
    ...server.run,
    lifecycle: { previewId: 'preview', authorization: 'UserConfirmed' },
  }
  await view.open(path)
  expect(view.link('Open its plan')!.getAttribute('href')).toBe('/gitops/source/plans/preview')
  await view.click('All runs')
  expect(window.location.pathname).toBe('/gitops/source/runs')
  expect(view.row('gitops-run-run')?.textContent).toContain('Blocked')
})

it('offers a retry only to people who may do it', async () => {
  await view.open(path)
  expect(view.button('Retry this commit')).toBeDefined()
  await view.render('Viewer')
  expect(view.button('Retry this commit')).toBeUndefined()
  expect(view.text()).toContain('Run of commit')
})

it('says inside the source that a run does not exist', async () => {
  await view.open('/gitops/source/runs/absent')
  expect(view.text()).toContain('This run was not found.')
  expect(view.link('All runs')).toBeDefined()
})

it('can be loaded again after a failure', async () => {
  server.answer = (_, short) =>
    short === '/source/runs/run' && server.reads.filter((path) => path === short).length === 1
      ? Promise.resolve(new Response('{}', { status: 503 }))
      : undefined
  await view.open(path)
  expect(view.text()).toContain('This run could not be loaded.')
  await view.click('Try again')
  expect(view.text()).toContain('Run of commit')
})
