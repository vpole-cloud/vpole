// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createTestApp } from '../../test/TestApp'
import { deferred, jsonResponse, strictFetch } from '../../test/http'
import { restartSignIn } from '../../auth/signInNavigation'
import { InvitationPage } from './InvitationPage'

const identity = vi.hoisted(() => ({
  authenticated: false,
  subject: 'recipient',
  token: 'bearer',
  tokenParsed: { email: 'invited@example.test', email_verified: true } as Record<string, unknown>,
  login: vi.fn(),
  logout: vi.fn(),
}))
vi.mock('@react-keycloak/web', () => ({
  useKeycloak: () => ({ initialized: true, keycloak: identity }),
}))
vi.mock('../../auth/signInNavigation', () => ({ restartSignIn: vi.fn() }))
const requests = strictFetch()
let root: Root
let container: HTMLDivElement
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  window.history.replaceState(null, '', '/invitations#token=private-invitation-capability')
  sessionStorage.clear()
  localStorage.clear()
  identity.authenticated = false
  identity.tokenParsed = { email: 'invited@example.test', email_verified: true }
  vi.clearAllMocks()
  requests.reset()
  vi.stubGlobal('fetch', requests.fetch)
  vi.stubEnv('VITE_API_BASE_URL', 'api')
  ;({ root, container } = createTestApp())
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
  vi.unstubAllEnvs()
})
const buttons = () => [...container.querySelectorAll('button')].map((item) => item.textContent)
const click = (label: string) =>
  act(async () =>
    [...container.querySelectorAll('button')].find((item) => item.textContent === label)!.click(),
  )
it.each(['server', 'network'])(
  'recovers from a temporary %s preview failure using the original in-memory capability',
  async (failure) => {
    let attempts = 0
    requests.fetch.mockImplementation((url, init) => {
      if (String(url) !== 'api/api/v1/tenant-invitations/preview')
        return requests.unhandled(url, init)
      expect(JSON.parse(init!.body as string).token).toBe('private-invitation-capability')
      if (++attempts === 1)
        return failure === 'server'
          ? jsonResponse({ title: 'Temporarily unavailable' }, 500)
          : Promise.reject(new TypeError('Network unavailable'))
      return jsonResponse({
        tenantName: 'Recovered tenant',
        email: 'invited@example.test',
        role: 'Viewer',
        resourceGroupRoles: [],
        expiresAtUtc: '2030-01-01',
      })
    })
    await act(async () => root.render(<InvitationPage />))
    expect(container.textContent).toContain('Unable to load the invitation')
    expect(container.textContent).not.toContain('has expired')
    const retry = [...container.querySelectorAll('button')].find(
      (button) => button.textContent === 'Try again',
    )!
    retry.focus()
    await act(async () => retry.click())
    expect(container.textContent).toContain('Recovered tenant')
    // Focus moves to the page that replaced the button, so a screen reader reads it.
    expect(document.activeElement).toBe(container.querySelector('main'))
    expect(container.textContent).not.toContain('Unable to load')
    expect(attempts).toBe(2)
  },
)
it('shows permanent unavailability only for the authoritative 410 outcome', async () => {
  requests.fetch.mockResolvedValue(
    new Response(JSON.stringify({ title: 'Invitation unavailable' }), { status: 410 }),
  )
  await act(async () => root.render(<InvitationPage />))
  expect(container.textContent).toContain('has expired, was revoked')
  expect(buttons()).toEqual([])
  expect(container.querySelector('a')?.getAttribute('href')).toBe('/')
})

const preview = (name: string) => ({
  tenantName: name,
  email: 'invited@example.test',
  role: 'Viewer',
  resourceGroupRoles: [],
  expiresAtUtc: '2030-01-01',
})
async function openNewInvitation() {
  await act(async () => {
    window.history.replaceState(null, '', '/invitations#token=new-private-capability')
    window.dispatchEvent(new HashChangeEvent('hashchange'))
  })
  expect(window.location.hash).toBe('')
  expect(sessionStorage.getItem('pole.invitation.login-handoff')).toBeNull()
}
it.each(['old-first', 'new-first'])(
  'fences same-document preview responses in %s order despite ignored abort',
  async (order) => {
    const old = deferred<Response>(),
      current = deferred<Response>()
    let oldSignal: AbortSignal | undefined
    requests.fetch.mockImplementation((url, init) => {
      if (!String(url).endsWith('/preview')) return requests.unhandled(url, init)
      if (JSON.parse(init!.body as string).token === 'private-invitation-capability') {
        oldSignal = init!.signal as AbortSignal
        return old.promise
      }
      return current.promise
    })
    await act(async () => root.render(<InvitationPage />))
    await openNewInvitation()
    expect(oldSignal!.aborted).toBe(true)
    if (order === 'old-first') {
      await act(async () => old.resolve(await jsonResponse(preview('Old private tenant'))))
      expect(container.textContent).toContain('Loading invitation')
      await act(async () => current.resolve(await jsonResponse(preview('Current tenant'))))
    } else {
      await act(async () => current.resolve(await jsonResponse(preview('Current tenant'))))
      await act(async () => old.resolve(await jsonResponse(preview('Old private tenant'))))
    }
    expect(container.textContent).toContain('Current tenant')
    expect(container.textContent).not.toContain('Old private tenant')
  },
)
it('fences obsolete acceptance effects and sends the new capability after hashchange', async () => {
  identity.authenticated = true
  const accepted = deferred<Response>()
  const tokens: string[] = []
  requests.fetch.mockImplementation((url, init) => {
    const token = JSON.parse(init!.body as string).token as string
    if (String(url).endsWith('/preview'))
      return jsonResponse(preview(token === 'private-invitation-capability' ? 'Old' : 'Current'))
    if (String(url).endsWith('/accept')) {
      tokens.push(token)
      return token === 'private-invitation-capability'
        ? accepted.promise
        : jsonResponse({ title: 'Current invitation requires review' }, 409)
    }
    return requests.unhandled(url, init)
  })
  await act(async () => root.render(<InvitationPage />))
  const accept = async () => {
    const button = [...container.querySelectorAll('button')].find(
      (item) => item.textContent === 'Accept invitation',
    )!
    await act(async () => button.click())
  }
  await accept()
  await openNewInvitation()
  await act(async () =>
    accepted.resolve(
      await jsonResponse({ tenantId: 'obsolete-tenant', defaultTenantId: 'obsolete-tenant' }),
    ),
  )
  expect(localStorage.getItem('pole.activeTenantId')).toBeNull()
  expect(container.textContent).toContain('Current')
  await accept()
  expect(tokens).toEqual(['private-invitation-capability', 'new-private-capability'])
  expect(container.textContent).toContain('Current invitation requires review')
})
it('opens the console in the tenant that was joined, whatever other tabs use', async () => {
  identity.authenticated = true
  localStorage.setItem('pole.activeTenantId', 'tenant-of-another-tab')
  requests.fetch.mockImplementation((url, init) =>
    String(url).endsWith('/preview')
      ? jsonResponse(preview('Joined tenant'))
      : String(url).endsWith('/accept')
        ? jsonResponse({ tenantId: 'joined-tenant' })
        : requests.unhandled(url, init),
  )
  // jsdom reports the page load that follows as not implemented.
  const report = vi.spyOn(console, 'error').mockImplementation(() => {})
  await act(async () => root.render(<InvitationPage />))
  await act(async () =>
    [...container.querySelectorAll('button')]
      .find((item) => item.textContent === 'Accept invitation')!
      .click(),
  )
  expect(sessionStorage.getItem('pole.tabTenant.recipient')).toBe('joined-tenant')
  expect(localStorage.getItem('pole.activeTenantId')).toBe('tenant-of-another-tab')
  report.mockRestore()
})
it('retains new setup state when obsolete onboarding completes despite ignored abort', async () => {
  const old = deferred<Response>()
  requests.fetch.mockImplementation((url, init) => {
    const token = JSON.parse(init!.body as string).token as string
    if (String(url).endsWith('/preview'))
      return jsonResponse(preview(token === 'private-invitation-capability' ? 'Old' : 'Current'))
    if (String(url).endsWith('/onboarding'))
      return token === 'private-invitation-capability'
        ? old.promise
        : jsonResponse({ setupEmailSent: true })
    return requests.unhandled(url, init)
  })
  await act(async () => root.render(<InvitationPage />))
  const setup = async () => {
    const button = [...container.querySelectorAll('button')].find(
      (item) => item.textContent === 'Set up account or verify email',
    )!
    await act(async () => button.click())
  }
  await setup()
  await openNewInvitation()
  await setup()
  await act(async () => old.resolve(await jsonResponse({ setupEmailSent: false })))
  expect(container.textContent).toContain('Check your email to finish account setup')
  expect(container.textContent).not.toContain('Your account is ready.')
})
it('names every group that the invitation opens', async () => {
  requests.fetch.mockImplementation(() =>
    jsonResponse({
      ...preview('Group tenant'),
      role: null,
      resourceGroupRoles: [
        { resourceGroupName: 'alpha', role: 'Member' },
        { resourceGroupName: 'beta', role: 'Viewer' },
      ],
    }),
  )
  await act(async () => root.render(<InvitationPage />))
  expect(container.querySelector('h1')?.textContent).toBe('Join Group tenant')
  expect(
    [...container.querySelectorAll('[aria-label="Roles"] li')].map((item) => item.textContent),
  ).toEqual(['Member in the group alpha', 'Viewer in the group beta'])
})

describe('the next step', () => {
  beforeEach(() => {
    requests.fetch.mockImplementation((url, init) =>
      String(url).endsWith('/preview')
        ? jsonResponse(preview('Alpha'))
        : requests.unhandled(url, init),
    )
  })

  it.each([
    [
      'without a session',
      { authenticated: false },
      ['Sign in', 'Set up account or verify email'],
      'This invitation is for invited@example.test.',
    ],
    [
      'with the invited email',
      { tokenParsed: { email: 'Invited@Example.test', email_verified: true } },
      ['Accept invitation', 'Use another account'],
      'Signed in as Invited@Example.test.',
    ],
    [
      'with an email that is not verified',
      { tokenParsed: { email: 'invited@example.test', email_verified: false } },
      ['Set up account or verify email', 'Use another account'],
      'This invitation is for invited@example.test. You are signed in as invited@example.test, but this email is not verified yet.',
    ],
    [
      'with another email',
      { tokenParsed: { email: 'ada@example.test', email_verified: true } },
      ['Use another account'],
      'This invitation is for invited@example.test. You are signed in as ada@example.test.',
    ],
    [
      'with an account without an email',
      { tokenParsed: {} },
      ['Use another account'],
      'This invitation is for invited@example.test. You are signed in as an account without an email.',
    ],
  ])('%s', async (_, account, expected, text) => {
    Object.assign(identity, { authenticated: true, ...account })
    await act(async () => root.render(<InvitationPage />))
    expect(buttons()).toEqual(expected)
    expect(container.textContent).toContain(text)
    expect(container.textContent).toContain('Viewer in the whole tenant')
    expect(container.textContent).toContain('The invitation expires on ')
  })

  it('switches the account with the invitation kept for the return', async () => {
    identity.authenticated = true
    identity.tokenParsed = { email: 'ada@example.test', email_verified: true }
    await act(async () => root.render(<InvitationPage />))
    await click('Use another account')
    expect(identity.logout).toHaveBeenCalledWith({
      redirectUri: `${window.location.origin}/invitations`,
    })
    expect(sessionStorage.getItem('pole.invitation.login-handoff')).toBe(
      'private-invitation-capability',
    )
  })

  it('tries sign-in again with the invitation kept for the reload', async () => {
    await act(async () => root.render(<InvitationPage signInUnavailable />))
    expect(container.querySelector('[role="alert"]')?.textContent).toContain(
      'Sign-in is unavailable',
    )
    expect(buttons()).toEqual(['Try again'])
    sessionStorage.clear()
    await click('Try again')
    expect(sessionStorage.getItem('pole.invitation.login-handoff')).toBe(
      'private-invitation-capability',
    )
    expect(restartSignIn).toHaveBeenCalledTimes(1)
  })

  it('asks for the email link instead of losing the invitation when storage is blocked', async () => {
    await act(async () => root.render(<InvitationPage signInUnavailable />))
    sessionStorage.clear()
    const blocked = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('Blocked', 'SecurityError')
    })
    await click('Try again')
    blocked.mockRestore()
    expect(restartSignIn).not.toHaveBeenCalled()
    expect(container.textContent).toContain('Open the link in your invitation email again.')
    expect(container.querySelector('h1')?.textContent).toBe('Join Alpha')
  })
})

it('asks for the email link when the page opens without an invitation', async () => {
  window.history.replaceState(null, '', '/invitations#token=')
  await act(async () => root.render(<InvitationPage />))
  expect(container.textContent).toContain('Open the link in your vPole invitation email')
  expect(container.querySelector('a')?.getAttribute('href')).toBe('/')
})
