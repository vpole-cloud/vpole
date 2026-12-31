// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { AppShell } from '../../shell/AppShell'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { computeProfile, specialComputeProfile } from '../../test/computeProfile'
import { jsonResponse, strictFetch } from '../../test/http'
import { readyCluster } from '../../test/platformCluster'
import { clusterModule } from '../cluster/ClusterModule'
import { computeProfilesModule } from './ComputeProfilesModule'
import type { ComputeProfile, ComputeProfileUsage } from './types'

const registry = createAppRegistry([clusterModule, computeProfilesModule])
const root = '/api/v1/platform/compute-profiles'
const medium: ComputeProfile = {
  ...computeProfile,
  id: 'medium',
  technicalName: 'medium',
  displayName: 'Medium',
  isDefault: false,
  revision: 7,
}
const requests = strictFetch()
let container: HTMLDivElement
let reactRoot: Root
let profiles: ComputeProfile[]
let usage: ComputeProfileUsage
let clusters: unknown[]
/** The path of a read that fails. */
let failing: string
/** What the next write answers, and what the writes were. */
let answer: () => Promise<Response>
let writes: { method: string; url: string; body: unknown }[]

const problem = (status: number, code: string, extra = {}) =>
  jsonResponse({ status, code, title: 'Refused', ...extra }, status)

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  HTMLDialogElement.prototype.showModal ??= () => {}
  HTMLDialogElement.prototype.close ??= () => {}
  localStorage.clear()
  sessionStorage.clear()
  profiles = [computeProfile, medium]
  usage = { resources: 0, tenants: 0, deletedResources: 0 }
  clusters = [readyCluster]
  failing = ''
  answer = () => Promise.resolve(new Response(null, { status: 204 }))
  writes = []
  requests.reset()
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    // The platform role gives no access to a tenant, so no request may name one.
    expect(new Headers(init?.headers).has('X-Pole-Tenant-ID')).toBe(false)
    if (init?.method && init.method !== 'GET') {
      const body = init.body ? JSON.parse(String(init.body)) : undefined
      writes.push({ method: init.method, url: url.pathname + url.search, body })
      return answer()
    }
    if (failing === url.pathname) return problem(500, 'failed')
    if (url.pathname === '/api/v1/platform/deployment-targets') return jsonResponse(clusters)
    if (url.pathname === root)
      return jsonResponse({
        items: profiles.slice(0, Number(url.searchParams.get('pageSize'))),
        pageNumber: 1,
        pageSize: 20,
        totalCount: profiles.length,
      })
    if (url.pathname.endsWith('/usage')) return jsonResponse(usage)
    const profile = profiles.find(({ id }) => url.pathname === `${root}/${id}`)
    if (profile) return jsonResponse(profile)
    if (url.pathname.startsWith(`${root}/`)) return problem(404, 'not-found')
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', requests.fetch)
  container = document.createElement('div')
  document.body.append(container)
  reactRoot = createRoot(container)
})
afterEach(async () => {
  await act(async () => reactRoot.unmount())
  container.remove()
  vi.unstubAllGlobals()
  requests.verify()
})

const main = () => container.querySelector('main')!
const text = () => main().textContent
/** Each attempt renders what has arrived: a lazy page appears only after its `act` has ended. */
const until = (check: () => void) =>
  vi.waitFor(async () => {
    await act(async () => {})
    check()
  })
async function open(path: string, expected: string) {
  window.history.replaceState({}, '', `/admin/compute-profiles${path}`)
  await act(async () =>
    reactRoot.render(
      <AppShell
        registry={registry}
        auth={{ userId: 'root', isPlatformAdmin: true, logout: vi.fn() }}
        api={{ baseUrl: 'http://localhost', token: 'token' }}
        tenants={{
          items: [],
          activeTenant: null,
          activeTenantId: '',
          status: 'success',
          error: '',
          selectTenant: vi.fn(),
          none: { check: async () => [], failure: '' },
        }}
      />,
    ),
  )
  await until(() => expect(text()).toContain(expected))
}
const button = (label: string) =>
  [...container.querySelectorAll('button')].find((node) => node.textContent?.trim() === label)!
const press = (label: string) => act(async () => button(label).click())
const field = (label: string) => {
  const found = [...container.querySelectorAll('label')].find((node) =>
    (node.querySelector('.field__label') ?? node).textContent?.includes(label),
  )
  return found!.querySelector('input')!
}
const type = (label: string, value: string) =>
  act(async () => {
    const input = field(label)
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
const toggle = (label: string) => act(async () => field(label).click())
const openDeletion = async () => {
  await press('More actions')
  await act(async () =>
    [...container.querySelectorAll<HTMLElement>('[role=menuitem]')]
      .find((node) => node.textContent === 'Delete profile')!
      .click(),
  )
}
const dialog = () => container.querySelector('dialog')

it('lists the sizes with their state', async () => {
  profiles = [computeProfile, { ...medium, isEnabled: false }]
  await open('', 'Medium')
  const rows = [...main().querySelectorAll('tbody tr')].map((row) => row.textContent)
  expect(rows[0]).toContain('Standard · Default')
  expect(rows[0]).toContain('0.25 to 1 core')
  expect(rows[1]).toContain('Medium · Turned off')
})

it('offers a first profile in an empty catalog to an administrator without a tenant', async () => {
  profiles = []
  await open('', 'No compute profiles yet')
  expect(main().querySelector('a[href="/admin/compute-profiles/new"]')?.textContent).toBe(
    'New profile',
  )
})

/** The editable values of a profile as an update has to send them. */
const policy = (profile: ComputeProfile) => ({
  displayName: profile.displayName,
  description: profile.description,
  allowedResourceTypes: profile.allowedResourceTypes,
  tenantAccess: profile.tenantAccess,
  targetMappings: profile.targetMappings,
  isEnabled: profile.isEnabled,
  isDefault: profile.isDefault,
  revision: profile.revision,
})

it('saves only the edited value and sends the rest as it is stored', async () => {
  profiles[1] = specialComputeProfile
  await open('/special', '3 selected tenants')
  expect(text()).toContain('2 × example.com/gpu')
  expect(button('Save changes').disabled).toBe(true)
  await type('Name', 'Middle')
  answer = () => {
    profiles[1] = { ...specialComputeProfile, displayName: 'Middle', revision: 8 }
    return jsonResponse(profiles[1])
  }
  await press('Save changes')
  expect(writes).toEqual([
    {
      method: 'PUT',
      url: `${root}/special`,
      body: { ...policy(specialComputeProfile), displayName: 'Middle' },
    },
  ])
  expect(main().querySelector('h1')?.textContent).toBe('Middle')
  expect(button('Save changes').disabled).toBe(true)
})

it('keeps the edit when somebody else saved first, and shows their values', async () => {
  await open('/medium', 'Settings')
  await type('Name', 'Middle')
  answer = () => {
    profiles[1] = { ...medium, description: 'Changed by somebody else', revision: 8 }
    return problem(409, 'compute-profiles.revision-conflict')
  }
  await press('Save changes')
  await until(() => expect(field('Description').value).toContain('somebody else'))
  expect(text()).toContain('Somebody changed this profile meanwhile.')
  expect(field('Name').value).toBe('Middle')
  answer = () => jsonResponse({ ...profiles[1], displayName: 'Middle', revision: 9 })
  await press('Save changes')
  expect(writes[1].body).toMatchObject({
    displayName: 'Middle',
    description: 'Changed by somebody else',
    revision: 8,
  })
})

it('asks about a value that somebody else changed too, before it replaces it', async () => {
  await open('/medium', 'Settings')
  await type('Name', 'Middle')
  answer = () => {
    profiles[1] = { ...medium, displayName: 'Theirs', revision: 8 }
    return Promise.resolve(problem(409, 'compute-profiles.revision-conflict'))
  }
  await press('Save changes')
  await until(() =>
    expect(text()).toContain('Somebody changed the name to “Theirs” while you edited it.'),
  )
  await press('Save changes')
  expect(writes).toHaveLength(1)
  expect(document.activeElement).toBe(button('Use the new value'))
  await press('Keep mine')
  answer = () =>
    Promise.resolve(jsonResponse({ ...profiles[1], displayName: 'Middle', revision: 9 }))
  await press('Save changes')
  expect(writes[1].body).toMatchObject({ displayName: 'Middle', revision: 8 })
})

it('has no change when the types are only chosen in another order', async () => {
  await open('/medium', 'Settings')
  await toggle('Web services')
  expect(button('Save changes').disabled).toBe(false)
  await toggle('Web services')
  expect(button('Save changes').disabled).toBe(true)
})

it('does not let the default profile be turned off or deleted', async () => {
  await open('/standard', 'The default profile cannot be turned off.')
  expect(field('People can choose this profile').disabled).toBe(true)
  expect(field('Default profile').disabled).toBe(true)
  await openDeletion()
  expect(dialog()?.textContent).toContain('Standard cannot be deleted')
  expect(dialog()?.textContent).toContain('Make another profile the default first.')
  expect(button('Turn off')).toBeUndefined()
  expect(writes).toEqual([])
})

it('names the profile that a new default replaces', async () => {
  await open('/medium', 'This one would replace “Standard”.')
  await toggle('People can choose this profile')
  expect(field('Default profile').disabled).toBe(true)
})

it('deletes an unused profile with its revision and returns to the list', async () => {
  await open('/medium', 'Nothing uses it.')
  await openDeletion()
  expect(dialog()?.textContent).toContain('Delete Medium?')
  answer = () => {
    profiles = [computeProfile]
    return Promise.resolve(new Response(null, { status: 204 }))
  }
  await press('Delete profile')
  expect(writes).toEqual([{ method: 'DELETE', url: `${root}/medium?revision=7`, body: undefined }])
  await until(() => expect(window.location.pathname).toBe('/admin/compute-profiles'))
})

it('says why a used profile stays, and turns off the stored one instead', async () => {
  usage = { resources: 12, tenants: 3, deletedResources: 2 }
  profiles[1] = specialComputeProfile
  await open('/special', '12 resources in 3 tenants use it.')
  await type('Name', 'Draft')
  await openDeletion()
  expect(dialog()?.textContent).toContain('2 of them are deleted but still kept.')
  expect(button('Delete profile')).toBeUndefined()
  answer = () => {
    profiles[1] = { ...specialComputeProfile, isEnabled: false, revision: 8 }
    return jsonResponse(profiles[1])
  }
  await press('Turn off')
  // The unsaved name is not part of it, and is still in the form.
  expect(writes).toEqual([
    {
      method: 'PUT',
      url: `${root}/special`,
      body: { ...policy(specialComputeProfile), isEnabled: false },
    },
  ])
  expect(dialog()).toBeNull()
  expect(field('Name').value).toBe('Draft')
})

it('explains a refusal that came because something started to use the profile meanwhile', async () => {
  await open('/medium', 'Nothing uses it.')
  await openDeletion()
  answer = () => {
    usage = { resources: 1, tenants: 1, deletedResources: 0 }
    return problem(409, 'resource-deployments.compute-profile-referenced')
  }
  await press('Delete profile')
  await until(() => expect(dialog()?.textContent).toContain('1 resource in 1 tenant uses it.'))
  expect(dialog()?.textContent).toContain('Medium cannot be deleted')
})

it('creates a profile from the values of another one and opens it', async () => {
  await open('/new?from=medium', 'Size of one instance')
  expect(field('CPU reserved').value).toBe('0.25')
  await type('Name', 'Medium plus')
  expect(field('Technical name').value).toBe('medium-plus')
  await type('Memory maximum', '128')
  expect(text()).toContain('The maximum cannot be less than the reserved memory.')
  expect(button('Create profile').disabled).toBe(true)
  await type('Memory maximum', '2048')
  answer = () => problem(409, 'compute-profiles.technical-name-conflict')
  await press('Create profile')
  expect(text()).toContain('Another profile has this technical name.')
  answer = () => {
    profiles.push({ ...medium, id: 'plus', displayName: 'Medium plus' })
    return jsonResponse(profiles[2], 201)
  }
  await type('Technical name', 'plus')
  await press('Create profile')
  expect(writes[1]).toMatchObject({
    method: 'POST',
    url: root,
    body: {
      technicalName: 'plus',
      displayName: 'Medium plus',
      resources: {
        requests: { cpuMillis: 250, memoryMi: 256 },
        limits: { cpuMillis: 1000, memoryMi: 2048 },
      },
    },
  })
  await until(() => expect(window.location.pathname).toBe('/admin/compute-profiles/plus'))
})

it('says what a copy takes over from a profile for selected tenants', async () => {
  profiles[1] = specialComputeProfile
  await open('/new?from=special', '3 selected tenants, as in “Special”')
  expect(text()).toContain('Also the same as in “Special”: the processor (ARM64)')
  await type('Name', 'Copy')
  answer = () => jsonResponse({ ...specialComputeProfile, id: 'copy' }, 201)
  await press('Create profile')
  const { architecture, extendedResources, tenantAccess, targetMappings } = specialComputeProfile
  expect(writes[0].body).toMatchObject({
    architecture,
    extendedResources,
    tenantAccess,
    targetMappings,
  })
})

it('keeps the typed values of a copy whose source is gone when the catalog is read again', async () => {
  await open('/new?from=gone', 'The profile to copy was not found')
  await type('Name', 'Copy')
  await type('CPU reserved', '2')
  await type('CPU maximum', '2')
  await type('Memory reserved', '512')
  await type('Memory maximum', '512')
  answer = () => problem(409, 'compute-profiles.technical-name-conflict')
  // The refusal reads everything again, and so does a browser tab that comes back into view.
  await press('Create profile')
  await until(() => expect(text()).toContain('Another profile has this technical name.'))
  for (const state of ['hidden', 'visible']) {
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue(state as DocumentVisibilityState)
    await act(async () => void document.dispatchEvent(new Event('visibilitychange')))
  }
  await until(() => expect(field('CPU reserved').value).toBe('2'))
  expect(field('Name').value).toBe('Copy')
  expect(text()).toContain('Another profile has this technical name.')
  vi.restoreAllMocks()
})

it('does not open an empty form when the profile to copy could not be read', async () => {
  failing = `${root}/medium`
  await open('/new?from=medium', 'Unable to load the values of the other profile.')
  expect(main().querySelector('form')).toBeNull()
  failing = ''
  await press('Try again')
  await until(() => expect(field('CPU reserved').value).toBe('0.25'))
})

it('does not claim that there is no default profile when the catalog could not be read', async () => {
  failing = root
  await open('/medium', 'vPole could not load the current one, which this one would replace.')
  expect(text()).not.toContain('There is none yet.')
})

it('lets a mark as the default be taken back after the profile was turned off', async () => {
  usage = { resources: 1, tenants: 1, deletedResources: 0 }
  await open('/medium', '1 resource in 1 tenant uses it.')
  await toggle('Default profile')
  await openDeletion()
  answer = () => {
    profiles[1] = { ...medium, isEnabled: false, revision: 8 }
    return jsonResponse(profiles[1])
  }
  await press('Turn off')
  await toggle('Default profile')
  expect(field('Default profile').checked).toBe(false)
  expect(field('People can choose this profile').disabled).toBe(false)
})

it('turns the form off while the cluster takes no new profile', async () => {
  clusters = [
    {
      ...readyCluster,
      networkPolicy: {
        ...readyCluster.networkPolicy,
        enforcement: 'Unsupported',
        readiness: 'EnforcementRequired',
      },
    },
  ]
  await open('/new', 'You cannot create a compute profile yet')
  expect(
    [...main().querySelectorAll('a')]
      .find((node) => node.textContent === 'Open network isolation')
      ?.getAttribute('href'),
  ).toBe('/admin/cluster/network-isolation')
  expect(field('Name').matches(':disabled')).toBe(true)
  expect(button('Create profile').disabled).toBe(true)
})

it('says that an address names no profile', async () => {
  await open('/gone', 'This compute profile was not found')
  expect(main().querySelector('section a')?.getAttribute('href')).toBe('/admin/compute-profiles')
})
