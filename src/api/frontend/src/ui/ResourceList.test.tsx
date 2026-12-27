// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AppContext } from '../shell/AppContext'
import type { GuideArticle } from '../shell/articles'
import type { AppServices } from '../shell/contracts'
import {
  accessAllows,
  groupPermission,
  inAnyGroup,
  type Permission,
  type PermissionContext,
} from '../shell/permissions'
import { accessFor, groupAccessFor } from '../test/permissionCatalog'
import { createTestApp } from '../test/TestApp'
import type { TenantAccess } from '../types'
import { listState, showsListTools, type ListKind, type ListRead } from './listState'
import { ResourceList } from './ResourceList'

const answered: ListRead = {
  resource: [],
  isCurrent: true,
  isUnconfirmed: false,
  status: 'success',
  failure: '',
  refresh: () => {},
}
const pending: ListRead = { ...answered, resource: null, isCurrent: false, status: 'loading' }

describe('listState', () => {
  it.each<[string, Partial<ListRead>, number, Parameters<typeof listState>[2], string]>([
    ['rows of a healthy read', {}, 2, {}, 'rows'],
    [
      'rows that a failed reread could not renew',
      { status: 'error', failure: 'Down.' },
      2,
      {},
      'rows',
    ],
    ['rows of the page before, while the next one loads', { isCurrent: false }, 2, {}, 'rows'],
    [
      'rows of the filter before, while a failed filter is read again',
      { isCurrent: false, status: 'loading', failure: 'Down.' },
      2,
      { filtered: true },
      'failed',
    ],
    ['no answer yet', pending, 0, {}, 'loading'],
    ['a read that is turned off', { ...pending, status: 'idle' }, 0, {}, 'loading'],
    ['a failed first read', { ...pending, status: 'error', failure: 'Down.' }, 0, {}, 'failed'],
    ['a failure without a message', { ...pending, status: 'error' }, 0, {}, 'failed'],
    ['a failed reread of an empty list', { status: 'error', failure: 'Down.' }, 0, {}, 'failed'],
    ['a retry after that failure', { status: 'loading', failure: 'Down.' }, 0, {}, 'failed'],
    [
      'an empty answer of the filter before',
      { isCurrent: false },
      0,
      { filtered: true },
      'loading',
    ],
    ['the retry of a failed first read', { ...pending, failure: 'Down.' }, 0, {}, 'failed'],
    [
      'an empty answer from before the view opened',
      { status: 'loading', isUnconfirmed: true },
      0,
      {},
      'loading',
    ],
    ['rows from before the view opened', { isUnconfirmed: true }, 2, {}, 'rows'],
    ['a background reread of an empty list', { status: 'loading' }, 0, {}, 'nothing'],
    ['an empty later page', {}, 0, { laterPage: true }, 'empty-page'],
    ['an empty later page of a filter', {}, 0, { laterPage: true, filtered: true }, 'empty-page'],
    ['a removed last row with more to come', {}, 0, { total: 8 }, 'loading'],
    ['a filter without a match', {}, 0, { filtered: true }, 'no-match'],
    ['an empty list', {}, 0, {}, 'nothing'],
  ])('%s', (_, read, count, narrowing, expected) => {
    expect(listState({ ...answered, ...read }, count, narrowing)).toBe(expected)
  })

  it('hides the tools of a list that is empty or was never answered', () => {
    expect(showsListTools('nothing', answered)).toBe(false)
    expect(showsListTools('loading', pending)).toBe(false)
    expect(showsListTools('loading', { ...answered, isUnconfirmed: true })).toBe(false)
    // A filter or a later page stays reachable while its first answer is on its way.
    expect(showsListTools('loading', pending, true)).toBe(true)
    for (const state of ['rows', 'failed', 'no-match', 'empty-page'] as const)
      expect(showsListTools(state, answered)).toBe(true)
  })
})

describe('ResourceList', () => {
  const kind: ListKind = {
    one: 'database',
    many: 'databases',
    purpose: 'PostgreSQL stores the data of your applications.',
    next: 'Create a database.',
    read: groupPermission('pole/postgres.read'),
    create: {
      label: 'New database',
      permission: groupPermission('pole/postgres.write'),
      context: inAnyGroup,
    },
  }
  let app: ReturnType<typeof createTestApp>
  beforeEach(() => {
    app = createTestApp()
  })
  afterEach(async () => {
    await act(async () => app.root.unmount())
    app.container.remove()
  })
  const show = async (
    access: TenantAccess | 'unknown',
    props: Partial<Parameters<typeof ResourceList>[0]> = {},
  ) => {
    const known = access === 'unknown' ? null : access
    const services = {
      tenant: {
        can: (permission: Permission, context?: PermissionContext) =>
          accessAllows(known, permission, context),
        accessUnknown: access === 'unknown',
      },
      navigation: { href: (viewId: string, id?: string) => `/${viewId}/${id}` },
    } as unknown as AppServices
    await act(async () =>
      app.root.render(
        <AppContext.Provider value={services}>
          <ResourceList
            kind={kind}
            state="nothing"
            read={answered}
            create={{ href: '/postgres/new' }}
            {...(props as object)}
          >
            {null}
          </ResourceList>
        </AppContext.Provider>,
      ),
    )
    return app.container
  }
  const refusal = 'Your access lets you view databases, but not create them.'
  const someGroups = 'You see only the resource groups that your access includes.'

  it('offers the create action to a user who may create, also without any group', async () => {
    const list = await show(accessFor('tenant-a', 'Owner'))
    expect(list.textContent).toContain('No databases yet')
    expect(list.textContent).toContain(`${kind.purpose} ${kind.next}`)
    expect(list.querySelector('a')?.getAttribute('href')).toBe('/postgres/new')
    expect(list.textContent).not.toContain('but not create')
  })

  it('says that a reader may not create', async () => {
    const list = await show(accessFor('tenant-a', 'Viewer'))
    expect(list.textContent).toContain('No databases yet')
    expect(list.textContent).toContain(`${kind.purpose} ${refusal}`)
    expect(list.querySelector('a, button')).toBeNull()
    // The free place in the picture belongs to the action.
    expect(list.querySelector('.list-message__plus')).toBeNull()
  })

  it('links the article about the resource, also for a reader who may not create', async () => {
    const article: GuideArticle = {
      id: 'databases',
      title: 'Databases',
      summary: '',
      group: 'Basics',
      viewId: 'postgres',
      load: () => Promise.reject(new Error('Not used.')),
    }
    const list = await show(accessFor('tenant-a', 'Viewer'), { kind: { ...kind, article } })
    const link = list.querySelector('a')
    expect(link?.textContent).toBe('How databases work')
    expect(link?.getAttribute('href')).toBe('/guide/databases')
    // A list beside the main one of its page stays short, and only an empty list explains itself.
    await show(accessFor('tenant-a', 'Viewer'), { kind: { ...kind, article }, plain: true })
    expect(list.querySelector('a')).toBeNull()
    await show(accessFor('tenant-a', 'Viewer'), { kind: { ...kind, article }, state: 'no-match' })
    expect(list.querySelector('a')).toBeNull()
  })

  it('claims nothing about access that is still unknown', async () => {
    const list = await show('unknown')
    expect(list.textContent).toBe(`No databases to show${kind.purpose}`)
    expect(list.querySelector('a, button')).toBeNull()
  })

  it('does not say that nothing exists to a reader of selected groups', async () => {
    const list = await show(groupAccessFor('tenant-a', { 'group-a': 'Viewer' }))
    expect(list.textContent).toContain('No databases in your groups')
    expect(list.textContent).toContain(`${someGroups} ${refusal}`)
    await show(groupAccessFor('tenant-a', { 'group-a': 'Member' }))
    expect(list.textContent).toContain(someGroups)
    expect(list.querySelector('a')?.textContent).toBe('New database')
  })

  it('keeps focus in the list when the used button disappears', async () => {
    const refresh = vi.fn()
    const list = await show(accessFor('tenant-a', 'Owner'), {
      state: 'failed',
      read: { ...pending, status: 'error', failure: 'The server did not answer in time.', refresh },
    })
    expect(list.querySelector('[role=alert]')?.textContent).toContain(
      'Databases could not be loadedThe server did not answer in time.',
    )
    const button = list.querySelector('button')!
    button.focus()
    await act(async () => button.click())
    expect(refresh).toHaveBeenCalledOnce()
    expect(document.activeElement).toBe(list.querySelector('.resource-list'))
  })
})
