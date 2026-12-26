// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { jsonResponse } from '../../test/http'
import { gitOpsConsole } from './testConsole'

const view = gitOpsConsole()
const { server } = view
const interval = 'Check interval in seconds'
const value = () => view.control(interval)!.value
const chosenPolicy = () =>
  (view.all('input[type=radio]') as HTMLInputElement[]).find((input) => input.checked)!.value
const settings = (changes: object) => {
  server.source = { ...server.source, ...changes }
}

describe('the settings of a source', () => {
  it('keeps a draft in another section, in a hidden tab and during a refresh', async () => {
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    await view.click('Runs')
    expect(view.link('Settings ●, unsaved changes')).toBeDefined()
    await view.refresh()
    await view.click('Settings ●, unsaved changes')
    expect(value()).toBe('600')
    expect(server.writes).toEqual([])
  })

  it('puts the draft on top of settings that changed meanwhile, only when asked', async () => {
    server.answer = (method) => {
      if (method !== 'PUT') return undefined
      settings({ revision: 3, pollIntervalSeconds: 600 })
      return jsonResponse(server.source)
    }
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    settings({ revision: 2, pollIntervalSeconds: 420, prune: 'Prune' })
    await view.refresh()
    expect(value()).toBe('600')
    expect(view.button('Save changes')!.disabled).toBe(true)
    await view.click('Review and apply again')
    expect(chosenPolicy()).toBe('Prune')
    await view.submit()
    expect(server.writes).toEqual([
      {
        method: 'PUT',
        path: '/source',
        body: { expectedRevision: 2, pollIntervalSeconds: 600, prune: 'Prune' },
      },
    ])
    expect(view.button('Save changes')!.disabled).toBe(true)
  })

  it('keeps the draft when vPole refuses it because the source changed', async () => {
    server.answer = (method) => {
      if (method !== 'PUT') return undefined
      settings({ revision: 2, prune: 'Prune' })
      return jsonResponse({ code: 'gitops.revision-conflict' }, 409)
    }
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    await view.submit()
    expect(value()).toBe('600')
    expect(view.text()).not.toContain('It is not known')
    expect(view.button('Save changes')!.disabled).toBe(true)
    await view.click('Review and apply again')
    expect(value()).toBe('600')
    expect(chosenPolicy()).toBe('Prune')
    expect(server.writes).toHaveLength(1)
  })

  it('can discard the draft instead', async () => {
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    settings({ revision: 2, pollIntervalSeconds: 420 })
    await view.refresh()
    await view.click('Discard changes')
    expect(value()).toBe('420')
  })

  it('locks the form after a lost answer and repeats exactly the same request', async () => {
    let answered = false
    server.answer = (method) => {
      if (method !== 'PUT') return undefined
      if (!answered) return Promise.reject(new TypeError('private transport details'))
      settings({ revision: 2, pollIntervalSeconds: 600 })
      return jsonResponse(server.source)
    }
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    await view.submit()
    expect(view.text()).toContain('It is not known whether vPole saved the settings.')
    expect(view.text()).not.toContain('private')
    expect(view.control(interval)!.matches(':disabled')).toBe(true)
    answered = true
    await view.click('Repeat the same request')
    await view.submit()
    expect(server.writes.length).toBeGreaterThan(1)
    for (const write of server.writes) expect(write).toEqual(server.writes[0])
  })

  it('sees that a request without an answer was saved', async () => {
    server.answer = (method) => {
      if (method !== 'PUT') return undefined
      settings({ revision: 2, pollIntervalSeconds: 600 })
      return Promise.reject(new TypeError('Connection lost'))
    }
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    await view.submit()
    await view.click('Check the source')
    expect(view.text()).not.toContain('It is not known')
    expect(view.control(interval)!.matches(':disabled')).toBe(false)
    expect(view.button('Save changes')!.disabled).toBe(true)
  })

  it('needs a good read of the source', async () => {
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    server.failure = 503
    await view.refresh()
    expect(view.button('Save changes')!.disabled).toBe(true)
  })

  it('forgets the draft when the permission is lost', async () => {
    await view.open('/gitops/source/settings')
    await view.fill(interval, '600')
    await view.render('Viewer')
    expect(view.control(interval)).toBeUndefined()
    expect(view.text()).toContain('every 5 minutes')
    await view.render('Owner')
    expect(value()).toBe('300')
  })

  it('cannot be changed while the source is detaching', async () => {
    settings({ activity: 'Detaching' })
    await view.open('/gitops/source/settings')
    expect(view.control(interval)).toBeUndefined()
    expect(view.link('Move to another repository, branch or directory…')).toBeUndefined()
    expect(view.link('Detach from Git…')).toBeDefined()
  })
})
