// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import { deferred, jsonResponse } from '../../test/http'
import { largePreviewPage, previewFixture } from './previewFixtures'
import { gitOpsConsole } from './testConsole'
import type { GitOpsPreview, PreviewAction } from './types'

const view = gitOpsConsole()
const { server } = view
const path = '/gitops/source/plans/preview'
const approvals = () => server.writes.map(({ path, body }) => ({ path, body }))
const approval = { path: '/source/previews/preview/confirm', body: { expectedRevision: 1 } }
const change = (changes: Partial<GitOpsPreview>) => {
  server.previews = [{ ...server.previews[0], ...changes }]
}
const ask = () => view.click('Approve plan…')
const approve = async () => {
  await view.check()
  await view.confirm('Approve and run')
}
const confirmButton = () =>
  [...document.querySelectorAll<HTMLButtonElement>('dialog button')].find(({ textContent }) =>
    /approv/i.test(textContent),
  )!

beforeEach(() => {
  server.previews = [previewFixture()]
  server.answer = (method) => (method === 'POST' ? jsonResponse({ runId: 'run' }, 202) : undefined)
})

describe('the approval', () => {
  it('names what can lose data and waits for the acknowledgment', async () => {
    await view.open(path)
    await ask()
    expect(view.dialog()!.textContent).toContain('Data of these resources can be lost:')
    expect([...view.dialog()!.querySelectorAll('li')].map((item) => item.textContent)).toEqual([
      'Secret resource-1',
    ])
    expect(confirmButton().disabled).toBe(true)
    await approve()
    expect(approvals()).toEqual([approval])
    expect(window.location.pathname).toBe('/gitops/source/runs/run')
  })

  it('names five resources and counts the rest', async () => {
    const plan = previewFixture(7)
    const { warnings } = plan.summary
    plan.actions.items.forEach((item) => (item.warnings = warnings))
    server.previews = [plan]
    await view.open(path)
    await ask()
    const names = [...view.dialog()!.querySelectorAll('li')]
    expect(names).toHaveLength(6)
    expect(names.at(-1)!.textContent).toBe('and 2 more')
  })

  it('waits until every page of the plan is loaded', async () => {
    const second = deferred<Response>()
    server.answer = (_, short, query) =>
      short !== '/source/previews/preview'
        ? undefined
        : query.get('page') === '1'
          ? jsonResponse(largePreviewPage(1))
          : second.promise
    await view.open(path)
    expect(view.button('Approve plan…')).toBeUndefined()
    second.resolve(new Response(JSON.stringify(largePreviewPage(2))))
    await view.settle()
    expect(view.text()).toContain('Will be deleted (101)')
    expect(view.text()).toContain('Show all 101')
    expect(view.button('Approve plan…')).toBeDefined()
  })

  it('is impossible when a page of the plan fails', async () => {
    server.answer = (_, short, query) =>
      short !== '/source/previews/preview'
        ? undefined
        : query.get('page') === '1'
          ? jsonResponse(largePreviewPage(1))
          : jsonResponse({}, 503)
    await view.open(path)
    expect(view.text()).toContain('The whole plan could not be loaded.')
    expect(view.button('Approve plan…')).toBeUndefined()
  })

  it.each([
    ['the source', () => (server.source = { ...server.source, revision: 2 })],
    [
      'the inventory',
      () => (server.source.inventory = { ...server.source.inventory, revision: 1 }),
    ],
  ])('closes when %s changes, and offers a new plan', async (_, update) => {
    await view.open(path)
    await ask()
    await view.check()
    update()
    await view.refresh()
    expect(view.dialog()).toBeNull()
    expect(view.button('Approve plan…')).toBeUndefined()
    expect(view.text()).toContain('Out of date')
    expect(view.link('Make a new plan')!.getAttribute('href')).toBe(
      '/gitops/source/plans/new?task=apply',
    )
  })

  it('has to be given again after a failed read', async () => {
    await view.open(path)
    await ask()
    await view.check()
    server.failure = 503
    await view.refresh()
    expect(view.dialog()).toBeNull()
    expect(view.button('Approve plan…')).toBeUndefined()
    server.failure = null
    await view.refresh()
    await ask()
    expect(confirmButton().disabled).toBe(true)
    expect(server.writes).toEqual([])
  })

  it('starts again for another revision of the plan', async () => {
    await view.open(path)
    await ask()
    await view.check()
    change({ revision: 2 })
    await view.refresh()
    expect(view.dialog()).toBeNull()
    await ask()
    expect(confirmButton().disabled).toBe(true)
  })

  it('is over when the server says that the plan is stale', async () => {
    server.answer = (method) =>
      method === 'POST' ? jsonResponse({ code: 'gitops.preview-stale' }, 409) : undefined
    await view.open(path)
    await ask()
    await approve()
    expect(view.dialog()).toBeNull()
    expect(view.button('Approve plan…')).toBeUndefined()
    expect(view.link('Make a new plan')).toBeDefined()
    expect(server.writes).toHaveLength(1)
  })

  it('repeats exactly the same request after a lost answer, only when asked', async () => {
    let answered = false
    server.answer = (method) =>
      method !== 'POST'
        ? undefined
        : answered
          ? jsonResponse({ runId: 'run' }, 202)
          : Promise.reject(new TypeError('private transport details'))
    await view.open(path)
    await ask()
    await approve()
    expect(view.dialog()!.textContent).toContain('It is not known whether vPole received')
    expect(view.dialog()!.textContent).not.toContain('private')
    expect(server.writes).toHaveLength(1)
    answered = true
    await view.confirm('Repeat the same approval')
    expect(approvals()).toEqual([approval, approval])
    expect(window.location.pathname).toBe('/gitops/source/runs/run')
  })

  it('opens the run also when the plan and its source move on first', async () => {
    change({ intent: 'Detach', input: { kind: 'Inventory' }, commit: null })
    server.answer = (method) => {
      if (method !== 'POST') return undefined
      server.source = { ...server.source, activity: 'Detaching', revision: 2 }
      change({ state: 'Confirmed', revision: 2, runId: 'run' })
      return jsonResponse({ runId: 'run' }, 202)
    }
    await view.open(path)
    await ask()
    await approve()
    expect(window.location.pathname).toBe('/gitops/source/runs/run')
    await view.click('Plans')
    await view.click('Detach from Git')
  })

  it('opens the run when the reads after it fail', async () => {
    server.answer = (method) => {
      if (method !== 'POST') return undefined
      server.failure = 503
      return jsonResponse({ runId: 'run' }, 202)
    }
    await view.open(path)
    await ask()
    await approve()
    expect(window.location.pathname).toBe('/gitops/source/runs/run')
    expect(server.writes).toHaveLength(1)
  })

  it('closes when the permission is lost', async () => {
    await view.open(path)
    await ask()
    await view.render('Viewer')
    expect(view.dialog()).toBeNull()
    expect(view.button('Approve plan…')).toBeUndefined()
    expect(view.text()).toContain('Will be deleted (2)')
  })

  it.each([
    ['in another tenant', () => view.switchTenant()],
    ['after another section was opened', () => view.click('Resources')],
  ])('opens no run from an answer that arrives %s', async (_, leave) => {
    const answer = deferred<Response>()
    server.answer = (method) => (method === 'POST' ? answer.promise : undefined)
    await view.open(path)
    await ask()
    await approve()
    await leave()
    answer.resolve(new Response(JSON.stringify({ runId: 'run' }), { status: 202 }))
    await view.settle()
    expect(window.location.pathname).not.toContain('/runs/')
  })
})

describe('the changes', () => {
  const action = (changes: Partial<PreviewAction>): PreviewAction => ({
    ...previewFixture(1).actions.items[0],
    warnings: [],
    ...changes,
  })

  it('says for an adopted resource which fields change, or that none does', async () => {
    change({
      intent: 'Adoption',
      summary: { ...previewFixture(2).summary, remove: 0, adopt: 2, warnings: [] },
      actions: {
        ...previewFixture(2).actions,
        items: [
          action({ id: '1', action: 'Adopt', changedFields: ['replicas', 'image'] }),
          action({ id: '2', action: 'Adopt' }),
        ],
      },
    })
    await view.open(path)
    expect(view.text()).toContain('Git takes over (2)')
    expect(view.text()).toContain('Changed fields: replicas, image')
    expect(view.text()).toContain('Matches the manifest.')
  })

  it('says before the approval what the plan waits for and how to end the wait', async () => {
    const redis = (name: string) => ({ kind: 'RedisService', name, resourceId: name })
    const items = [
      action({
        id: '1',
        action: 'Replace',
        resource: redis('cache'),
        replacement: { ...redis('cache'), resourceId: 'new' },
        warnings: ['ReplacementWaitsForErasure'],
        erasure: { afterSeconds: 259_200, atUtc: null },
      }),
      action({
        id: '2',
        resource: redis('queue'),
        warnings: ['PlanWaitsForErasure'],
        erasure: { afterSeconds: 604_800, atUtc: '2026-11-05T10:00:00Z' },
      }),
      // Nothing of this plan waits for it.
      action({
        id: '3',
        resource: redis('idle'),
        erasure: { afterSeconds: 604_800, atUtc: null },
      }),
    ]
    change({
      summary: {
        ...previewFixture(3).summary,
        remove: 2,
        replace: 1,
        warnings: ['PlanWaitsForErasure', 'ReplacementWaitsForErasure'],
      },
      actions: { ...previewFixture(3).actions, items },
    })
    await view.open(path)
    await ask()

    for (const place of [view.all('[aria-label="Approval"]')[0], view.dialog()!]) {
      const waits = [...place.querySelectorAll('.ui-notice li')].map((item) => item.textContent)
      expect(waits.slice(0, 2)).toEqual([
        'RedisService cache, 3 days after its deletion starts',
        expect.stringMatching(/^RedisService queue, on 5 November 2026/),
      ])
      expect(place.textContent).toContain('choose “Erase now”')
      expect(place.textContent).not.toContain('idle')
    }
  })

  it('shows the first twenty of a group until all are asked for', async () => {
    server.previews = [previewFixture(25)]
    await view.open(path)
    expect(view.all('.recent-changes > li')).toHaveLength(20)
    await view.click('Show all 25')
    expect(view.all('.recent-changes > li')).toHaveLength(25)
  })

  it('leads from an approved plan to its run', async () => {
    change({ state: 'Confirmed', runId: 'run' })
    await view.open(path)
    expect(view.button('Approve plan…')).toBeUndefined()
    expect(view.link('Open its run')!.getAttribute('href')).toBe('/gitops/source/runs/run')
  })
})

it('says inside the source that a plan does not exist', async () => {
  await view.open('/gitops/source/plans/absent')
  expect(view.text()).toContain('This plan was not found.')
  expect(view.status()).toBe('Blocked')
  expect(view.link('All plans')).toBeDefined()
})
