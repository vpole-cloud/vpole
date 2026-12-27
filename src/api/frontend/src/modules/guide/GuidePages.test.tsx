// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { appRegistry } from '..'
import { AppContext } from '../../shell/AppContext'
import type { AppServices } from '../../shell/contracts'
import { routePath, viewRoute } from '../../shell/routes'
import { createTestApp } from '../../test/TestApp'
import { ArticlePage } from './ArticlePage'
import { GuidePage } from './GuidePage'

const alpha = { id: 'tenant-a', name: 'Alpha', role: 'Viewer' as const, isDefault: true }
/** An article about Domains, a view that a member of some groups cannot open. */
const article = {
  ...appRegistry.articles[0],
  id: 'about-domains',
  viewId: 'domains',
  load: () => Promise.resolve({ default: { title: 'Domains', lead: ['Lead.'], blocks: [] } }),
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
  page: 'guide' | 'article' | 'unknown',
  tenant: Partial<AppServices['tenant']>,
  isPlatformAdmin = false,
) => {
  const services = {
    auth: { userId: 'ada', isPlatformAdmin, logout: () => {} },
    tenant: { active: null, can: () => false, others: [], openPageIn: () => {}, ...tenant },
    navigation: {
      href: (viewId: string, id?: string) => routePath(appRegistry.views, viewRoute(viewId, id)),
    },
    views: appRegistry.views,
    articles: [...appRegistry.articles, article],
  } as unknown as AppServices
  await act(async () =>
    app.root.render(
      <AppContext.Provider value={services}>
        {page === 'guide' ? (
          <GuidePage />
        ) : (
          <ArticlePage id={page === 'article' ? article.id : 'missing'} />
        )}
      </AppContext.Provider>,
    ),
  )
  return app.container
}
const linkTo = (container: HTMLElement, href: string) =>
  container.querySelector(`a[href="${href}"]`)

it('lists every article', async () => {
  const container = await show('guide', { active: alpha })
  for (const { id, title } of appRegistry.articles)
    expect(linkTo(container, `/guide/${id}`)?.textContent).toBe(title)
  expect(container.textContent).not.toContain('tenant.')
})

it('says how to get a tenant, and shows an administrator where to start', async () => {
  const container = await show('guide', { none: true })
  expect(container.textContent).toContain('Ask an owner of a tenant to invite you.')
  await show('guide', { none: true }, true)
  expect(container.textContent).not.toContain('Ask an owner')
  const [link, ...others] = [...container.querySelectorAll('.guide-tenant a')]
  expect(others).toEqual([])
  expect(link.textContent).toBe('Open the platform pages')
  // A page of the platform, and not the Guide itself, which also needs no tenant.
  expect(link.getAttribute('href')).toMatch(/^\/admin\//)
})

it.each<[string, Partial<AppServices['tenant']>, string]>([
  ['no tenant', { none: true }, 'Join a tenant to open Domains.'],
  ['no access', { active: alpha }, 'Your access does not include Domains.'],
])('says why the screen cannot be opened: %s', async (_, tenant, reason) => {
  const container = await show('article', tenant)
  expect(container.textContent).toContain(reason)
  expect(linkTo(container, '/domains')).toBeNull()
})

it('links the screen when access allows it or is not known yet', async () => {
  const container = await show('article', { active: alpha, can: () => true })
  expect(linkTo(container, '/domains')?.textContent).toBe('Open Domains')
  await show('article', { active: alpha, accessUnknown: true })
  expect(linkTo(container, '/domains')).not.toBeNull()
})

it('claims nothing about the screen before the tenants are known', async () => {
  const container = await show('article', { none: false })
  expect(container.querySelector('h1')).not.toBeNull()
  expect(container.textContent).not.toContain('to open')
  expect(linkTo(container, '/domains')).toBeNull()
})

it('says that an article does not exist', async () => {
  const container = await show('unknown', { active: alpha })
  expect(container.querySelector('h1')?.textContent).toBe('This article was not found')
  expect(linkTo(container, '/guide')).not.toBeNull()
})
