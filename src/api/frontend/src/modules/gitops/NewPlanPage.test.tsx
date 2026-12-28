// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import { deferred, jsonResponse } from '../../test/http'
import { previewFixture } from './previewFixtures'
import { gitOpsConsole } from './testConsole'
import type { AdoptionCandidate, SourceResource } from './types'

const view = gitOpsConsole()
const { server } = view
const form = '/gitops/source/plans/new?task='
const resource = (name: string, changes: Partial<SourceResource> = {}): SourceResource => ({
  kind: 'RedisService',
  name,
  resourceId: `${name}-id`,
  resourceTypeId: 'pole/redis',
  materialization: 'Created',
  pendingRemoval: true,
  blocker: null,
  lastRunId: 'run',
  ...changes,
})
const identity = (name: string) => ({ kind: 'RedisService', name, resourceId: `${name}-id` })
const show = () => view.button('Show plan')!
const requests = () => server.writes.map(({ body }) => body)

beforeEach(() => {
  server.resources = [resource('cache'), resource('used', { pendingRemoval: false })]
  server.previews = [previewFixture()]
  server.answer = (method) => (method === 'POST' ? jsonResponse(previewFixture(), 201) : undefined)
})

it('opens the plan in place of the form', async () => {
  await view.open(`${form}remove`)
  await view.check('input[type=checkbox]')
  await view.submit()
  expect(server.writes).toEqual([
    {
      method: 'POST',
      path: '/source/previews',
      body: { intent: 'Removal', expectedRevision: 1, resources: [identity('cache')] },
    },
  ])
  expect(window.location.pathname).toBe('/gitops/source/plans/preview')
  expect(view.text()).toContain('Approve this plan')
})

describe('applying the branch', () => {
  it('keeps or removes what is gone, as chosen', async () => {
    await view.open(`${form}apply`)
    await view.check('input[value=Remove]')
    await view.submit()
    expect(requests()).toEqual([
      { intent: 'ResourceChanges', expectedRevision: 1, removal: 'Remove' },
    ])
  })

  it('cannot keep it when the policy removes', async () => {
    server.source.prune = 'Prune'
    await view.open(`${form}apply`)
    expect(view.all('input[type=radio]')).toEqual([])
    await view.submit()
    expect(requests()).toMatchObject([{ removal: 'Remove' }])
  })
})

describe('removing', () => {
  it('offers first the resources that are gone from the branch, from every page', async () => {
    const pages: string[] = []
    server.answer = (_, path, query) => {
      if (path !== '/source/resources') return undefined
      pages.push(query.get('page')!)
      return jsonResponse({
        items: query.get('page') === '1' ? server.resources : [resource('last')],
        page: Number(query.get('page')),
        pageSize: 100,
        hasMore: query.get('page') === '1',
        inventoryRevision: 0,
      })
    }
    await view.open(`${form}remove`)
    expect(pages).toEqual(['1', '2'])
    expect(view.all('[role=group] strong').map((node) => node.textContent)).toEqual([
      'cache',
      'last',
    ])
  })

  it.each(['Active', 'Paused'] as const)(
    'offers the others too when a manifest is gone since the last run of a source that is %s',
    async (activity) => {
      server.source.activity = activity
      server.resources = [resource('cache', { pendingRemoval: false })]
      await view.open(`${form}remove`)
      expect(view.text()).toContain('At the last run, every resource of this source still had')
      expect(view.text().includes('while syncing is paused')).toBe(activity === 'Paused')
      expect(show().disabled).toBe(true)
      await view.click('Show the others (1)')
      await view.check('input[type=checkbox]')
      await view.submit()
      expect(requests()).toEqual([
        { intent: 'Removal', expectedRevision: 1, resources: [identity('cache')] },
      ])
    },
  )

  it('chooses the resource whose row opened the form', async () => {
    await view.open(`${form}remove&resource=RedisService/cache-id`)
    expect((view.all('input[type=checkbox]')[0] as HTMLInputElement).checked).toBe(true)
    expect(show().disabled).toBe(false)
  })

  it('drops a chosen resource that came back to the branch', async () => {
    await view.open(`${form}remove&resource=RedisService/cache-id`)
    server.resources = [resource('cache', { pendingRemoval: false })]
    server.source.inventory = { ...server.source.inventory, revision: 1 }
    await view.refresh()
    expect(show().disabled).toBe(true)
    await view.click('I checked it')
    expect(show().disabled).toBe(true)
    await view.submit()
    expect(server.writes).toEqual([])
  })
})

describe('renaming or replacing', () => {
  it('takes several resources with the names that the person gives', async () => {
    server.resources = [resource('cache'), resource('queue')]
    await view.open(`${form}replace&resource=RedisService/cache-id`)
    await view.fill('Name in Git for cache', 'new-cache')
    const last = view.all('select').at(-1) as HTMLSelectElement
    expect([...last.options].map(({ text }) => text)).toEqual([
      'Add another resource',
      'queue (RedisService)',
    ])
    last.dataset.testid = 'next'
    last.closest('label')!.querySelector('.field__label')!.textContent = 'Next'
    await view.fill('Next', 'RedisService/queue-id')
    await view.submit()
    expect(requests()).toEqual([
      {
        intent: 'Replacement',
        expectedRevision: 1,
        replacements: [
          {
            original: identity('cache'),
            desired: { kind: 'RedisService', name: 'new-cache' },
          },
          { original: identity('queue'), desired: { kind: 'RedisService', name: 'queue' } },
        ],
      },
    ])
  })
})

describe('a source that changes while the form is open', () => {
  it('keeps the draft and waits until the person has checked it', async () => {
    await view.open(`${form}replace&resource=RedisService/cache-id`)
    await view.fill('Name in Git for cache', 'new-cache')
    server.source = { ...server.source, revision: 2 }
    await view.refresh()
    expect(view.control('Name in Git for cache')!.value).toBe('new-cache')
    expect(show().disabled).toBe(true)
    await view.submit()
    expect(server.writes).toEqual([])
    await view.click('I checked it')
    await view.submit()
    expect(requests()).toMatchObject([{ intent: 'Replacement', expectedRevision: 2 }])
  })

  it('keeps the draft while another section is open, and leads back to it', async () => {
    await view.open(`${form}move`)
    await view.fill('Directory', 'next')
    await view.click('Resources')
    await view.click('Plans ●, unsaved changes')
    await view.click('Continue')
    expect(view.control('Directory')!.value).toBe('next')
  })

  it('forgets the draft after Cancel', async () => {
    await view.open(`${form}move`)
    await view.fill('Directory', 'next')
    await view.click('Cancel')
    await view.click('Move to another repository')
    expect(view.control('Directory')!.value).toBe('')
  })
})

it('moves only with a plan and changes no source', async () => {
  await view.open(`${form}move`)
  await view.fill('Directory', 'next/manifests')
  await view.submit()
  expect(server.writes).toEqual([
    {
      method: 'POST',
      path: '/source/previews',
      body: {
        intent: 'Relocation',
        expectedRevision: 1,
        destination: {
          provider: 'GitHub',
          connectionId: 'connection',
          externalRepositoryId: 'repo',
          branch: 'main',
          manifestDirectory: 'next/manifests',
        },
      },
    },
  ])
})

it('detaches without asking GitHub for anything, also while the source is detaching', async () => {
  server.source.activity = 'Detaching'
  await view.open('/gitops/source/plans')
  expect(view.all('.gitops-tasks a').map((node) => node.textContent)).toEqual(['Detach from Git'])
  await view.click('Detach from Git')
  await view.submit()
  expect(requests()).toEqual([{ intent: 'Detach', expectedRevision: 1 }])
  expect(server.reads.filter((path) => path.includes('git-provider'))).toEqual([])
})

it('does not repeat a request without an answer', async () => {
  server.answer = (method) =>
    method === 'POST' ? Promise.reject(new TypeError('private transport details')) : undefined
  await view.open(`${form}detach`)
  await view.submit()
  expect(view.text()).toContain('It is not known whether vPole made the plan.')
  expect(view.text()).not.toContain('private')
  expect(show().disabled).toBe(true)
  await view.submit()
  expect(server.writes).toHaveLength(1)
  await view.click('all plans')
  expect(window.location.pathname).toBe('/gitops/source/plans')
})

it('does not forget a request when the form is left before its answer', async () => {
  const answer = deferred<Response>()
  server.answer = (method) => (method === 'POST' ? answer.promise : undefined)
  await view.open(`${form}move`)
  await view.fill('Directory', 'next')
  await view.submit()
  await view.click('Resources')
  await view.click('Plans ●, unsaved changes')
  await view.click('Continue')
  expect(view.text()).toContain('It is not known whether vPole made the plan.')
  await view.submit()
  expect(server.writes).toHaveLength(1)
})

it('shows why vPole refused the plan and keeps the form', async () => {
  server.answer = (method) =>
    method === 'POST'
      ? jsonResponse(
          {
            code: 'gitops.preview-blocked',
            reason: 'GitLifecycleRetainPolicyRequired',
            detail: 'private',
          },
          409,
        )
      : undefined
  await view.open(`${form}apply`)
  await view.submit()
  expect(view.text()).toContain('Change the prune policy of the source to Retain first.')
  expect(view.text()).toContain('Then choose “Show plan” again.')
  expect(view.text()).not.toContain('private')
  expect(show().disabled).toBe(false)
})

it('opens no plan from an answer that arrives in another tenant', async () => {
  const answer = deferred<Response>()
  server.answer = (method) => (method === 'POST' ? answer.promise : undefined)
  await view.open(`${form}detach`)
  await view.submit()
  await view.switchTenant()
  answer.resolve(new Response(JSON.stringify(previewFixture()), { status: 201 }))
  await view.settle()
  expect(window.location.pathname).not.toContain('/preview')
})

describe('adopting', () => {
  const candidate = (name: string | null, changes: Partial<AdoptionCandidate> = {}) => ({
    kind: 'WebService',
    name,
    resourceId: `${name ?? 'binding'}-id`,
    ownerSourceId: null,
    selectable: true,
    blocker: null,
    presence: 'Active' as const,
    binding: null,
    ...changes,
  })
  const find = async (name: string) => {
    await view.fill('Name', name)
    await view.click('Find')
  }

  it('finds a resource by its exact name and sends only its identity', async () => {
    server.candidates = [candidate('manual')]
    await view.open(`${form}adopt`)
    expect(show().disabled).toBe(true)
    await find('manual')
    await view.click('Add')
    expect(view.button('Added')!.disabled).toBe(true)
    await view.submit()
    expect(requests()).toEqual([
      {
        intent: 'Adoption',
        expectedRevision: 1,
        resources: [{ kind: 'WebService', name: 'manual', resourceId: 'manual-id' }],
      },
    ])
  })

  it.each([
    [null, 'app-auth'],
    ['app-access', 'app-access'],
  ])(
    'finds a secret binding named %s by its secret and user and adopts it as %s',
    async (existing, adopted) => {
      let asked = {}
      server.answer = (_, path, query) => {
        if (path.endsWith('/adoption-candidates')) asked = Object.fromEntries(query)
        return undefined
      }
      server.candidates = [
        candidate(existing, {
          kind: 'SecretBinding',
          binding: {
            secret: { name: 'auth', resourceId: 'secret' },
            consumer: { kind: 'WebService', name: 'app', resourceId: 'app-id' },
            usage: 'Runtime',
            targetScope: { mode: 'All', deploymentIds: [] },
          },
        }),
      ]
      await view.open(`${form}adopt`)
      await view.fill('Kind', 'SecretBinding')
      await view.fill('Secret', 'auth')
      await view.fill('Name of its user', 'app')
      expect(view.button('Find')!.disabled).toBe(true)
      await view.fill('Name in Git', 'app-auth')
      await view.click('Find')
      expect(asked).toMatchObject({
        kind: 'SecretBinding',
        relatedKind: 'Secret',
        relatedName: 'auth',
        consumerKind: 'WebService',
        consumerName: 'app',
      })
      expect(asked).not.toHaveProperty('name')
      expect(view.text()).toContain('auth for WebService app')
      await view.click('Add')
      expect(view.text()).toContain(`Secret binding ${adopted}`)
    },
  )

  it('does not take what another source manages', async () => {
    server.candidates = [candidate('owned', { selectable: false, blocker: 'OwnershipConflict' })]
    await view.open(`${form}adopt`)
    await find('owned')
    expect(view.text()).toContain('Another source manages it')
    expect(view.button('Add')!.disabled).toBe(true)
  })

  it('needs another search after the name changes', async () => {
    server.candidates = [candidate('manual')]
    await view.open(`${form}adopt`)
    await find('manual')
    await view.fill('Name', 'different')
    expect(view.button('Add')!.disabled).toBe(true)
    expect(view.text()).toContain('The fields changed.')
  })

  it('shows the newest search and not a late answer to the one before', async () => {
    const late = deferred<Response>()
    server.candidates = [candidate('new')]
    server.answer = (_, path, query) =>
      path.endsWith('/adoption-candidates') && query.get('name') === 'old'
        ? late.promise
        : undefined
    await view.open(`${form}adopt`)
    await find('old')
    await find('new')
    late.resolve(
      new Response(
        JSON.stringify({ items: [candidate('old')], page: 1, pageSize: 50, hasMore: false }),
      ),
    )
    await view.settle()
    expect(view.row('gitops-candidate-new-id')).not.toBeNull()
    expect(view.row('gitops-candidate-old-id')).toBeNull()
  })

  it('forgets the choice when the permission is lost', async () => {
    server.candidates = [candidate('manual')]
    await view.open(`${form}adopt`)
    await find('manual')
    await view.click('Add')
    await view.render('Viewer')
    expect(view.text()).toContain('Your tenant access cannot plan changes.')
    await view.render('Owner')
    expect(view.text()).toContain('None yet. Find a resource and add it.')
  })
})
