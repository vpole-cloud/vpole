// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster } from '../../test/cluster'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { webService } from '../../test/fixtures'
import { resourceNameRule } from '../../data/resourceName'
import { seaweedFSModule } from './SeaweedFSModule'
import { SeaweedFSView } from './SeaweedFSView'

const registry = createAppRegistry([
  {
    ...seaweedFSModule,
    views: seaweedFSModule.views.map((view) => ({ ...view, component: SeaweedFSView })),
  },
])
const requests = strictFetch()
const instance = {
  id: 'instance',
  name: 'media',
  resourceGroupId: 'group',
  spec: { mode: 'SingleNode', storage: { sizeGb: 1, storageProfileId: 'disk' } },
  tags: [],
  placement: null,
  revision: 1,
  lifecycle: 'Active',
}
let root: Root
let container: HTMLDivElement
let reveal: Promise<Response>
let ownedBy: object | null = null
let instanceOverride: object = {}
let offersMetadataCluster = true
let deletion: ResourceDeletionConnections
/** What the server answers to a change, a deletion or a restore, after it changed the instance behind the page. */
let command: (init: RequestInit | undefined, url: URL) => Promise<Response>
const json = (value: unknown) => Promise.resolve(Response.json(value))
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = true
      },
    },
    close: {
      configurable: true,
      value: function (this: HTMLDialogElement) {
        this.open = false
      },
    },
  })
  localStorage.clear()
  window.history.replaceState({}, '', '/seaweedfs/instance')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  requests.reset()
  reveal = json({ accessKey: 'access-test', secretKey: 'only-test-value' })
  ownedBy = null
  instanceOverride = {}
  offersMetadataCluster = true
  deletion = { confirmation: null, visible: [], hiddenCount: 0 }
  command = () => json({ id: 'instance', placement: null })
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    const path = url.pathname
    if (path.endsWith('/resource-groups'))
      return json({
        items: [{ id: 'group', name: 'Apps' }],
        totalCount: 1,
        pageNumber: 1,
        pageSize: 200,
      })
    if (path.endsWith('/isolation-scopes'))
      return json([
        {
          id: 'scope',
          name: 'Default',
          resourceGroupId: 'group',
          lifecycle: 'active',
          isDefault: true,
        },
      ])
    if (path.endsWith('/cluster')) return json(openCluster)
    if (path.endsWith('/compute-profiles/available'))
      return json([{ id: 'cpu', displayName: 'Small', isDefault: true }])
    if (path.endsWith('/storage-profiles'))
      return json([{ id: 'disk', displayName: 'SSD', isDefault: true }])
    if (path.endsWith('/seaweedfs/capacity'))
      return json({
        storageGb: 6,
        workloadInstances: url.searchParams.get('usesExistingPostgres') === 'true' ? 12 : 15,
      })
    if (path.endsWith('/managed-database-candidates'))
      return json(offersMetadataCluster ? [{ id: 'database', name: 'Shared HA database' }] : [])
    if (path.endsWith('/seaweedfs/') && init?.method === 'POST') return command(init, url)
    if (path.endsWith('/seaweedfs/'))
      return json({ items: [instance], pageNumber: 1, pageSize: 20, totalCount: 1 })
    if (path.endsWith('/seaweedfs/media') || path.endsWith('/seaweedfs/media/restore'))
      return command(init, url)
    if (path.endsWith('/seaweedfs/media/deletion')) return json(deletion)
    if (path.endsWith('/seaweedfs/instance'))
      return json({ ...instance, ...instanceOverride, gitOps: ownedBy })
    if (path.endsWith('/instance/buckets'))
      return json([
        { id: 'bucket', name: 'assets', revision: 1, lifecycle: 'Active', secretId: 'secret' },
      ])
    if (path.endsWith('/instance/credentials')) return reveal
    // Whoever acted in the activity is named after the members of the tenant.
    if (path.endsWith('/members')) return json([])
    if (path.endsWith('/audit-records/resource'))
      return json({
        items: [
          {
            id: 'audit-1',
            actionId: 'pole/seaweedfs-bucket.credentials-rotated',
            occurredAtUtc: '2026-01-01T00:00:00Z',
            actor: { kind: 'User', userId: 'user-ada', email: 'ada@example.com' },
            subjects: [
              {
                type: 'pole/seaweedfs-bucket',
                id: 'bucket',
                name: 'assets',
                resourceGroupId: 'group',
              },
              {
                type: 'pole/seaweedfs',
                id: url.searchParams.get('resourceId'),
                name: 'media',
                resourceGroupId: 'group',
              },
            ],
            changes: [{ field: 'version', values: { before: '1', after: '2' } }],
            visibility: 'Administrators',
          },
        ],
        nextCursor: null,
        retentionDays: 365,
      })
    if (path.endsWith('/resource-connections/endpoints'))
      return json({
        availability: 'Supported',
        endpoints: [],
        topology: { status: 'NotEvaluated', reasons: [] },
      })
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(requests.fetch))
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.unstubAllGlobals()
  requests.verify()
})
async function render(role: 'Owner' | 'Admin' | 'Member' | 'Viewer') {
  const tenant = { id: 'alpha', name: 'Alpha', role, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token: 'test-token' }}
        auth={{
          userId: 'user',
          isPlatformAdmin: false,
          logout: () => {},
        }}
        tenants={{
          items: [tenant],
          activeTenant: tenant,
          activeTenantId: tenant.id,
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
}
const button = (label: string) =>
  [...container.querySelectorAll('button')].find(
    (element) => element.textContent === label && !element.closest('[hidden]'),
  )
it('hides revealed credentials on blur and reserves every credential reveal for admins', async () => {
  await render('Owner')
  await act(async () => button('Show administrator credentials')!.click())
  expect(container.textContent).toContain('only-test-value')
  await act(async () => {
    window.dispatchEvent(new Event('blur'))
  })
  expect(container.textContent).not.toContain('only-test-value')
  await render('Admin')
  expect(button('Show administrator credentials')).toBeDefined()
  await render('Member')
  expect(button('Show administrator credentials')).toBeUndefined()
  // Bucket credentials need pole/seaweedfs.credentials.read too, which Member does not hold.
  expect(button('Show bucket credentials')).toBeUndefined()
})
it('discards an outstanding administrator reveal when authorization changes', async () => {
  await render('Owner')
  let resolve!: (value: Response) => void
  reveal = new Promise<Response>((done) => {
    resolve = done
  })
  await act(async () => button('Show administrator credentials')!.click())
  await render('Member')
  await act(async () => {
    resolve(Response.json({ accessKey: 'old', secretKey: 'former-owner-value' }))
    await reveal
  })
  expect(container.textContent).not.toContain('former-owner-value')
  expect(button('Show administrator credentials')).toBeUndefined()
})

it('shows the instance activity, including its bucket records', async () => {
  await render('Owner')
  await act(async () => button('Show administrator credentials')!.click())
  expect(container.textContent).toContain('only-test-value')
  await act(async () =>
    [...container.querySelectorAll<HTMLButtonElement>('[role=tab]')]
      .find((element) => element.getAttribute('title') === 'Activity')!
      .click(),
  )
  const request = requests.fetch.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
    .at(-1)
  expect(request?.searchParams.get('resourceType')).toBe('pole/seaweedfs')
  expect(request?.searchParams.get('resourceId')).toBe('instance')
  expect(container.textContent).toContain('ada replaced the credentials of the bucket assets')
  // The hidden overview drops the revealed credential.
  expect(container.textContent).not.toContain('only-test-value')
})

it('defaults to dedicated metadata and clears an existing cluster selection when the mode changes', async () => {
  window.history.replaceState({}, '', '/seaweedfs/new')
  await render('Owner')
  function field(label: string) {
    const parent = [...container.querySelectorAll('label')].find(
      (item) =>
        !item.closest('[hidden]') && item.querySelector('.field__label')?.textContent === label,
    )
    return parent!.querySelector('select')!
  }
  async function select(label: string, value: string) {
    await act(async () => {
      const control = field(label)
      control.value = value
      control.dispatchEvent(new Event('change', { bubbles: true }))
    })
  }
  await select('Deployment mode', 'Replicated')
  expect(field('Filer metadata storage').value).toBe('dedicated')
  await select('Filer metadata storage', 'existing')
  expect(field('PostgreSQL cluster').required).toBe(true)
  expect(field('PostgreSQL cluster').value).toBe('')
  await select('PostgreSQL cluster', 'database')
  expect(button('Create SeaweedFS')?.disabled).toBe(false)
  expect(container.textContent).toContain('12 workload pods requested')
  await select('Deployment mode', 'SingleNode')
  await select('Deployment mode', 'Replicated')
  await select('Filer metadata storage', 'existing')
  expect(field('PostgreSQL cluster').value).toBe('')
})

it('says at the disk size which quota refused the instance', async () => {
  command = () =>
    Promise.resolve(
      new Response(
        JSON.stringify({
          code: 'quotas.reservation.exceeded',
          title: 'Quota exceeded',
          quota: 'StorageGb',
          limit: 5,
          requested: 6,
        }),
        { status: 422 },
      ),
    )
  window.history.replaceState({}, '', '/seaweedfs/new')
  await render('Owner')
  const input = container.querySelector<HTMLInputElement>('.database-form input')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'media')
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await act(async () =>
    input.closest('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const size = [...container.querySelectorAll('label')].find((label) =>
    label.textContent?.startsWith('Data disk per volume server (GiB)'),
  )
  // The amount includes the small disks of the system, as the total on the form does.
  expect(size?.textContent).toContain('This needs 6 GiB. The tenant quota for storage is 5 GiB')
  expect(container.textContent).toContain('6 GiB of storage')
})

it.each(['1media', '-media', 'media-', 'Media', 'a'.repeat(31)])(
  'explains the name rule instead of sending the name %s',
  async (name) => {
    window.history.replaceState({}, '', '/seaweedfs/new')
    await render('Owner')
    const input = container.querySelector<HTMLInputElement>('.database-form input')!
    expect(input.closest('label')?.textContent).toContain(resourceNameRule)
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, name)
      input.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await act(async () =>
      input
        .closest('form')!
        .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
    )
    expect(container.querySelector('[role=alert]')?.textContent).toContain(resourceNameRule)
    expect(requests.fetch.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
  },
)

it('keeps a Git-owned instance read-only while bucket operations stay available', async () => {
  ownedBy = {
    sourceId: 'source',
    sourceUrl: 'https://github.com/example/infra',
    blocker: null,
    pendingRemoval: false,
    configurationApplied: true,
  }
  await render('Owner')
  expect(button('Delete instance')).toBeUndefined()
  expect(button('Save tags')).toBeUndefined()
  expect(button('Delete bucket')).toBeDefined()
  expect(button('Show bucket credentials')).toBeDefined()
})

it('offers restore only before the stored deletion deadline', async () => {
  instanceOverride = {
    lifecycle: 'Deleting',
    deletionDeadlineUtc: new Date(Date.now() + 60_000).toISOString(),
  }
  await render('Owner')
  expect(button('Restore instance')).toBeDefined()
  instanceOverride = {
    lifecycle: 'Deleting',
    deletionDeadlineUtc: new Date(Date.now() - 1).toISOString(),
  }
  await act(async () => root.unmount())
  root = createRoot(container)
  await render('Owner')
  expect(button('Restore instance')).toBeUndefined()
})
it('retries a failed deployment only for a user who may', async () => {
  const placement = {
    ...webService().placement!,
    deploymentId: 'deployment',
    deploymentRevision: 4,
    status: 'DeleteFailed',
    desiredOperation: 'Delete' as const,
    failureCode: 'SeaweedFSNotReady',
    failedAttempts: 1,
    retryable: true,
    retryNotBeforeUtc: '2026-12-24T10:00:00Z',
  }
  instanceOverride = { lifecycle: 'Deleting', placement }
  const baseline = requests.fetch.getMockImplementation()!
  const retries: URL[] = []
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    if (!url.pathname.endsWith('/resource-deployments/deployment/retry'))
      return baseline(input, init)
    retries.push(url)
    instanceOverride = {
      lifecycle: 'Deleting',
      placement: {
        ...placement,
        status: 'Deleting',
        failureCode: null,
        retryable: false,
        retryNotBeforeUtc: null,
      },
    }
    return json({})
  })
  await render('Viewer')
  expect(container.textContent).toContain('The last attempt failed: SeaweedFSNotReady.')
  expect(button('Retry now')).toBeUndefined()

  await act(async () => root.unmount())
  root = createRoot(container)
  await render('Owner')
  await act(async () => button('Retry now')!.click())
  expect(retries.map((url) => Object.fromEntries(url.searchParams))).toEqual([
    { expectedRevision: '4', expectedOperation: 'Delete' },
  ])
  expect(container.textContent).toContain('The next attempt is in progress.')
  expect(button('Retry now')).toBeUndefined()
})

const outdated = () =>
  Promise.resolve(
    Response.json(
      { title: 'SeaweedFS changed', code: 'seaweedfs.revision-changed', status: 412 },
      { status: 412 },
    ),
  )
const click = (label: string, scope: ParentNode = container) =>
  act(async () =>
    [...scope.querySelectorAll('button')]
      .filter((item) => item.textContent === label && !item.closest('[hidden]'))
      .at(-1)!
      .click(),
  )
const typeTags = (value: string) =>
  act(async () => {
    const input = [...container.querySelectorAll('label')]
      .find((label) => label.textContent?.startsWith('Tags'))!
      .parentElement!.querySelector('input')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })

it('keeps the typed tags when somebody else changed the instance and saves them only after a choice', async () => {
  const sent: { ifMatch: string | null; body: unknown }[] = []
  command = (init) => {
    sent.push({
      ifMatch: new Headers(init?.headers).get('If-Match'),
      body: JSON.parse(String(init?.body)),
    })
    if (sent.length > 1) return json({ id: 'instance', placement: null })
    instanceOverride = { revision: 2, tags: ['theirs'] }
    return outdated()
  }
  await render('Owner')
  await typeTags('mine')
  await click('Save tags')

  expect(container.textContent).toContain('The instance changed since revision 1')
  expect(container.textContent).toContain('Server tags: theirs · Your tags: mine.')
  expect(button('Save tags')?.disabled).toBe(true)

  await click('Keep my tags')
  await click('Save tags')
  expect(sent).toEqual([
    { ifMatch: '"instance.1"', body: { tags: ['mine'] } },
    { ifMatch: '"instance.2"', body: { tags: ['mine'] } },
  ])
  expect(container.textContent).not.toContain('Your tags are not saved yet')
})

it('restores the version that the page showed and says when somebody else changed it', async () => {
  const deleting = {
    lifecycle: 'Deleting',
    deletionDeadlineUtc: new Date(Date.now() + 60_000).toISOString(),
  }
  instanceOverride = deleting
  const sent: (string | null)[] = []
  command = (init) => {
    sent.push(new Headers(init?.headers).get('If-Match'))
    if (sent.length > 1) return json({ id: 'instance', placement: null })
    instanceOverride = { ...deleting, revision: 2 }
    return outdated()
  }
  await render('Owner')
  await click('Restore instance')
  expect(container.textContent).toContain('Its connections do not come back')
  await click('Restore', document)
  expect(container.textContent).toContain('The instance changed after this page loaded it')
  expect(document.querySelector('[role="dialog"]')).toBeNull()

  await click('Restore instance')
  await click('Restore', document)
  expect(sent).toEqual(['"instance.1"', '"instance.2"'])
})

const connection = (name: string) => ({
  id: `${name}-id`,
  name,
  source: { resourceType: 'pole/web-service', resourceId: 'web', name: 'checkout' },
  destination: { resourceType: 'pole/seaweedfs', resourceId: 'instance', name: 'media' },
})
const dialogText = () => container.querySelector('dialog')?.textContent

it('confirms the connections and the version on the screen, and shows what changed', async () => {
  deletion = { confirmation: 'first', visible: [connection('uploads')], hiddenCount: 2 }
  const sent: unknown[] = []
  const answers = [
    () => {
      deletion = {
        confirmation: 'second',
        visible: [connection('uploads'), connection('exports')],
        hiddenCount: 1,
      }
      return Promise.resolve(
        Response.json(
          { title: 'The connections changed', code: 'seaweedfs.connections-not-confirmed' },
          { status: 409 },
        ),
      )
    },
    () => {
      instanceOverride = { revision: 2 }
      return outdated()
    },
    () => {
      instanceOverride = { revision: 3, lifecycle: 'Deleting' }
      return json({ id: 'instance', placement: null })
    },
  ]
  command = (init, url) => {
    sent.push([
      init?.method,
      url.searchParams.get('confirmedConnections'),
      new Headers(init?.headers).get('If-Match'),
    ])
    return answers[sent.length - 1]()
  }
  await render('Owner')
  await click('Delete instance')
  expect(dialogText()).toContain('uploads · checkout → media')
  expect(dialogText()).toContain('and 2 connections in groups you cannot see.')
  expect(dialogText()).toContain('A restore does not bring connections back.')

  await click('Delete', container.querySelector('dialog')!)
  expect(dialogText()).toContain('The connections changed')
  expect(dialogText()).toContain('exports · checkout → media')

  await click('Delete', container.querySelector('dialog')!)
  expect(dialogText()).toContain('SeaweedFS changed')

  await click('Delete', container.querySelector('dialog')!)
  expect(sent).toEqual([
    ['DELETE', 'first', '"instance.1"'],
    ['DELETE', 'second', '"instance.1"'],
    ['DELETE', 'second', '"instance.2"'],
  ])
  expect(container.querySelector('dialog')).toBeNull()
  expect(button('Delete instance')).toBeUndefined()
})

it('says that a prepared instance cannot be restored after its deletion', async () => {
  instanceOverride = { lifecycle: 'Prepared' }
  await render('Owner')
  await click('Delete instance')
  expect(dialogText()).toContain('It is removed at once and cannot be restored.')
  expect(dialogText()).toContain('No connections use it.')
})

it.each(['Deleting', 'Purging'])(
  'closes the deletion dialog for good when the instance becomes %s',
  async (lifecycle) => {
    await render('Owner')
    await click('Delete instance')
    command = () => {
      instanceOverride = { revision: 2, lifecycle }
      return outdated()
    }
    await click('Delete', container.querySelector('dialog')!)
    expect(container.querySelector('dialog')).toBeNull()
    expect(container.textContent).toContain(lifecycle)

    instanceOverride = { revision: 3 }
    await click('Refresh SeaweedFS')
    expect(button('Delete instance')).toBeDefined()
    expect(container.querySelector('dialog')).toBeNull()
  },
)
