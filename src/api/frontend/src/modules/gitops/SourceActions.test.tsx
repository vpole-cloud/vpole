// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { deferred, jsonResponse } from '../../test/http'
import { gitOpsConsole } from './testConsole'

const view = gitOpsConsole()
const { server } = view
const lost = () => Promise.reject(new TypeError('private transport details'))
const key = expect.stringMatching(/^[0-9a-f-]{36}$/)

describe('the confirmation of a command', () => {
  it('sends Sync once, with the revision that was shown and a key', async () => {
    server.answer = (method) => (method === 'POST' ? jsonResponse({ runId: 'next' }) : undefined)
    await view.open('/gitops/source')
    await view.click('Sync now')
    expect(server.writes).toEqual([])
    await view.confirm('Sync now')
    expect(server.writes).toEqual([
      { method: 'POST', path: '/source/sync', body: { expectedRevision: 1, idempotencyKey: key } },
    ])
    expect(view.dialog()).toBeNull()
  })

  it('stays closed for sending when the source changed meanwhile', async () => {
    await view.open('/gitops/source')
    await view.click('Sync now')
    server.source = { ...server.source, revision: 2 }
    await view.refresh()
    expect(view.dialog()!.textContent).toContain('The source changed after you opened this.')
    await view.confirm('Sync now')
    expect(server.writes).toEqual([])
  })

  it('shows the changed source after vPole refused the command, and sends nothing more', async () => {
    server.answer = (method) => {
      if (method !== 'POST') return undefined
      server.source = { ...server.source, revision: 2 }
      return jsonResponse({ code: 'gitops.revision-conflict' }, 409)
    }
    await view.open('/gitops/source')
    await view.click('Sync now')
    await view.confirm('Sync now')
    expect(view.dialog()!.textContent).toContain('Source configuration changed.')
    expect(view.dialog()!.textContent).toContain('The source changed after you opened this.')
    expect(view.dialog()!.textContent).not.toContain('It is not known')
    await view.confirm('Sync now')
    expect(server.writes).toHaveLength(1)
  })

  it('needs a good read of the source', async () => {
    await view.open('/gitops/source')
    await view.click('Sync now')
    server.failure = 503
    await view.refresh()
    expect(view.dialog()).not.toBeNull()
    await view.confirm('Sync now')
    expect(server.writes).toEqual([])
  })

  it('repeats a command without an answer with the same key', async () => {
    let answered = false
    server.answer = (method) =>
      method !== 'POST' ? undefined : answered ? jsonResponse({ runId: 'next' }) : lost()
    await view.open('/gitops/source')
    await view.click('Sync now')
    await view.confirm('Sync now')
    expect(view.dialog()!.textContent).toContain('It is not known whether vPole received')
    expect(view.dialog()!.textContent).not.toContain('private')
    // A failed read in between must not forget the command.
    server.failure = 503
    await view.refresh()
    server.failure = null
    await view.refresh()
    answered = true
    await view.confirm('Repeat the same command')
    expect(server.writes).toHaveLength(2)
    expect(server.writes[1]).toEqual(server.writes[0])
  })

  it('closes when the permission is lost', async () => {
    await view.open('/gitops/source')
    await view.click('Sync now')
    await view.render('Viewer')
    expect(view.dialog()).toBeNull()
    expect(view.button('Sync now')).toBeUndefined()
  })

  it('does nothing with an answer that arrives in another tenant', async () => {
    const answer = deferred<Response>()
    server.answer = (method) => (method === 'POST' ? answer.promise : undefined)
    await view.open('/gitops/source')
    await view.click('Sync now')
    await view.confirm('Sync now')
    await view.switchTenant()
    answer.resolve(new Response('{}'))
    await view.settle()
    expect(view.dialog()).toBeNull()
    expect(document.body.textContent).not.toContain('vPole reads the branch now.')
  })
})

describe('pausing', () => {
  it('is kept when the read after it fails, and is not sent again', async () => {
    server.answer = (method) => {
      if (method !== 'POST') return undefined
      server.failure = 503
      return jsonResponse({ ...server.source, revision: 2, activity: 'Paused' })
    }
    await view.open('/gitops/source')
    await view.click('More actions')
    await view.click('Pause syncing')
    await view.confirm('Pause')
    expect(server.writes).toEqual([
      { method: 'POST', path: '/source/pause', body: { expectedRevision: 1 } },
    ])
    expect(document.body.textContent).toContain('Syncing is paused.')
    expect(view.status()).toBe('State unknown')
    expect(view.button('Sync now')).toBeUndefined()
  })

  it('offers only to resume afterwards', async () => {
    server.answer = (method) => {
      if (method !== 'POST') return undefined
      server.source = { ...server.source, revision: 2, activity: 'Paused' }
      return jsonResponse(server.source)
    }
    await view.open('/gitops/source')
    await view.click('More actions')
    await view.click('Pause syncing')
    await view.confirm('Pause')
    expect(view.dialog()).toBeNull()
    expect(view.status()).toBe('Paused')
    expect(view.button('Sync now')).toBeUndefined()
    await view.click('Resume syncing')
    await view.confirm('Resume')
    expect(server.writes[1]).toEqual({
      method: 'POST',
      path: '/source/resume',
      body: { expectedRevision: 2 },
    })
  })
})

describe('retrying a run', () => {
  it('names the run and takes a new key', async () => {
    server.answer = (method) => (method === 'POST' ? jsonResponse({ runId: 'next' }) : undefined)
    await view.open('/gitops/source')
    await view.click('Retry this commit')
    await view.confirm('Retry')
    expect(server.writes[0]).toEqual({
      method: 'POST',
      path: '/source/retry',
      body: { expectedRevision: 1, runId: 'run', idempotencyKey: key },
    })
  })
})

describe('deleting', () => {
  it.each([
    ['resources are left', { inventory: { owned: 1, pendingRemoval: 0, revision: 0 } }],
    ['a run works', { latestRun: { status: 'Applying' } }],
    ['the source is detaching', { activity: 'Detaching' }],
  ])('is not offered while %s', async (_, change) => {
    const { latestRun, ...rest } = change as Partial<typeof server.source>
    server.source = {
      ...server.source,
      ...rest,
      latestRun: { ...server.source.latestRun!, ...latestRun },
    }
    await view.open('/gitops/source')
    if (view.button('More actions')) await view.click('More actions')
    expect(document.body.textContent).not.toContain('Delete source')
  })

  it('returns to the list, although the source is gone by then', async () => {
    let gone = false
    server.answer = (method, path) => {
      if (method === 'DELETE') {
        gone = true
        return Promise.resolve(new Response(null, { status: 204 }))
      }
      return gone && path === '/source'
        ? jsonResponse({ code: 'gitops.source-not-found' }, 404)
        : undefined
    }
    await view.open('/gitops/source')
    await view.click('More actions')
    await view.click('Delete source')
    await view.confirm('Delete source')
    expect(server.writes).toEqual([
      { method: 'DELETE', path: '/source', body: '?expectedRevision=1' },
    ])
    expect(window.location.pathname).toBe('/gitops')
  })
})
