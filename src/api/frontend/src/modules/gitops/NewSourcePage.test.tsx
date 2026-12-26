// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { expect, it } from 'vitest'
import { deferred, jsonResponse } from '../../test/http'
import { requiredLabels } from '../../test/requiredLabels'
import { gitOpsConsole } from './testConsole'

const view = gitOpsConsole()
const { server } = view
const choose = async () => {
  await view.fill('GitHub connection', 'connection')
  await view.fill('Repository', 'repo')
}
const created = {
  method: 'POST',
  path: '',
  body: {
    provider: 'GitHub',
    connectionId: 'connection',
    externalRepositoryId: 'repo',
    branch: 'main',
    manifestDirectory: '',
    pollIntervalSeconds: 300,
    prune: 'Retain',
    idempotencyKey: expect.any(String),
  },
}

it('creates a source and opens it in place of the form', async () => {
  server.answer = (method) => (method === 'POST' ? jsonResponse(server.source) : undefined)
  await view.open('/gitops/new')
  expect(requiredLabels(document.body)).toEqual([
    'GitHub connection',
    'Repository',
    'Branch',
    'Check interval in seconds',
  ])
  await choose()
  await view.submit()
  expect(server.writes).toEqual([created])
  expect(window.location.pathname).toBe('/gitops/source')
})

it('repeats a request without an answer only with its input and key', async () => {
  let answered = false
  server.answer = (method) =>
    method !== 'POST'
      ? undefined
      : answered
        ? jsonResponse(server.source)
        : Promise.reject(new TypeError('private transport details'))
  await view.open('/gitops/new')
  await choose()
  await view.submit()
  expect(view.text()).toContain('It is not known whether vPole created the source.')
  expect(view.text()).not.toContain('private')
  expect(view.control('Branch')!.matches(':disabled')).toBe(true)
  expect(view.button('Repeat the same request')).toBeDefined()
  answered = true
  await view.submit()
  expect(server.writes).toHaveLength(2)
  expect(server.writes[1]).toEqual(server.writes[0])
  expect(window.location.pathname).toBe('/gitops/source')
})

it('takes a new key only after the person starts over', async () => {
  server.answer = (method) =>
    method === 'POST' ? Promise.reject(new TypeError('Connection lost')) : undefined
  await view.open('/gitops/new')
  await choose()
  await view.submit()
  await view.click('Start over')
  await view.submit()
  const [first, second] = server.writes.map(({ body }) => body as { idempotencyKey: string })
  expect(second.idempotencyKey).not.toBe(first.idempotencyKey)
})

it('unlocks the form after a refusal', async () => {
  server.answer = (method) =>
    method === 'POST' ? jsonResponse({ code: 'gitops.repository-not-found' }, 404) : undefined
  await view.open('/gitops/new')
  await choose()
  await view.submit()
  expect(view.text()).toContain('The repository is unavailable through this connection.')
  expect(view.control('Branch')!.matches(':disabled')).toBe(false)
  expect(view.button('Create source')!.disabled).toBe(false)
})

it('asks before a started form is left', async () => {
  await view.open('/gitops/new')
  await choose()
  await view.click('Cancel')
  expect(window.location.pathname).toBe('/gitops/new')
  expect(view.dialog()).not.toBeNull()
})

it('ignores an answer that arrives in another tenant', async () => {
  const answer = deferred<Response>()
  server.answer = (method) => (method === 'POST' ? answer.promise : undefined)
  await view.open('/gitops/new')
  await choose()
  await view.submit()
  await view.switchTenant()
  answer.resolve(new Response(JSON.stringify(server.source)))
  await view.settle()
  expect(window.location.pathname).not.toBe('/gitops/source')
})

it('says where to connect GitHub when nothing is connected', async () => {
  server.answer = (_, path) =>
    path.endsWith('/git-provider-connections') ? jsonResponse([]) : undefined
  await view.open('/gitops/new')
  expect(view.text()).toContain('No GitHub account is connected yet.')
})

it('offers no form without the permission', async () => {
  await view.open('/gitops/new', 'Viewer')
  expect(view.text()).toContain('Your tenant access cannot create this resource.')
  expect(view.control('Branch')).toBeUndefined()
})
