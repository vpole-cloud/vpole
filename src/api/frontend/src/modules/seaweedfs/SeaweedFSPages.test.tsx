// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { openCluster } from '../../test/cluster'
import { act, useLayoutEffect, type ComponentProps } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import type { ResourceDeletionConnections } from '../../data/resourceDeletion'
import { useQuerySession, type QuerySession } from '../../data/querySession'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { withoutTelemetry } from '../../test/telemetryFetch'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { webService } from '../../test/fixtures'
import { resourceNameRule } from '../../data/resourceName'
import { momentText } from '../../ui/deletion/deletionTexts'
import { seaweedFSModule } from './SeaweedFSModule'
import { NewSeaweedFSPage } from './NewSeaweedFSPage'
import { SeaweedFSListPage } from './SeaweedFSListPage'
import { SeaweedFSPage } from './SeaweedFSPage'
import type { SeaweedFSBucket } from './types'

let querySession: QuerySession
/** The page of an instance, also reporting the query session it renders in. */
function ObservedPage(props: ComponentProps<typeof SeaweedFSPage>) {
  const session = useQuerySession()
  useLayoutEffect(() => {
    querySession = session
  }, [session])
  return <SeaweedFSPage {...props} />
}
const registry = createAppRegistry([
  {
    ...seaweedFSModule,
    views: seaweedFSModule.views.map((view) => ({
      ...view,
      component: SeaweedFSListPage,
      pages: {
        new: NewSeaweedFSPage,
        resource: { ...view.pages!.resource, component: ObservedPage },
      },
    })),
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
const assets: SeaweedFSBucket = {
  id: 'bucket',
  name: 'assets',
  revision: 1,
  lifecycle: 'Active',
  deletionRequestedAtUtc: null,
  deletionDeadlineUtc: null,
  secretId: 'secret',
}
const deployed = {
  ...webService().placement!,
  deploymentId: 'deployment',
  deploymentRevision: 1,
  desiredGeneration: 1,
  observedGeneration: 1,
  status: 'Applied',
  endpoints: [{ kind: 's3', host: 'media.internal', port: 8333, scheme: 'http' }],
}
const credentialsPage = '/seaweedfs/instance/credentials'
const configurationPage = '/seaweedfs/instance/configuration'
const bucketsPage = '/seaweedfs/instance/buckets'
const bucketPage = `${bucketsPage}/bucket`
let root: Root
let container: HTMLDivElement
let reveal: Promise<Response>
let ownedBy: object | null = null
let instanceOverride: object = {}
let buckets: SeaweedFSBucket[]
/** What the server answers to the creation of a bucket. */
let newBucket: (init?: RequestInit) => Promise<Response>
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
  buckets = [assets]
  newBucket = () => Promise.reject(new Error('No bucket is created here.'))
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
      return json([
        {
          id: 'cpu',
          displayName: 'Small',
          isDefault: true,
          resources: { requests: { cpuMillis: 100, memoryMi: 128 } },
        },
      ])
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
    if (/\/seaweedfs\/media(\/restore|\/erase)?$/.test(path)) return command(init, url)
    if (path.endsWith('/seaweedfs/media/deletion')) return json(deletion)
    if (path.endsWith('/seaweedfs/instance'))
      return json({ ...instance, ...instanceOverride, gitOps: ownedBy })
    if (path.endsWith('/instance/buckets'))
      return init?.method === 'POST' ? newBucket(init) : json(buckets)
    if (path.endsWith('/instance/credentials') || path.endsWith('/bucket/credentials'))
      return reveal
    if (path.endsWith('/resource-groups/group'))
      return json({ id: 'group', name: 'Apps', tags: [] })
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
    if (path.endsWith('/resource-deployments/deployment/observation'))
      return json({
        deploymentId: 'deployment',
        deploymentRevision: 1,
        desiredGeneration: 1,
        checkedAtUtc: new Date().toISOString(),
        observationVersion: 1,
        observation: {
          kind: 'Observed',
          ready: false,
          rolloutCurrent: true,
          desiredReplicas: 4,
          currentReplicas: 4,
          updatedReplicas: 4,
          readyReplicas: 3,
          availableReplicas: 3,
          podsTruncated: false,
          pods: [],
          events: [],
          eventsUnavailableReason: null,
        },
      })
    if (path.endsWith('/postgres/shared')) return Promise.resolve(new Response('', { status: 404 }))
    if (path.endsWith('/resource-connections/endpoints'))
      return json({
        availability: 'Supported',
        endpoints: [],
        topology: { status: 'NotEvaluated', reasons: [] },
      })
    return requests.unhandled(input, init)
  })
  vi.stubGlobal('fetch', withTenantAccess(withoutTelemetry(requests.fetch)))
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  vi.unstubAllGlobals()
  requests.verify()
})
async function render(role: 'Owner' | 'Admin' | 'Member' | 'Viewer', path?: string) {
  if (path) window.history.replaceState({}, '', path)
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
    (element) => element.textContent?.trim() === label && !element.closest('[hidden]'),
  )
const visible = (text: string) =>
  [...container.querySelectorAll('a')].find((element) => element.textContent === text)

it.each([
  ['the administrator key', credentialsPage],
  ['the key of a bucket', bucketPage],
])('shows %s only on request and forgets it on blur', async (_, path) => {
  await render('Owner', path)
  expect(container.textContent).not.toContain('only-test-value')
  await click('Show credentials')
  expect(container.textContent).toContain('only-test-value')
  // The key stays in memory: neither the address nor the storage of the browser has it.
  expect(
    window.location.href + JSON.stringify([{ ...localStorage }, { ...sessionStorage }]),
  ).not.toContain('only-test-value')
  await act(async () => {
    window.dispatchEvent(new Event('blur'))
  })
  expect(container.textContent).not.toContain('only-test-value')
})

it('shows where its telemetry goes and lets the reader choose', async () => {
  await render('Owner')
  expect(container.textContent).toContain(
    'This service has no choice of its own, and Apps has no default.',
  )
  expect(visible('Choose a destination')?.getAttribute('href')).toBe(
    '/seaweedfs/instance/telemetry',
  )
  await act(async () => visible('Choose a destination')!.click())
  expect(container.textContent).toContain('Where to send telemetry')
})

it('offers every key only to administrators', async () => {
  await render('Admin', credentialsPage)
  expect(button('Show credentials')).toBeDefined()
  await render('Member')
  expect(button('Show credentials')).toBeUndefined()
  expect(visible('Credentials')).toBeUndefined()
  expect(container.textContent).toContain('does not include the credentials of this storage')
})

it('leaves the key of a bucket and its rotation to administrators', async () => {
  await render('Member', bucketPage)
  // Bucket credentials need pole/seaweedfs.credentials.read too, which Member does not hold.
  expect(button('Show credentials')).toBeUndefined()
  expect(button('Rotate key')).toBeUndefined()
  expect(container.textContent).toContain('Your access does not include the key of this bucket.')
  expect(button('Delete bucket')).toBeDefined()
})

it('discards an outstanding administrator reveal when authorization changes', async () => {
  let resolve!: (value: Response) => void
  reveal = new Promise<Response>((done) => {
    resolve = done
  })
  await render('Owner', credentialsPage)
  await click('Show credentials')
  await render('Member')
  await act(async () => {
    resolve(Response.json({ accessKey: 'old', secretKey: 'former-owner-value' }))
    await reveal
  })
  await render('Owner')
  expect(container.textContent).not.toContain('former-owner-value')
})

it('shows the instance activity, including its bucket records', async () => {
  await render('Owner', '/seaweedfs/instance/activity')
  const request = requests.fetch.mock.calls
    .map(([url]) => new URL(String(url), 'http://localhost'))
    .filter((url) => url.pathname.endsWith('/audit-records/resource'))
    .at(-1)
  expect(request?.searchParams.get('resourceType')).toBe('pole/seaweedfs')
  expect(request?.searchParams.get('resourceId')).toBe('instance')
  expect(container.textContent).toContain('ada replaced the credentials of the bucket assets')
})

it('counts the pods of the operator and claims nothing about their restarts', async () => {
  instanceOverride = { placement: deployed }
  await render('Owner', '/seaweedfs/instance')
  await vi.waitFor(() => expect(container.textContent).toContain('3 of 4 pods are ready.'))
  expect(container.textContent).toContain('http://media.internal:8333')
  expect(container.textContent).toContain('pole forward seaweedfs/media')
  expect(container.textContent).not.toContain('Restarts')
})

it('shows no state of the pods for an instance that waits for its deletion', async () => {
  instanceOverride = {
    placement: deployed,
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: new Date(Date.now() + 60_000).toISOString(),
  }
  await render('Owner', '/seaweedfs/instance')
  expect(container.textContent).toContain('What is kept')
  const badges = [...container.querySelectorAll('.resource-status .status')]
  expect(badges.map((badge) => badge.textContent)).toEqual(['Deleted'])
  // Its gateway is closed, so the observed pods are never all ready.
  expect(container.textContent).not.toMatch(/Starting|pods are ready|S3 address/)
})

it.each([
  ['SeaweedFSAccessClosing', 1, 'DeletedStopping', false],
  // An attempt that runs has no code.
  [null, 9, 'DeletedStopping', false],
  ['TargetUnavailable', 9, 'DeletedRetrying', true],
  // Deleted before its first deployment ended.
  [null, 0, 'DeletedStopping', false, 0],
])(
  'tells a closing S3 address from a failure: %s after %i attempts',
  async (failureCode, failedAttempts, status, failed, observedGeneration = 1) => {
    instanceOverride = {
      placement: {
        ...deployed,
        status: failureCode ? 'Failed' : 'Reconciling',
        failureCode,
        failedAttempts,
        retryable: true,
        observedGeneration,
        desiredGeneration: 2,
      },
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: deletedAt,
      deletionDeadlineUtc: new Date(Date.now() + 60_000).toISOString(),
    }
    await render('Owner', '/seaweedfs/instance')
    expect(container.querySelector('.resource-status')?.textContent).toBe(status)
    expect(container.textContent!.includes('The last attempt failed')).toBe(failed)
    expect(container.textContent).toContain('Its S3 address is still closing.')
    expect(container.textContent).not.toContain('Nobody can reach it')
  },
)

it('links the PostgreSQL cluster with the metadata also when the reader may not see it', async () => {
  instanceOverride = {
    placement: deployed,
    spec: {
      mode: 'Replicated',
      storage: { sizeGb: 5, storageProfileId: 'disk' },
      existingPostgresId: 'shared',
    },
  }
  await render('Owner', '/seaweedfs/instance')
  expect(visible('PostgreSQL cluster')).toBeDefined()
  expect(container.textContent).toContain('3 × 5 GiB')
})

const deletedAt = '2026-01-02T03:04:00Z'

it('keeps the page of a deleted bucket with its deadline and offers to restore or erase it', async () => {
  const deadline = new Date(Date.now() + 60_000).toISOString()
  buckets = [
    {
      ...assets,
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: deletedAt,
      deletionDeadlineUtc: deadline,
    },
  ]
  await render('Owner', bucketPage)
  expect(container.textContent).toContain(`Kept until ${momentText(deadline)}, 1 day left`)
  expect(container.textContent).toContain(`assets was deleted on ${momentText(deletedAt)}.`)
  expect(button('Restore bucket')).toBeDefined()
  expect(button('Erase now')).toBeDefined()
  expect(button('Show credentials')).toBeUndefined()
  expect(button('Delete bucket')).toBeUndefined()

  await render('Viewer')
  expect(container.textContent).toContain(`Kept until ${momentText(deadline)}, 1 day left`)
  expect(button('Restore bucket')).toBeUndefined()
  expect(button('Erase now')).toBeUndefined()
})

it('says within the instance that a bucket is unknown', async () => {
  await render('Owner', `${bucketsPage}/another`)
  expect(container.querySelector('h1')?.textContent).toBe('media')
  expect(container.textContent).toContain('This bucket was not found.')
  expect(visible('All buckets')?.getAttribute('href')).toBe(bucketsPage)
})

it('says at the name that a bucket has it already, and opens the created one', async () => {
  const created = { ...assets, id: 'created', name: 'uploads' }
  const sent: unknown[] = []
  newBucket = (init) => {
    sent.push(JSON.parse(String(init?.body)))
    if (sent.length === 1)
      return Promise.resolve(
        Response.json(
          { title: 'SeaweedFS resource changed', code: 'seaweedfs.bucket-name-conflict' },
          { status: 409 },
        ),
      )
    buckets = [assets, created]
    return json(created)
  }
  await render('Owner', `${bucketsPage}/new`)
  await type('Bucket name', 'uploads')
  await click('Create bucket')
  expect(container.querySelector('.field-error')?.textContent).toContain(
    'This instance has a bucket with this name.',
  )
  await click('Create bucket')
  expect(sent).toEqual([{ name: 'uploads' }, { name: 'uploads' }])
  await vi.waitFor(() => expect(window.location.pathname).toBe(`${bucketsPage}/created`))
  expect(container.querySelector('h2')?.textContent).toBe('uploads')
})

it('keeps the typed name of a new bucket over a look at another section, until Cancel', async () => {
  await render('Owner', `${bucketsPage}/new`)
  await type('Bucket name', 'uploads')
  await follow('Overview')
  expect(field('Bucket name')).toBeUndefined()
  await follow('Buckets ●, unsaved changes')
  await follow('New bucket')
  expect(field('Bucket name')!.querySelector('input')!.value).toBe('uploads')
  await follow('Cancel')
  await follow('New bucket')
  expect(field('Bucket name')!.querySelector('input')!.value).toBe('')
})

it('forgets the typed name when the instance does not take a bucket any more', async () => {
  await render('Owner', `${bucketsPage}/new`)
  await type('Bucket name', 'uploads')
  expect(container.textContent).toContain('unsaved changes')
  instanceOverride = { revision: 2, lifecycle: 'Deleting' }
  await act(async () => {
    await querySession.client.refetchQueries({ type: 'active' })
  })
  expect(container.textContent).toContain('A bucket needs an active instance.')
  expect(container.textContent).not.toContain('unsaved changes')
})

it('announces a bucket that was created while the reader was in another section', async () => {
  let finish = () => {}
  newBucket = () =>
    new Promise((resolve) => {
      finish = () => resolve(Response.json({ ...assets, id: 'created', name: 'uploads' }))
    })
  await render('Owner', `${bucketsPage}/new`)
  await type('Bucket name', 'uploads')
  await click('Create bucket')
  await follow('Overview')
  const overview = window.location.pathname
  await act(async () => finish())
  await vi.waitFor(() => expect(container.textContent).toContain('Bucket uploads was created.'))
  expect(window.location.pathname).toBe(overview)
  expect(container.textContent).not.toContain('unsaved changes')
})

it('defaults to dedicated metadata and clears an existing cluster selection when the mode changes', async () => {
  window.history.replaceState({}, '', '/seaweedfs/new')
  await render('Owner')
  const mode = (value: string) =>
    act(async () => container.querySelector<HTMLInputElement>(`[value=${value}]`)!.click())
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
  await mode('Replicated')
  await act(async () => container.querySelector('summary')!.click())
  expect(field('Metadata of the files').value).toBe('own')
  await select('Metadata of the files', 'existing')
  expect(field('PostgreSQL cluster').required).toBe(true)
  expect(field('PostgreSQL cluster').value).toBe('')
  await select('PostgreSQL cluster', 'database')
  expect(button('Create SeaweedFS')?.disabled).toBe(false)
  expect(container.textContent).toContain('and 12 pods')
  await mode('SingleNode')
  await mode('Replicated')
  await select('Metadata of the files', 'existing')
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
  const input = container.querySelector<HTMLInputElement>('.create-layout input')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'media')
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await act(async () =>
    input.closest('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  const size = [...container.querySelectorAll('label')].find((label) =>
    label.textContent?.startsWith('Disk for files (GiB)'),
  )
  // The amount includes the small disks of the system, as the total on the form does.
  expect(size?.textContent).toContain('This needs 6 GiB. The tenant quota for storage is 5 GiB')
  expect(container.textContent).toContain('6 GiB of storage')
})

it.each([
  [
    { code: 'quotas.reservation.exceeded', quota: 'CpuMillis', limit: 1000, requested: 1500 },
    'This needs 1500 mCPU. The tenant quota for CPU is 1000 mCPU',
  ],
  [
    { code: 'seaweedfs.runtime-class-unsupported', title: 'Select another compute profile' },
    'Select another compute profile',
  ],
])('opens "More settings" when the server refuses a choice in it', async (problem, message) => {
  command = () => Promise.resolve(Response.json(problem, { status: 422 }))
  await render('Owner', '/seaweedfs/new')
  await type('Name', 'media')
  const more = () => container.querySelector('details')!
  expect(more().open).toBe(false)
  await act(async () =>
    container
      .querySelector('form.create-layout')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
  )
  expect(more().open).toBe(true)
  expect(more().textContent).toContain('Compute profile')
  expect(container.textContent).toContain(message)
})

it.each(['1media', '-media', 'media-', 'Media', 'a'.repeat(31)])(
  'explains the name rule instead of sending the name %s',
  async (name) => {
    window.history.replaceState({}, '', '/seaweedfs/new')
    await render('Owner')
    const input = container.querySelector<HTMLInputElement>('.create-layout input')!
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
  await render('Owner', bucketPage)
  expect(container.textContent).toContain('Git manages this configuration.')
  expect(button('More actions')).toBeUndefined()
  expect(button('Delete bucket')).toBeDefined()
  expect(button('Rotate key')).toBeDefined()
  expect(button('Show credentials')).toBeDefined()
})

it('offers a restore and an erasure only before the stored deletion deadline', async () => {
  instanceOverride = {
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: new Date(Date.now() + 60_000).toISOString(),
  }
  await render('Owner')
  expect(button('Restore instance')).toBeDefined()
  expect(button('Erase now')).toBeDefined()
  instanceOverride = {
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: new Date(Date.now() - 1).toISOString(),
  }
  await act(async () => root.unmount())
  root = createRoot(container)
  await render('Owner')
  expect(button('Restore instance')).toBeUndefined()
  expect(button('Erase now')).toBeUndefined()
  expect(container.querySelector('.resource-status .status')?.textContent).toBe('Deleting')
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

it.each([
  ['Active', 'A change of the tags starts a new attempt.'],
  ['Deleting', 'Ask a platform administrator to check the cluster.'],
])('says what helps after the last attempt when the instance is %s', async (lifecycle, help) => {
  instanceOverride = {
    lifecycle,
    deletionRequestedAtUtc: lifecycle === 'Deleting' ? deletedAt : null,
    deletionDeadlineUtc: lifecycle === 'Deleting' ? '2099-01-01T00:00:00Z' : null,
    placement: {
      ...deployed,
      status: 'Failed',
      failureCode: 'SeaweedFSNotReady',
      retryable: false,
    },
  }
  await render('Owner')
  expect(container.textContent).toContain('vPole does not retry this failure. ' + help)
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
const type = (label: string, value: string) =>
  act(async () => {
    const input = [...container.querySelectorAll('label')]
      .find((item) => item.textContent?.startsWith(label))!
      .querySelector('input')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
const follow = (label: string) =>
  act(async () =>
    [...container.querySelectorAll<HTMLElement>('#app-content a')]
      .find((item) => item.textContent === label && !item.closest('[hidden]'))!
      .click(),
  )
const reread = () =>
  act(async () => {
    await querySession.client.refetchQueries({ type: 'active' })
  })
const openDeletion = async () => {
  await act(async () => button('More actions')!.click())
  await act(async () =>
    [...container.querySelectorAll<HTMLElement>('[role=menuitem]')]
      .find((item) => item.textContent === 'Delete SeaweedFS')!
      .click(),
  )
}

const tagsField = () => field('Tags')?.querySelector('input')
const field = (label: string) =>
  [...container.querySelectorAll('label')].find(
    (item) =>
      !item.closest('[hidden]') && item.querySelector('.field__label')?.textContent === label,
  )
const conflict = () => container.querySelector('.setting-conflict')

it('shows the change of the tags before it saves, and keeps it over a look at another section', async () => {
  instanceOverride = { placement: deployed }
  const sent: { ifMatch: string | null; body: unknown }[] = []
  command = (init) => {
    sent.push({
      ifMatch: new Headers(init?.headers).get('If-Match'),
      body: JSON.parse(String(init?.body)),
    })
    instanceOverride = { placement: deployed, revision: 2, tags: ['private', 'archive'] }
    return json({ id: 'instance', placement: null })
  }
  await render('Owner', configurationPage)
  expect(button('Save')).toBeUndefined()
  await type('Tags', 'archive, private')
  expect(container.querySelector('.save-bar')?.textContent).toContain('1 change Tags from')
  await act(async () => visible('Buckets')!.click())
  await act(async () =>
    [...container.querySelectorAll('a')]
      .find((link) => link.getAttribute('href') === configurationPage)!
      .click(),
  )
  expect(tagsField()?.value).toBe('archive, private')
  await click('Save')
  expect(sent).toEqual([{ ifMatch: '"instance.1"', body: { tags: ['archive', 'private'] } }])
  // The server gives the tags in any order, which is no change and no conflict.
  await vi.waitFor(() => expect(tagsField()?.value).toBe('private, archive'))
  expect(container.querySelector('.save-bar')).toBeNull()
})

it('keeps the typed tags when somebody else changed them, and saves them only after a choice', async () => {
  instanceOverride = { placement: deployed }
  const sent: { ifMatch: string | null; body: unknown }[] = []
  command = (init) => {
    sent.push({
      ifMatch: new Headers(init?.headers).get('If-Match'),
      body: JSON.parse(String(init?.body)),
    })
    if (sent.length > 1) return json({ id: 'instance', placement: null })
    instanceOverride = { placement: deployed, revision: 2, tags: ['theirs'] }
    return outdated()
  }
  await render('Owner', configurationPage)
  await type('Tags', 'mine')
  await click('Save')
  await vi.waitFor(() =>
    expect(conflict()?.textContent).toContain('Somebody changed this to “theirs”'),
  )
  expect(tagsField()?.value).toBe('mine')
  await click('Save')
  expect(sent).toHaveLength(1)

  await click('Keep mine')
  await click('Save')
  expect(sent).toEqual([
    { ifMatch: '"instance.1"', body: { tags: ['mine'] } },
    { ifMatch: '"instance.2"', body: { tags: ['mine'] } },
  ])
})

it.each([
  ['Viewer', {}, 'Your access does not allow changing these settings.'],
  ['Owner', { placement: null }, 'vPole knows no deployment of this instance'],
  ['Owner', { gitOps: 'owned' }, 'Git manages this configuration.'],
  ['Owner', { lifecycle: 'Deleting' }, 'The time to restore this instance is over.'],
] as const)(
  'shows the settings to %s with %j, and says why nothing changes',
  async (role, state, why) => {
    instanceOverride = { placement: deployed, tags: ['kept'], ...state }
    if ('gitOps' in state) {
      instanceOverride = { placement: deployed, tags: ['kept'] }
      ownedBy = {
        sourceId: 'source',
        sourceUrl: 'https://github.com/example/infra',
        blocker: null,
        pendingRemoval: false,
        configurationApplied: true,
      }
    }
    await render(role, configurationPage)
    expect(container.textContent).toContain(why)
    expect(container.textContent).toContain('kept')
    expect(container.textContent).toContain('Single node')
    expect(tagsField()).toBeUndefined()
  },
)

it.each([
  ['restores', async () => click('Restore instance')],
  [
    'erases',
    async () => {
      await click('Erase now')
      expect(dialogText()).toContain('All its buckets are erased with it')
      await click('Erase for good', document)
    },
  ],
])(
  '%s the version that the page showed and says when somebody else changed it',
  async (_, endRetention) => {
    const deleting = {
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: deletedAt,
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
    expect(container.textContent).toContain('and opens its connections again')
    await endRetention()
    expect(container.textContent).toContain('The instance changed after this page loaded it')
    expect(document.querySelector('dialog')).toBeNull()

    await endRetention()
    expect(sent).toEqual(['"instance.1"', '"instance.2"'])
  },
)

it('forgets what a restore lost when the instance is deleted again', async () => {
  const deleting = {
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
  }
  instanceOverride = deleting
  command = () => {
    instanceOverride = { revision: 2 }
    return json({
      id: 'instance',
      placement: null,
      lostConnections: { visible: [], hiddenCount: 1 },
    })
  }
  await render('Owner')
  await click('Restore instance')
  const notice = 'It is restored without 1 connection in groups you cannot see'
  expect(container.textContent).toContain(notice)
  await reread()
  expect(container.textContent).toContain(notice)

  // Somebody else deletes it and restores it.
  instanceOverride = { ...deleting, revision: 3 }
  await reread()
  instanceOverride = { revision: 4 }
  await reread()
  expect(button('More actions')).toBeDefined()
  expect(container.textContent).not.toContain('It is restored without')
})

it('says at once that the time to restore is over after an erasure', async () => {
  const deleting = { lifecycle: 'Deleting', deletionRequestedAtUtc: deletedAt }
  instanceOverride = { ...deleting, deletionDeadlineUtc: '2099-01-01T00:00:00Z' }
  command = () => {
    instanceOverride = {
      ...deleting,
      revision: 2,
      deletionDeadlineUtc: new Date().toISOString(),
    }
    return json({ id: 'instance', placement: null })
  }
  await render('Owner')
  await click('Erase now')
  await click('Erase for good', document)
  expect(document.querySelector('dialog')).toBeNull()
  expect(container.textContent).toContain('The time to restore this instance is over.')
  expect(container.querySelector('.resource-status .status')?.textContent).toBe('Deleting')
})

it('offers nothing any more when the time to restore ends while the page is open', async () => {
  vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] })
  try {
    instanceOverride = {
      lifecycle: 'Deleting',
      deletionRequestedAtUtc: deletedAt,
      deletionDeadlineUtc: new Date(Date.now() + 60_000).toISOString(),
    }
    await render('Owner')
    expect(button('Restore instance')).toBeDefined()
    await act(async () => void vi.advanceTimersByTime(70_000))
    expect(container.textContent).toContain('The time to restore this instance is over.')
    expect(button('Restore instance')).toBeUndefined()
    expect(button('Erase now')).toBeUndefined()
  } finally {
    vi.useRealTimers()
  }
})

it('lets a user erase an instance that Git removed, but not restore it', async () => {
  instanceOverride = {
    lifecycle: 'Deleting',
    deletionRequestedAtUtc: deletedAt,
    deletionDeadlineUtc: '2099-01-01T00:00:00Z',
  }
  ownedBy = {
    sourceId: 'source',
    sourceUrl: 'https://github.com/example/infra',
    blocker: null,
    pendingRemoval: true,
    configurationApplied: true,
  }
  await render('Owner')
  expect(button('Restore instance')).toBeUndefined()
  expect(container.textContent).not.toContain('A restore brings back')
  expect(button('Erase now')).toBeDefined()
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
  await openDeletion()
  expect(dialogText()).toContain('uploads · checkout → media')
  expect(dialogText()).toContain('and 2 connections in groups you cannot see.')
  expect(dialogText()).toContain('A restore opens them again.')

  await click('Delete SeaweedFS', container.querySelector('dialog')!)
  expect(dialogText()).toContain('The connections changed')
  expect(dialogText()).toContain('exports · checkout → media')

  await click('Delete SeaweedFS', container.querySelector('dialog')!)
  expect(dialogText()).toContain('SeaweedFS changed')

  await click('Delete SeaweedFS', container.querySelector('dialog')!)
  expect(sent).toEqual([
    ['DELETE', 'first', '"instance.1"'],
    ['DELETE', 'second', '"instance.1"'],
    ['DELETE', 'second', '"instance.2"'],
  ])
  expect(container.querySelector('dialog')).toBeNull()
  expect(button('More actions')).toBeUndefined()
})

it('says that a prepared instance cannot be restored after its deletion', async () => {
  instanceOverride = { lifecycle: 'Prepared' }
  await render('Owner')
  await openDeletion()
  expect(dialogText()).toContain('It is removed at once and cannot be restored.')
  expect(dialogText()).toContain('It has no connections.')
})

it('says that the connections of a prepared instance are removed for good', async () => {
  instanceOverride = { lifecycle: 'Prepared' }
  deletion = { confirmation: 'first', visible: [], hiddenCount: 2 }
  await render('Owner')
  await openDeletion()
  expect(dialogText()).toContain('This also removes 2 connections in groups you cannot see.')
  expect(dialogText()).not.toContain('A restore opens them again.')
})

it.each(['Deleting', 'Purging'])(
  'closes the deletion dialog for good when the instance becomes %s',
  async (lifecycle) => {
    await render('Owner')
    await openDeletion()
    command = () => {
      instanceOverride = { revision: 2, lifecycle }
      return outdated()
    }
    await click('Delete SeaweedFS', container.querySelector('dialog')!)
    expect(container.querySelector('dialog')).toBeNull()
    expect(container.querySelector('.resource-status .status')?.textContent).toBe('Deleting')

    instanceOverride = { revision: 3 }
    await act(async () => {
      await querySession.client.refetchQueries({ type: 'active' })
    })
    expect(button('More actions')).toBeDefined()
    expect(container.querySelector('dialog')).toBeNull()
  },
)
