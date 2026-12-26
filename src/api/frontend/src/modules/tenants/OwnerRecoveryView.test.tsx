// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { AppContext } from '../../shell/AppContext'
import type { AppServices } from '../../shell/contracts'
import { createTestApp } from '../../test/TestApp'
import { jsonResponse, strictFetch } from '../../test/http'
import { OwnerRecoveryView } from './OwnerRecoveryView'
import { canFor } from '../../test/permissionCatalog'

const requests = strictFetch()
const route = 'api/api/v1/platform/tenants/tenant-7/owner-recovery'
let root: Root
let container: HTMLDivElement
let current: AppServices
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  requests.reset()
  vi.stubGlobal('fetch', requests.fetch)
  ;({ root, container } = createTestApp())
  current = {
    auth: {
      userId: 'admin',
      isPlatformAdmin: true,
      logout: vi.fn(),
    },
    api: { baseUrl: 'api', token: 'bearer', tenantId: 'alpha' },
    tenant: {
      active: { id: 'alpha', name: 'Alpha', role: 'Viewer', isDefault: true },
      others: [],
      openPageIn: () => {},
      can: canFor(null),
    },
    navigation: {
      viewId: 'owner-recovery',
      route: { kind: 'list', viewId: 'owner-recovery' },
      href: () => '',
      search: '',
      setSearch: vi.fn(),
      goTo: vi.fn(),
      openResource: vi.fn(),
      resourceHref: () => '',
      registerUnsavedChanges: () => () => {},
    },
    theme: { value: 'light', set: vi.fn() },
    notifications: { publish: vi.fn() },
    resourceTypes: [],
    views: [],
    articles: [],
  }
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
})
async function render() {
  await act(async () => {
    root.render(
      <AppContext.Provider value={current}>
        <OwnerRecoveryView />
      </AppContext.Provider>,
    )
  })
}
async function fill(label: string, value: string) {
  const input = [...container.querySelectorAll('label')]
    .find((item) => item.textContent?.startsWith(label))!
    .querySelector('input')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}
async function submit() {
  await act(async () => {
    container.querySelector('form')!.requestSubmit()
    await new Promise((resolve) => setTimeout(resolve, 10))
  })
}
async function fillForm() {
  await fill('Tenant ID', ' tenant-7 ')
  await fill('Email address', 'owner@example.test')
  await fill('Reason', ' Ticket 42 ')
}

it('sends the trimmed recovery without a tenant header and reports a promotion', async () => {
  requests.fetch.mockImplementation((url, init) =>
    String(url) === route
      ? jsonResponse({
          tenantId: 'tenant-7',
          email: 'owner@example.test',
          result: 'Promoted',
          memberId: 'member-1',
          invitationId: null,
          invitationExpiresAtUtc: null,
          replacedInvitation: false,
        })
      : requests.unhandled(url, init),
  )
  await render()
  await fillForm()
  await submit()

  const [, init] = requests.fetch.mock.calls.at(-1)!
  expect(init?.method).toBe('POST')
  expect(JSON.parse(String(init?.body))).toEqual({
    email: 'owner@example.test',
    reason: 'Ticket 42',
  })
  const headers = new Headers(init?.headers)
  expect(headers.get('Authorization')).toBe('Bearer bearer')
  expect(headers.has('X-Pole-Tenant-ID')).toBe(false)
  expect(container.textContent).toContain('owner@example.test is now an Owner of tenant tenant-7.')
  expect(container.querySelector<HTMLInputElement>('input')!.value).toBe('')
})

it('reports an Owner invitation for a non-member', async () => {
  requests.fetch.mockImplementation((url, init) =>
    String(url) === route
      ? jsonResponse({
          tenantId: 'tenant-7',
          email: 'owner@example.test',
          result: 'Invited',
          memberId: null,
          invitationId: 'invitation-1',
          invitationExpiresAtUtc: '2030-01-01T00:00:00Z',
          replacedInvitation: false,
        })
      : requests.unhandled(url, init),
  )
  await render()
  await fillForm()
  await submit()

  expect(container.textContent).toContain(
    'An Owner invitation for tenant tenant-7 was sent to owner@example.test',
  )
  expect(container.textContent).toContain('The recipient becomes an Owner after accepting it.')
  expect(container.textContent).not.toContain('was replaced')
})

it('tells that a pending invitation was replaced', async () => {
  requests.fetch.mockImplementation((url, init) =>
    String(url) === route
      ? jsonResponse({
          tenantId: 'tenant-7',
          email: 'owner@example.test',
          result: 'Invited',
          memberId: null,
          invitationId: 'invitation-1',
          invitationExpiresAtUtc: '2030-01-01T00:00:00Z',
          replacedInvitation: true,
        })
      : requests.unhandled(url, init),
  )
  await render()
  await fillForm()
  await submit()

  expect(container.textContent).toContain(
    'The pending invitation was replaced; its earlier link no longer works.',
  )
})

it('explains a concurrent invitation change and keeps the draft', async () => {
  requests.fetch.mockImplementation((url, init) =>
    String(url) === route
      ? Promise.resolve(
          new Response(
            JSON.stringify({
              title: 'This invitation changed. Refresh and review it before continuing.',
              code: 'tenants.invitation.revision-conflict',
            }),
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          ),
        )
      : requests.unhandled(url, init),
  )
  await render()
  await fillForm()
  await submit()

  expect(container.querySelector('[role="alert"]')!.textContent).toContain(
    'The invitation for this email address changed meanwhile. Try again.',
  )
  expect(container.querySelector<HTMLInputElement>('input')!.value).toBe(' tenant-7 ')
})

it('explains that administrators cannot recover themselves and keeps the draft', async () => {
  requests.fetch.mockImplementation((url, init) =>
    String(url) === route
      ? Promise.resolve(
          new Response(
            JSON.stringify({
              title: 'Owner recovery cannot target yourself',
              code: 'tenants.owner-recovery.self-target',
            }),
            { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
          ),
        )
      : requests.unhandled(url, init),
  )
  await render()
  await fillForm()
  await submit()

  expect(container.querySelector('[role="alert"]')!.textContent).toContain(
    'You cannot recover yourself as Owner.',
  )
  expect(container.querySelector<HTMLInputElement>('input')!.value).toBe(' tenant-7 ')
})

it('does not submit without a reason', async () => {
  await render()
  await fill('Tenant ID', 'tenant-7')
  await fill('Email address', 'owner@example.test')
  await fill('Reason', '   ')

  expect(
    [...container.querySelectorAll('button')].find(
      (button) => button.textContent === 'Recover owner',
    )!.disabled,
  ).toBe(true)
  expect(requests.fetch).not.toHaveBeenCalled()
})

it('is unavailable to users without the platform administrator role', async () => {
  current = { ...current, auth: { ...current.auth, isPlatformAdmin: false } }
  await render()

  expect(container.textContent).toContain('Owner recovery is available to platform administrators.')
  expect(container.querySelector('form')).toBeNull()
  expect(requests.fetch).not.toHaveBeenCalled()
})
