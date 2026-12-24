// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { AppContext } from '../../shell/AppContext'
import type { AppServices } from '../../shell/contracts'
import { createTestApp } from '../../test/TestApp'
import { deferred, strictFetch } from '../../test/http'
import { BackupsView } from './BackupsView'
import { WithTenantAccess } from '../../test/tenantAccess'
import { isAccessRequest } from '../../test/tenantAccessFetch'
import { accessFor, canFor } from '../../test/permissionCatalog'
import { accessAllows } from '../../shell/permissions'

const requests = strictFetch()
let app: ReturnType<typeof createTestApp>
let unavailable = false
let retired = false
let policyRevision = 1
let nextScheduledAt: string | null = null
let submittedRevision: number | undefined
let nextCatalogRead: Promise<Response> | null = null
let restoreAttempts: Record<string, unknown>[] = []
let rejectNextRestore = false
let failArchiveRefresh = false
let failRefreshAfterRestore = false
let pagedHistory = false
const small = {
  id: 'small',
  displayName: 'Small',
  resources: { requests: { cpuMillis: 250, memoryMi: 256 } },
}
const large = {
  id: 'large',
  displayName: 'Large',
  resources: { requests: { cpuMillis: 2000, memoryMi: 4096 } },
}
const disk = { id: 'disk', displayName: 'Disk', mediaType: 'SSD', performanceTier: 'Standard' }
const bulk = { id: 'bulk', displayName: 'Bulk', mediaType: 'HDD', performanceTier: 'Bulk' }
let availableCompute: unknown[] | null = [small, large]
let availableStorage: unknown[] | null = [disk, bulk]
const services = (tenantId: string, role: 'Owner' | 'Admin' | 'Member' = 'Owner'): AppServices => ({
  api: { baseUrl: 'https://api.test', tenantId, token: 'current' },
  auth: {
    userId: 'user',
    isPlatformAdmin: false,
    logout: () => {},
  },
  tenant: {
    active: { id: tenantId, name: tenantId, role, isDefault: false },
    others: [],
    openPageIn: () => {},
    can: canFor(role),
  },
  navigation: {
    viewId: 'backups',
    route: { kind: 'list', viewId: 'backups' },
    href: () => '',
    search: '',
    setSearch: () => {},
    goTo: () => {},
    openResource: () => {},
    resourceHref: () => '/',
    registerUnsavedChanges: () => () => {},
  },
  theme: { value: 'light', set: () => {} },
  notifications: { publish: () => {} },
  resourceTypes: [],
})

beforeEach(() => {
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: {
      configurable: true,
      value() {
        this.open = true
      },
    },
    close: {
      configurable: true,
      value() {
        this.open = false
      },
    },
  })
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  unavailable = false
  retired = false
  policyRevision = 1
  nextScheduledAt = null
  submittedRevision = undefined
  nextCatalogRead = null
  restoreAttempts = []
  rejectNextRestore = false
  failArchiveRefresh = false
  failRefreshAfterRestore = false
  pagedHistory = false
  availableCompute = [small, large]
  availableStorage = [disk, bulk]
  app = createTestApp()
  requests.reset()
  vi.stubGlobal('fetch', requests.fetch)
  requests.fetch.mockImplementation((input, init) => {
    const path = new URL(String(input)).pathname
    if (path === '/api/v1/backups/policies/policy' && init?.method === 'PUT') {
      submittedRevision = JSON.parse(String(init.body)).expectedRevision
      return Promise.resolve(Response.json({ id: 'policy', revision: 3 }))
    }
    if (path === '/api/v1/backups/operations') {
      const older = new URL(String(input)).searchParams.get('after')
      return Promise.resolve(
        Response.json(
          pagedHistory
            ? {
                items: [
                  {
                    id: older ? 'old-operation' : 'new-operation',
                    archiveId: 'archive',
                    kind: 'Backup',
                    state: 'Succeeded',
                    createdAt: '2026-11-13T00:00:00Z',
                  },
                ],
                nextCursor: older ? null : 'opaque-older-page',
              }
            : { items: [], nextCursor: null },
        ),
      )
    }
    if (path === '/api/v1/backups/policies')
      return Promise.resolve(
        Response.json([
          {
            id: 'policy',
            archiveId: 'archive',
            resourceGroupId: 'orders-group',
            name: 'nightly',
            revision: policyRevision,
            appliedRevision: policyRevision,
            nextScheduledAt,
            deleting: false,
            resourceType: 'pole/postgresql',
            resourceId: 'cluster',
            destinationId: 'destination',
            schedule: policyRevision === 1 ? '0 2 * * *' : '0 4 * * *',
            suspended: false,
            retentionDays: 30,
          },
        ]),
      )
    if (path === '/api/v1/compute-profiles/available' || path === '/api/v1/storage-profiles') {
      const query = new URL(String(input)).searchParams
      expect([query.get('deploymentTargetId'), query.get('resourceType')]).toEqual([
        'target',
        'pole/postgresql',
      ])
      const profiles = path.endsWith('/available') ? availableCompute : availableStorage
      return Promise.resolve(
        profiles
          ? Response.json(profiles)
          : new Response('{"title":"Profiles unavailable"}', { status: 503 }),
      )
    }
    if (path === '/api/v1/secrets/')
      return Promise.resolve(Response.json({ items: [], nextCursor: null }))
    if (path === '/api/v1/postgres/')
      return Promise.resolve(Response.json({ items: [], totalCount: 0 }))
    if (path === '/api/v1/backups/archives/archive/restores' && init?.method === 'POST') {
      restoreAttempts.push(JSON.parse(String(init.body)))
      if (rejectNextRestore) {
        rejectNextRestore = false
        return Promise.reject(new TypeError('Connection interrupted'))
      }
      failArchiveRefresh = failRefreshAfterRestore
      return Promise.resolve(
        Response.json({ id: 'restore-operation', kind: 'Restore', state: 'Pending' }),
      )
    }
    if (path === '/api/v1/backups/archives' && failArchiveRefresh)
      return Promise.resolve(
        new Response('{"title":"Archive refresh unavailable"}', { status: 503 }),
      )
    if (path === '/api/v1/backups/archives')
      return Promise.resolve(
        Response.json([
          {
            id: 'archive',
            resourceGroupId: 'orders-group',
            resourceType: 'pole/postgresql',
            resourceName: 'orders',
            serverName: 'pg-orders',
            active: !retired,
            supportsPointInTimeRecovery: true,
            deploymentTargetId: 'target',
            computeProfile: { id: 'small', name: 'Small', cpuMillis: 250, memoryMi: 256 },
            storageProfile: {
              id: 'disk',
              name: 'Disk',
              mediaType: 'SSD',
              performanceTier: 'Standard',
            },
          },
        ]),
      )
    if (path === '/api/v1/backups/archives/archive/backups' && nextCatalogRead) {
      const pending = nextCatalogRead
      nextCatalogRead = null
      return pending
    }
    if (path === '/api/v1/backups/archives/archive/backups')
      return Promise.resolve(
        unavailable
          ? new Response('{"title":"Catalog unavailable"}', { status: 503 })
          : Response.json([{ backupId: 'older', completedAt: '2026-11-12T02:00:00Z' }]),
      )
    if (
      [
        '/api/v1/backups/destinations',
        '/api/v1/backups/policies',
        '/api/v1/backups/operations',
      ].includes(path)
    )
      return Promise.resolve(
        Response.json(
          path.endsWith('/destinations')
            ? [{ id: 'destination', name: 'storage', revision: 1 }]
            : [],
        ),
      )
    return requests.unhandled(input, init)
  })
})
afterEach(async () => {
  await act(async () => app.root.unmount())
  app.container.remove()
  requests.verify()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})
async function render(tenantId = 'alpha', role: 'Owner' | 'Admin' | 'Member' = 'Owner') {
  await act(async () =>
    app.root.render(
      <AppContext.Provider value={services(tenantId, role)}>
        <BackupsView />
      </AppContext.Provider>,
    ),
  )
}
async function selectArchive() {
  await act(async () => {
    const select = app.container.querySelector('select')!
    select.value = 'archive'
    select.dispatchEvent(new Event('change', { bubbles: true }))
  })
}

it('keeps its actions and an open policy draft when an access poll fails', async () => {
  let accessFails = false
  const answer = requests.fetch.getMockImplementation()!
  requests.fetch.mockImplementation((input, init) =>
    isAccessRequest(input)
      ? accessFails
        ? Promise.reject(new TypeError('Failed to fetch'))
        : Promise.resolve(Response.json(accessFor('alpha', 'Owner')))
      : answer(input, init),
  )
  let refetchAccess!: () => Promise<void>
  await act(async () =>
    app.root.render(
      <WithTenantAccess
        services={services('alpha')}
        role="Owner"
        onRefetch={(refetch) => (refetchAccess = refetch)}
      >
        <BackupsView />
      </WithTenantAccess>,
    ),
  )
  await act(async () => new Promise((resolve) => setTimeout(resolve, 10)))
  await act(async () =>
    [...app.container.querySelectorAll('button')]
      .find((item) => item.textContent === 'Edit')!
      .click(),
  )
  await act(async () => {
    const field = app.container.querySelector('input[value="0 2 * * *"]')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
      field,
      '0 3 * * *',
    )
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
  accessFails = true
  await act(async () => refetchAccess())
  expect(app.container.querySelector('input[value="0 3 * * *"]')).not.toBeNull()
  expect(
    [...app.container.querySelectorAll('button')].some((item) => item.textContent === 'Delete'),
  ).toBe(true)
})

it('keeps the draft revision when refreshed metadata reopens the same policy', async () => {
  await render()
  const click = async (label: string) =>
    act(async () => {
      ;[...app.container.querySelectorAll('button')]
        .find((item) => item.textContent === label)!
        .click()
    })
  await click('Edit')
  await act(async () => {
    const field = app.container.querySelector('input[value="0 2 * * *"]')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
      field,
      '0 3 * * *',
    )
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
  policyRevision = 2
  await click('Refresh')
  await click('Edit')
  await act(async () => {
    app.container
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
  })
  expect(submittedRevision).toBeUndefined()
  expect(app.container.textContent).toContain('This policy changed on the server')
  await click('Reapply my changes')
  await act(async () => {
    app.container
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
  })
  expect(submittedRevision).toBe(2)
})

it('clears selected archive and restore fields on a tenant switch', async () => {
  await render()
  await selectArchive()
  expect(app.container.textContent).toContain('older')
  expect(app.container.textContent).toContain('Restore to chosen time')
  await render('beta')
  expect(app.container.querySelector('select')!.value).toBe('')
  expect(app.container.textContent).not.toContain('older')
  expect(app.container.querySelector('input[type="datetime-local"]')).toBeNull()
})

it('offers restore and archive forgetting to an Admin and not to a Member', async () => {
  retired = true
  await render('alpha', 'Member')
  await selectArchive()
  const labels = () => [...app.container.querySelectorAll('button')].map((item) => item.textContent)
  expect(app.container.textContent).toContain('older')
  expect(app.container.textContent).not.toContain('Restore to chosen time')
  expect(labels()).not.toContain('Restore')
  expect(labels()).not.toContain('Forget retired archive')
  expect(labels()).toContain('Edit')
  await render('alpha', 'Admin')
  await selectArchive()
  expect(app.container.textContent).toContain('Restore to chosen time')
  expect(labels()).toContain('Forget retired archive')
})

it('offers row actions from the role in the row resource group', async () => {
  retired = true
  const inGroup = (group: string): AppServices => {
    const viewer = accessFor('alpha', 'Viewer')
    const admin = accessFor('alpha', 'Admin')
    const access = {
      ...viewer,
      resourceGroups: {
        all: viewer.resourceGroups.all,
        groups: { [group]: admin.resourceGroups.all },
      },
    }
    return {
      ...services('alpha', 'Member'),
      tenant: {
        active: { id: 'alpha', name: 'alpha', role: 'Member', isDefault: false },
        others: [],
        openPageIn: () => {},
        can: (permission, context) => accessAllows(access, permission, context),
      },
    }
  }
  const labels = () => [...app.container.querySelectorAll('button')].map((item) => item.textContent)
  const show = async (value: AppServices) => {
    await act(async () =>
      app.root.render(
        <AppContext.Provider value={value}>
          <BackupsView />
        </AppContext.Provider>,
      ),
    )
    await selectArchive()
  }

  await show(inGroup('another-group'))
  expect(labels()).not.toContain('Edit')
  expect(labels()).not.toContain('Forget retired archive')
  expect(app.container.textContent).not.toContain('Restore to chosen time')

  await show(inGroup('orders-group'))
  expect(labels()).toContain('Edit')
  expect(labels()).toContain('Forget retired archive')
  expect(app.container.textContent).toContain('Restore to chosen time')
  // Creating is offered too: the form lists only the resources of groups that grant it.
  expect(labels()).toContain('Add policy')
})

it('shows a catalog access failure and disables restoring a previously loaded copy', async () => {
  await render()
  await selectArchive()
  unavailable = true
  await act(async () =>
    [...app.container.querySelectorAll('button')]
      .find((item) => item.textContent === 'Refresh backup list')!
      .click(),
  )
  expect(app.container.textContent).toContain('Catalog unavailable')
  expect(
    [...app.container.querySelectorAll('button')].find((item) => item.textContent === 'Restore')!
      .disabled,
  ).toBe(true)
})

it('clears an admin confirmation when the same tenant loses the forget permission', async () => {
  retired = true
  await render()
  await selectArchive()
  await act(async () =>
    [...app.container.querySelectorAll('button')]
      .find((item) => item.textContent === 'Forget retired archive')!
      .click(),
  )
  expect(app.container.querySelector('dialog')).not.toBeNull()
  await render('alpha', 'Member')
  expect(app.container.querySelector('dialog')).toBeNull()
  expect(app.container.querySelector('select')!.value).toBe('')
  expect(requests.fetch.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)
})

it('guards switching away from a dirty policy and preserves its draft when discard is canceled', async () => {
  await render()
  const click = async (label: string) =>
    act(async () => {
      ;[...app.container.querySelectorAll('button')]
        .find((item) => item.textContent === label)!
        .click()
    })
  await click('Edit')
  await act(async () => {
    const field = app.container.querySelector('input[value="0 2 * * *"]')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(
      field,
      '0 3 * * *',
    )
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await click('Connect storage')
  expect(app.container.textContent).toContain('Discard unsaved changes?')
  await click('Cancel')
  expect(app.container.querySelector('input[value="0 3 * * *"]')).not.toBeNull()
  expect(app.container.textContent).not.toContain('Storage credentials')
  await click('Add policy')
  await click('Discard changes')
  expect(app.container.querySelector('input[value="0 3 * * *"]')).toBeNull()
  expect(app.container.textContent).toContain('Create policy')
})

async function clickButton(label: string) {
  await act(async () => {
    ;[...app.container.querySelectorAll('button')]
      .find((item) => item.textContent === label)!
      .click()
  })
}
async function fill(label: string, value: string) {
  await act(async () => {
    const field = [...app.container.querySelectorAll('input')].find(
      (item) =>
        document.getElementById(item.getAttribute('aria-labelledby') ?? '')?.textContent === label,
    )!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, value)
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

it.each(['unavailable', 'removed'] as const)(
  'rechecks the selected copy when catalog becomes %s during confirmation',
  async (result) => {
    await render()
    await selectArchive()
    await fill('New cluster name', 'restored')
    const pending = deferred<Response>()
    nextCatalogRead = pending.promise
    await clickButton('Refresh backup list')
    await clickButton('Restore')
    expect(app.container.querySelector('dialog')).not.toBeNull()
    await act(async () =>
      pending.resolve(
        result === 'unavailable'
          ? new Response('{"title":"Catalog unavailable"}', { status: 503 })
          : Response.json([]),
      ),
    )
    expect(
      [...app.container.querySelectorAll('button')].find((item) => item.textContent === 'Confirm')!
        .disabled,
    ).toBe(true)
    await clickButton('Confirm')
    expect(restoreAttempts).toHaveLength(0)
  },
)

it.each(['copy', 'time'] as const)('submits a confirmed %s restore from the UI', async (kind) => {
  await render()
  await selectArchive()
  await fill('New cluster name', 'restored')
  if (kind === 'copy') await clickButton('Restore')
  else {
    await fill('Recovery time (local)', '2026-11-12T12:30:00')
    await act(async () =>
      app.container
        .querySelector('form')!
        .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
    )
  }
  await clickButton('Confirm')
  expect(restoreAttempts).toHaveLength(1)
  expect(restoreAttempts[0]).toMatchObject({
    name: 'restored',
    confirmed: true,
    idempotencyKey: expect.any(String),
  })
  if (kind === 'copy') {
    expect(restoreAttempts[0].backupId).toBe('older')
    expect(restoreAttempts[0].targetTime).toBeUndefined()
  } else {
    expect(restoreAttempts[0].targetTime).toBe(new Date('2026-11-12T12:30:00').toISOString())
    expect(restoreAttempts[0].backupId).toBeUndefined()
  }
  expect(app.container.querySelector('dialog')).toBeNull()
})

const profileSelect = (label: string) =>
  [...app.container.querySelectorAll('label')]
    .find((item) => item.textContent?.startsWith(label))!
    .querySelector('select')!
async function chooseProfile(label: string, id: string) {
  await act(async () => {
    profileSelect(label).value = id
    profileSelect(label).dispatchEvent(new Event('change', { bubbles: true }))
  })
}
const restoreButton = () =>
  [...app.container.querySelectorAll('button')].find((item) => item.textContent === 'Restore')!

it('preselects the original profiles and sends only another choice', async () => {
  await render()
  await selectArchive()
  await fill('New cluster name', 'restored')
  expect(profileSelect('Compute profile').value).toBe('small')
  expect(profileSelect('Storage profile').value).toBe('disk')
  expect(app.container.textContent).toContain('Original: Disk · SSD · Standard')
  await clickButton('Restore')
  await clickButton('Confirm')
  await fill('New cluster name', 'restored')
  await chooseProfile('Compute profile', 'large')
  await clickButton('Restore')
  expect(app.container.querySelector('dialog')!.textContent).toContain(
    'Compute profile: Large · 2000 mCPU · 4096 MiB. Storage profile: Disk · SSD · Standard.',
  )
  await clickButton('Confirm')
  expect(restoreAttempts[0]).not.toHaveProperty('computeProfileId')
  expect(restoreAttempts[0]).not.toHaveProperty('storageProfileId')
  expect(restoreAttempts[1]).toMatchObject({ computeProfileId: 'large' })
  expect(restoreAttempts[1]).not.toHaveProperty('storageProfileId')
  expect(restoreAttempts[1].idempotencyKey).not.toBe(restoreAttempts[0].idempotencyKey)
})

it('requires another profile when an original one is no longer available', async () => {
  availableCompute = [large]
  availableStorage = [bulk]
  await render()
  await selectArchive()
  await fill('New cluster name', 'restored')
  expect(app.container.textContent).toContain(
    'The original compute profile, Small · 250 mCPU · 256 MiB, is no longer available.',
  )
  expect(profileSelect('Compute profile').value).toBe('')
  await chooseProfile('Compute profile', 'large')
  expect(restoreButton().disabled).toBe(true)
  await chooseProfile('Storage profile', 'bulk')
  expect(restoreButton().disabled).toBe(false)
  await clickButton('Restore')
  await clickButton('Confirm')
  expect(restoreAttempts).toEqual([
    expect.objectContaining({ computeProfileId: 'large', storageProfileId: 'bulk' }),
  ])
})

it('leaves the original profiles to the server when the available ones cannot be read', async () => {
  availableCompute = null
  availableStorage = null
  await render()
  await selectArchive()
  await fill('New cluster name', 'restored')
  expect(app.container.textContent).toContain('Profiles unavailable')
  expect(profileSelect('Compute profile').disabled).toBe(true)
  await clickButton('Restore')
  await clickButton('Confirm')
  expect(restoreAttempts).toHaveLength(1)
  expect(restoreAttempts[0]).not.toHaveProperty('computeProfileId')
})

it('retains the same restore command key after an unknown outcome and reopening its confirmation', async () => {
  await render()
  await selectArchive()
  await fill('New cluster name', 'restored')
  rejectNextRestore = true
  await clickButton('Restore')
  await clickButton('Confirm')
  await clickButton('Cancel')
  await clickButton('Restore')
  await clickButton('Confirm')
  expect(restoreAttempts).toHaveLength(2)
  expect(restoreAttempts[0]).toEqual(restoreAttempts[1])
})

it('does not repeat an accepted restore when refreshing metadata fails', async () => {
  await render()
  await selectArchive()
  await fill('New cluster name', 'restored')
  failRefreshAfterRestore = true
  await clickButton('Restore')
  await clickButton('Confirm')
  expect(app.container.querySelector('dialog')).toBeNull()
  expect(app.container.textContent).toContain('Archive refresh unavailable')
  await clickButton('Refresh')
  expect(restoreAttempts).toHaveLength(1)
})

it('loads only the selected operations page and keeps tenant headers on every page', async () => {
  pagedHistory = true
  await render()
  expect(
    app.container.querySelector('[data-testid="backup-operation-new-operation"]'),
  ).not.toBeNull()
  await clickButton('Older operations')
  expect(app.container.querySelector('[data-testid="backup-operation-new-operation"]')).toBeNull()
  expect(
    app.container.querySelector('[data-testid="backup-operation-old-operation"]'),
  ).not.toBeNull()
  await clickButton('Newer operations')
  expect(
    app.container.querySelector('[data-testid="backup-operation-new-operation"]'),
  ).not.toBeNull()
  const historyRequests = requests.fetch.mock.calls.filter(([url]) =>
    String(url).includes('/backups/operations'),
  )
  expect(
    historyRequests.some(
      ([url]) => new URL(String(url)).searchParams.get('after') === 'opaque-older-page',
    ),
  ).toBe(true)
  for (const [, request] of historyRequests) {
    expect(new Headers(request?.headers).get('X-Pole-Tenant-ID')).toBe('alpha')
    expect(new Headers(request?.headers).get('Authorization')).toBe('Bearer current')
  }
})

it('renders UTC and local next runs across the repeated daylight-saving hour', async () => {
  const local = new Intl.DateTimeFormat('uk-UA', {
    timeZone: 'Europe/Kyiv',
    dateStyle: 'short',
    timeStyle: 'short',
  })
  vi.spyOn(Date.prototype, 'toLocaleString').mockImplementation(function (this: Date) {
    return local.format(this)
  })
  nextScheduledAt = '2026-10-25T00:30:00Z'
  await render()
  expect(app.container.textContent).toContain('2026-10-25T00:30:00.000Z · 25.10.26, 03:30')
  nextScheduledAt = '2026-10-25T01:30:00Z'
  await clickButton('Refresh')
  expect(app.container.textContent).toContain('2026-10-25T01:30:00.000Z · 25.10.26, 03:30')
  nextScheduledAt = '2026-03-29T01:30:00Z'
  await clickButton('Refresh')
  expect(app.container.textContent).toContain('2026-03-29T01:30:00.000Z · 29.03.26, 04:30')
})
