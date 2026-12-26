// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { AppContext } from '../../shell/AppContext'
import type { AppServices } from '../../shell/contracts'
import { createTestApp } from '../../test/TestApp'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { MembersView } from './MembersView'
import { accessFor, canFor } from '../../test/permissionCatalog'
import { WithTenantAccess } from '../../test/tenantAccess'
import { isAccessRequest } from '../../test/tenantAccessFetch'

const requests = strictFetch()
let root: Root
let container: HTMLDivElement
let current: AppServices
let groups: { id: string; name: string }[]
beforeEach(() => {
  groups = []
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  requests.reset()
  vi.stubGlobal('fetch', requests.fetch)
  ;({ root, container } = createTestApp())
  current = {
    auth: {
      userId: 'user',
      isPlatformAdmin: false,
      logout: vi.fn(),
    },
    api: { baseUrl: 'api', token: 'bearer', tenantId: 'alpha' },
    tenant: {
      active: { id: 'alpha', name: 'Alpha', role: 'Owner', isDefault: true },
      others: [],
      openPageIn: () => {},
      can: canFor('Owner'),
    },
    navigation: {
      viewId: 'members',
      route: { kind: 'list', viewId: 'members' },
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
  requests.fetch.mockImplementation((url, init) => {
    const path = String(url)
    if (path.endsWith('/members'))
      return jsonResponse([
        {
          id: 'owner',
          tenantId: current.api.tenantId,
          userId: 'owner',
          email: 'owner@example.test',
          role: 'Owner',
          resourceGroupRoles: [],
          isDefault: true,
          revision: 1,
        },
      ])
    if (path.endsWith('/invitations')) return jsonResponse([])
    if (path.includes('/api/v1/resource-groups?'))
      return jsonResponse({
        items: groups,
        totalCount: groups.length,
        pageNumber: 1,
        pageSize: 200,
      })
    return requests.unhandled(url, init)
  })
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
        <MembersView />
      </AppContext.Provider>,
    )
    await new Promise((resolve) => setTimeout(resolve, 10))
  })
}
it('keeps the invitation draft and member actions when an access poll fails', async () => {
  let accessFails = false
  const answer = requests.fetch.getMockImplementation()!
  requests.fetch.mockImplementation((input, init) =>
    isAccessRequest(input)
      ? accessFails
        ? Promise.reject(new TypeError('Failed to fetch'))
        : jsonResponse(accessFor('alpha', 'Admin'))
      : answer(input, init),
  )
  let refetchAccess!: () => Promise<void>
  await act(async () => {
    root.render(
      <WithTenantAccess
        services={current}
        role="Admin"
        onRefetch={(refetch) => (refetchAccess = refetch)}
      >
        <MembersView />
      </WithTenantAccess>,
    )
    await new Promise((resolve) => setTimeout(resolve, 10))
  })
  const email = () => container.querySelector<HTMLInputElement>('input[type="email"]')
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
      email()!,
      'draft@example.test',
    )
    email()!.dispatchEvent(new Event('input', { bubbles: true }))
  })
  accessFails = true
  await act(async () => refetchAccess())
  expect(email()?.value).toBe('draft@example.test')
  expect(container.textContent).toContain('Invite member')
})

it('protects the last owner and allows only owners to offer the Owner role', async () => {
  await render()
  expect(container.textContent).toContain('Last owner')
  expect(
    [...container.querySelectorAll('button')].find((button) => button.textContent === 'Remove')
      ?.disabled,
  ).toBe(true)
  expect([...container.querySelectorAll('option')].some((option) => option.value === 'Owner')).toBe(
    true,
  )
  current = {
    ...current,
    tenant: {
      active: { ...current.tenant.active!, role: 'Admin' },
      others: [],
      openPageIn: () => {},
      can: canFor('Admin'),
    },
  }
  await render()
  expect([...container.querySelectorAll('option')].some((option) => option.value === 'Owner')).toBe(
    false,
  )
  expect(container.querySelector('button.button--danger')).toBeNull()
})
it('does not request private invitations for viewers and clears a former managers draft', async () => {
  await render()
  const input = container.querySelector('input')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
      input,
      'private@example.test',
    )
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
  requests.fetch.mockClear()
  current = {
    ...current,
    tenant: {
      active: { ...current.tenant.active!, role: 'Viewer' },
      others: [],
      openPageIn: () => {},
      can: canFor('Viewer'),
    },
  }
  await render()
  expect(container.querySelector('input')).toBeNull()
  expect(container.textContent).not.toContain('Invite member')
  expect(requests.fetch.mock.calls.some(([url]) => String(url).endsWith('/invitations'))).toBe(
    false,
  )
  current = {
    ...current,
    tenant: {
      active: { ...current.tenant.active!, role: 'Owner' },
      others: [],
      openPageIn: () => {},
      can: canFor('Owner'),
    },
  }
  await render()
  expect(container.querySelector('input')?.value).toBe('')
})
it('never shows another tenants late invitation response', async () => {
  const pending = deferred<Response>()
  const fallback = requests.fetch.getMockImplementation()!
  requests.fetch.mockImplementation((url, init) =>
    String(url) === 'api/api/v1/tenants/alpha/invitations' ? pending.promise : fallback(url, init),
  )
  await render()
  current = {
    ...current,
    api: { ...current.api, tenantId: 'beta' },
    tenant: {
      active: { id: 'beta', name: 'Beta', role: 'Owner', isDefault: false },
      others: [],
      openPageIn: () => {},
      can: canFor('Owner'),
    },
  }
  await render()
  await act(async () => {
    pending.resolve(
      new Response(
        JSON.stringify([
          {
            id: 'private',
            tenantId: 'alpha',
            email: 'alpha-private@example.test',
            role: 'Viewer',
            resourceGroupRoles: [],
            expiresAtUtc: '2030-01-01',
            status: 'Pending',
            deliveryStatus: 'Sent',
            revision: 1,
          },
        ]),
      ),
    )
    await Promise.resolve()
  })
  expect(container.textContent).not.toContain('alpha-private@example.test')
})

it('gives a platform administrator only the member controls of their tenant role', async () => {
  current = {
    ...current,
    auth: { ...current.auth, isPlatformAdmin: true },
    tenant: {
      active: { ...current.tenant.active!, role: 'Viewer' },
      others: [],
      openPageIn: () => {},
      can: canFor('Viewer'),
    },
  }
  await render()
  expect(container.textContent).toContain('owner@example.test')
  expect(container.querySelector('button.button--danger')).toBeNull()
  expect(container.querySelector('select')).toBeNull()
  expect(container.textContent).not.toContain('Invite member')
  expect(container.querySelector('input')).toBeNull()
})

it('rejects a rotated invitation at preflight even when its slot, role and status repeat', async () => {
  let reads = 0
  const fallback = requests.fetch.getMockImplementation()!
  requests.fetch.mockImplementation((url, init) => {
    if (String(url).endsWith('/invitations'))
      return jsonResponse([
        {
          id: 'slot',
          tenantId: 'alpha',
          email: 'invite@example.test',
          role: 'Viewer',
          resourceGroupRoles: [],
          revision: ++reads,
          status: 'Pending',
          deliveryStatus: 'Sent',
          expiresAtUtc: '2030-01-01',
        },
      ])
    return fallback(url, init)
  })
  await render()
  const resend = [...container.querySelectorAll('button')].find(
    (button) => button.textContent === 'Resend',
  )!
  await act(async () => {
    resend.click()
    await new Promise((resolve) => setTimeout(resolve, 10))
  })
  expect(container.textContent).toContain('This invitation changed. Review it before continuing.')
  expect(requests.fetch.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
})

it('sends the captured revision and shows a conflict when rotation races after preflight', async () => {
  const fallback = requests.fetch.getMockImplementation()!
  let sent: unknown
  requests.fetch.mockImplementation((url, init) => {
    if (String(url).endsWith('/invitations'))
      return jsonResponse([
        {
          id: 'slot',
          tenantId: 'alpha',
          email: 'invite@example.test',
          role: 'Viewer',
          resourceGroupRoles: [],
          revision: 3,
          status: 'Pending',
          deliveryStatus: 'Sent',
          expiresAtUtc: '2030-01-01',
        },
      ])
    if (String(url).endsWith('/invitations/slot/revoke')) {
      sent = JSON.parse(init!.body as string)
      return jsonResponse(
        {
          title: 'This invitation changed. Refresh and review it before continuing.',
          code: 'tenants.invitation.revision-conflict',
        },
        409,
      )
    }
    return fallback(url, init)
  })
  await render()
  const revoke = [...container.querySelectorAll('button')].find(
    (button) => button.textContent === 'Revoke',
  )!
  await act(async () => {
    revoke.click()
    await new Promise((resolve) => setTimeout(resolve, 10))
  })
  expect(sent).toEqual({ expectedRevision: 3 })
  expect(container.textContent).toContain('Refresh and review it before continuing.')
  expect(current.notifications.publish).not.toHaveBeenCalled()
})
