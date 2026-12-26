// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import { jsonResponse } from '../../test/http'
import { previewFixture } from './previewFixtures'
import { gitOpsConsole } from './testConsole'

const view = gitOpsConsole()
const { server } = view
const commit = 'a'.repeat(40)
const synced = () => {
  server.source = {
    ...server.source,
    status: 'ConfigurationApplied',
    latestRun: { ...server.source.latestRun!, status: 'ConfigurationApplied' },
    synchronization: {
      ...server.source.synchronization,
      observedCommit: commit,
      fullyAppliedCommit: commit,
    },
  }
}
beforeEach(() => {
  server.previews = [previewFixture()]
})

describe('a state that could not be read', () => {
  it('is not shown as synced on the page', async () => {
    synced()
    await view.open('/gitops/source')
    expect(view.status()).toBe('Synced')
    server.failure = 503
    await view.refresh()
    expect(view.status()).toBe('State unknown')
    expect(view.text()).not.toMatch(/Synced|latest commit that it saw/)
    expect(view.text()).toContain('The last loaded data is shown.')
    expect(view.button('Sync now')).toBeUndefined()
  })

  it('is not shown as synced in the list', async () => {
    synced()
    await view.open('/gitops')
    expect(view.row('resource-row-source')!.textContent).toContain('Synced')
    server.failure = 503
    await view.refresh()
    expect(view.row('resource-row-source')!.textContent).toContain('State unknown')
    expect(view.text()).not.toContain('Synced')
  })

  it.each(['runs', 'plans', 'resources'])('does not leave the list of %s loading', async (list) => {
    server.answer = (method, path) =>
      method === 'GET' && path.includes(list === 'plans' ? 'previews' : list)
        ? jsonResponse({ detail: 'private' }, 503)
        : undefined
    await view.open(`/gitops/source/${list}`)
    expect(view.button('Try again')).toBeDefined()
    expect(view.text()).not.toMatch(/Loading|private/)
  })

  it('leaves a page with a way to try again when nothing was loaded', async () => {
    server.failure = 503
    await view.open('/gitops/source')
    expect(view.text()).toContain('Unable to open this source.')
    server.failure = null
    await view.click('Try again')
    expect(view.status()).toBe('Blocked')
  })
})

describe('the addresses', () => {
  it.each([
    ['/gitops/source', 'org/repo'],
    ['/gitops/source/resources', 'Resources'],
    ['/gitops/source/runs', 'Runs'],
    ['/gitops/source/runs/run', 'Run of commit'],
    ['/gitops/source/plans', 'Plans'],
    ['/gitops/source/plans/preview', 'Approve this plan'],
    ['/gitops/source/plans/new?task=detach', 'Detach from Git'],
    ['/gitops/source/settings', 'Check interval in seconds'],
  ])('open %s after a reload', async (address, text) => {
    await view.open(address)
    expect(view.text()).toContain(text)
    expect(window.location.pathname + window.location.search).toBe(address)
  })

  it('keep the number of a page', async () => {
    let asked: string | null = null
    server.answer = (_, path, query) => {
      if (path !== '/source/runs') return undefined
      asked = query.get('page')
      return jsonResponse({
        items: [server.run],
        page: Number(asked),
        pageSize: 50,
        hasMore: false,
      })
    }
    await view.open('/gitops/source/runs?page=3')
    expect(asked).toBe('3')
  })

  it('lead from the list to a source and say when it does not exist', async () => {
    await view.open('/gitops')
    await view.click('org/repo')
    expect(window.location.pathname).toBe('/gitops/source')
    server.answer = (_, path) =>
      path === '/source' ? jsonResponse({ code: 'gitops.source-not-found' }, 404) : undefined
    await view.refresh()
    expect(view.text()).toContain('not found')
  })
})

it('shows everything and no action to a reader', async () => {
  server.source.inventory = { owned: 1, pendingRemoval: 1, revision: 0 }
  server.resources = [
    {
      kind: 'RedisService',
      name: 'cache',
      resourceId: 'cache-id',
      resourceTypeId: 'pole/redis',
      materialization: 'Created',
      pendingRemoval: true,
      blocker: null,
      lastRunId: 'run',
    },
  ]
  const actions = () => view.all('button').map(({ textContent }) => textContent)
  await view.open('/gitops/source', 'Viewer')
  for (const [section, text] of [
    ['Overview', 'Repository'],
    ['Resources', 'cache'],
    ['Runs', 'Blocked'],
    ['Plans', 'Apply the branch'],
    ['Settings', 'every 5 minutes'],
  ]) {
    await view.click(section)
    expect(view.text()).toContain(text)
    expect(actions().join()).not.toMatch(/Sync|Pause|Retry|Delete|Remove|Save|Approve|Replace/)
    expect(view.all('.gitops-tasks a')).toEqual([])
  }
  await view.open('/gitops', 'Viewer')
  expect(view.link('New source')).toBeUndefined()
  expect(server.writes).toEqual([])
})

it('opens the task of a resource from its row', async () => {
  server.source.inventory = { owned: 1, pendingRemoval: 1, revision: 0 }
  server.resources = [
    {
      kind: 'RedisService',
      name: 'cache',
      resourceId: 'cache-id',
      resourceTypeId: 'pole/redis',
      materialization: 'Created',
      pendingRemoval: true,
      blocker: null,
      lastRunId: 'run',
    },
  ]
  await view.open('/gitops/source/resources')
  const link = view.all('[data-testid^=gitops-resource-] a[href*="task=remove"]')[0]
  expect(link.getAttribute('href')).toBe(
    '/gitops/source/plans/new?task=remove&resource=RedisService%2Fcache-id',
  )
})
