// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import type { Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { jsonResponse, strictFetch } from '../../test/http'
import { resourceGroup, webService } from '../../test/fixtures'
import { createTestApp } from '../../test/TestApp'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import { withoutTelemetry } from '../../test/telemetryFetch'
import type { TenantRole, WebService } from '../../types'
import type { ObservedWorkloadPod } from '../operations/types'
import type { GroupConnectionDto } from '../resource-groups/types'
import type { WebServiceChange } from './changeTypes'
import { NewWebServicePage } from './NewWebServicePage'
import { movedSection, webServiceSections } from './pages'
import { WebServicePage } from './WebServicePage'
import { WebServicesListPage } from './WebServicesListPage'
import { observed, reread } from '../../test/observedPage'
import { guideModule } from '../guide/GuideModule'
import { webServicesModule } from './WebServicesModule'

const registry = createAppRegistry([
  guideModule,
  {
    ...webServicesModule,
    // Without the lazy loading of the module.
    views: webServicesModule.views.map((view) => ({
      ...view,
      component: observed(WebServicesListPage),
      pages: {
        new: NewWebServicePage,
        resource: {
          component: observed(WebServicePage),
          sections: webServiceSections,
          moved: movedSection,
        },
      },
    })),
  },
])
const group = resourceGroup()
const buildId = 'a'.repeat(24)
const change = (values: Partial<WebServiceChange> = {}): WebServiceChange => ({
  id: 'release-14',
  action: 'Update',
  occurredAtUtc: '2026-12-26T10:00:00Z',
  actor: { kind: 'Credential', credentialType: 'token', credentialId: 'ci', name: 'ci' },
  commit: null,
  stoppedAt: null,
  failure: null,
  build: null,
  release: {
    id: 'release-14',
    revision: 14,
    outcome: 'Succeeded',
    isCurrent: true,
    requestedAtUtc: '2026-12-26T10:00:00Z',
    completedAtUtc: '2026-12-26T10:00:05Z',
    image: { server: 'registry.example.com', name: 'checkout', tag: '4f1c9ab', digest: null },
    changes: [{ field: 'replicas', values: { before: '1', after: '2' } }],
    rollback: 'CurrentRelease',
  },
  ...values,
})
const earlier = (rollback: 'Available' | 'BuiltFromSource' | 'ManagedByGit' = 'Available') =>
  change({
    id: 'release-12',
    action: 'Create',
    release: {
      ...change().release!,
      id: 'release-12',
      revision: 12,
      isCurrent: false,
      changes: null,
      rollback,
    },
  })
const pod = (values: Partial<ObservedWorkloadPod> = {}): ObservedWorkloadPod => ({
  name: 'checkout-1',
  phase: 'Running',
  ready: true,
  currentGeneration: true,
  restartCount: 0,
  reasons: [],
  releaseId: 'release-14',
  ...values,
})

const gitOps = {
  sourceId: 'source',
  sourceUrl: 'https://git.example.com/org/repo',
  blocker: null,
  pendingRemoval: false,
  configurationApplied: true,
}

const requests = strictFetch()
let app: Root
let container: HTMLDivElement
const server = {} as {
  service: WebService
  pages: Record<string, { items: WebServiceChange[]; nextCursor: string | null }>
  buildsIncluded: boolean
  pods: ObservedWorkloadPod[]
  /** The builds of the service, with only what the page of a service reads. */
  jobs: { id: string; state: { status: string } }[]
  /** The connections of the group. */
  connections: GroupConnectionDto[]
  reads: string[]
  /** The status and code with which the server refuses every change. */
  refusal: [status: number, code: string] | null
  writes: { method: string; path: string; body: unknown }[]
}

function respond(input: RequestInfo | URL, init?: RequestInit) {
  const url = new URL(String(input), 'https://api.test')
  const path = url.pathname.replace('/api/v1', '')
  const method = init?.method ?? 'GET'
  const { service } = server
  const own = `/web-services/${service.id}`
  const named = `/web-services/${service.name}`
  if (method !== 'GET') {
    server.writes.push({
      method,
      path: path + url.search,
      body: init?.body ? JSON.parse(init.body as string) : null,
    })
    if (server.refusal) return jsonResponse({ code: server.refusal[1] }, server.refusal[0])
    if ([`${named}/rollback`, `${named}/redeploy`].includes(path))
      return jsonResponse({ resourceRevision: 15 }, 202)
    if (path.endsWith('/builds')) return jsonResponse({ id: buildId }, 202)
    return requests.unhandled(input, init)
  }
  server.reads.push(path + url.search)
  const all = Object.values(server.pages).flatMap(({ items }) => items)
  if (path === own) return jsonResponse(service)
  if (path === `${named}/deletion`)
    return jsonResponse({ confirmation: null, visible: [], hiddenCount: 0 })
  if (path === `${own}/changes`)
    return jsonResponse({
      ...server.pages[url.searchParams.get('after') ?? ''],
      buildsIncluded: server.buildsIncluded,
    })
  if (path.startsWith(`${own}/changes/`)) {
    const found = all.find(({ id, release }) =>
      path.endsWith('/current') ? release?.isCurrent : path.endsWith(`/${id}`),
    )
    return found
      ? jsonResponse({
          change: found,
          buildsIncluded: server.buildsIncluded,
          externalSource: null,
          externalBuildUrl: null,
          variableCount: 0,
          portCount: 1,
          deploymentId: 'deployment',
          deploymentGeneration: 3,
          traceId: null,
          correlationId: null,
        })
      : jsonResponse({ code: 'web-services.change-not-found' }, 404)
  }
  if (path === `/resource-groups/${group.id}`) return jsonResponse(group)
  if (path === `/resource-groups/${group.id}/connections`)
    return jsonResponse({
      items: server.connections,
      pageNumber: 1,
      pageSize: 200,
      totalCount: server.connections.length,
    })
  if (path === '/audit-records/resource') return jsonResponse({ items: [], nextCursor: null })
  if (path === '/resource-connections/endpoints')
    return jsonResponse({
      availability: 'Available',
      endpoints: [],
      topology: { status: 'NotEvaluated', reasonCode: null },
    })
  const placement = service.placement!
  if (path === `/resource-deployments/${placement.deploymentId}/observation`)
    return jsonResponse({
      deploymentId: placement.deploymentId,
      deploymentRevision: placement.deploymentRevision,
      desiredGeneration: placement.desiredGeneration,
      observationVersion: 1,
      checkedAtUtc: new Date().toISOString(),
      observation: {
        kind: 'Observed',
        ready: server.pods.every((item) => item.ready && item.currentGeneration),
        rolloutCurrent: true,
        desiredReplicas: 1,
        currentReplicas: 1,
        updatedReplicas: 1,
        readyReplicas: 1,
        availableReplicas: 1,
        podsTruncated: false,
        pods: server.pods,
        events: [],
        eventsUnavailableReason: null,
      },
    })
  if (path === '/tenants/alpha/members') return jsonResponse([])
  if (path === '/source-build-jobs')
    return jsonResponse({ items: server.jobs, pageNumber: 1, pageSize: 20, totalCount: 0 })
  if (path === `/source-build-jobs/${buildId}`)
    return jsonResponse({
      id: buildId,
      webServiceId: service.id,
      branch: 'main',
      commitSha: '4f1c9ab0123',
      state: { status: 'failed' },
    })
  if (path === `/source-build-jobs/${buildId}/logs`)
    return jsonResponse({
      buildJobId: buildId,
      webServiceId: service.id,
      captureState: 'Completed',
      entries: [
        { sequence: 1, stream: 'stdout', text: 'npm ERR! missing', recordedAtUtc: '2026-12-26' },
      ],
      nextSequence: 1,
      lastSequence: 1,
      hasMore: false,
      truncated: false,
      expiresAtUtc: null,
      capturedBytes: 16,
      maximumBytes: null,
    })
  return requests.unhandled(input, init)
}

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  Object.assign(HTMLDialogElement.prototype, {
    showModal(this: HTMLDialogElement) {
      this.open = true
    },
    close(this: HTMLDialogElement) {
      this.open = false
    },
  })
  localStorage.clear()
  const service = webService({ activeRevision: 14, resourceGroupId: group.id })
  Object.assign(server, {
    service: {
      ...service,
      placement: { ...service.placement, status: 'Applied', observedGeneration: 1 },
    },
    pages: { '': { items: [change(), earlier()], nextCursor: null } },
    buildsIncluded: true,
    pods: [pod()],
    jobs: [],
    connections: [],
    reads: [],
    refusal: null,
    writes: [],
  })
  requests.reset()
  requests.fetch.mockImplementation(respond)
  vi.stubGlobal('fetch', withTenantAccess(withoutTelemetry(requests.fetch)))
  ;({ root: app, container } = createTestApp())
})
afterEach(async () => {
  await act(async () => app.unmount())
  container.remove()
  requests.verify()
  vi.unstubAllGlobals()
})

const settle = async () => {
  for (let i = 0; i < 8; i++)
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0))
    })
}
/** Opens an address in a new console, as Reload does. */
const open = async (path: string, role: TenantRole = 'Owner') => {
  await act(async () => app.unmount())
  container.remove()
  ;({ root: app, container } = createTestApp())
  window.history.replaceState({}, '', path)
  const tenant = { id: 'alpha', name: 'alpha', role, isDefault: true }
  await act(async () =>
    app.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'https://api.test', token: 'token' }}
        auth={{ userId: 'user', isPlatformAdmin: false, logout: () => {} }}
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
  await settle()
}
const deployments = () => `/web-services/${server.service.id}/deployments`
const row = (id: string) => container.querySelector(`[data-testid="change-${id}"]`)?.textContent
const main = () => container.querySelector('main')!.textContent
const click = async (label: string, within = 'main') => {
  const node = [...container.querySelectorAll<HTMLElement>(`${within} :is(a, button)`)].find(
    (item) => (item.getAttribute('aria-label') ?? item.textContent) === label,
  )
  if (!node) throw new Error(`Nothing to click with the name “${label}”.`)
  await act(async () => node.click())
  await settle()
}
const offers = (label: string) =>
  [...container.querySelectorAll('main button')].some((item) =>
    (item.getAttribute('aria-label') ?? item.textContent)?.startsWith(label),
  )

it('says of every deployment who made it, what each step did and which one is current', async () => {
  await open(deployments())
  expect(row('release-14')).toContain('Change instances from 1 to 2')
  expect(row('release-14')).toContain('Release 14, Token ci')
  expect(row('release-14')).toContain('1 of 1 instances ready')
  expect(row('release-14')).toContain('Live')
  expect(row('release-12')).not.toContain('Live')
  expect(row('release-12')).toContain('applied')
  expect(row('release-12')).not.toContain('instances')
})

it('names the release that still serves requests while the current one starts', async () => {
  server.pods = [
    pod({ name: 'old', currentGeneration: false, releaseId: 'release-12' }),
    pod({ name: 'new', ready: false, reasons: ['ContainersNotReady'] }),
  ]
  await open(deployments())
  expect(row('release-14')).toContain('0 of 1 instances ready')
  expect(row('release-14')).toContain('Release 12 still serves requests.')
  expect(row('release-14')).not.toContain('Live')
  expect(row('release-12')).toContain('Live')
  expect(row('release-14')).toMatch(/has not answered on \S+ at port \S+ yet/)
})

it('says that the release of an earlier instance is not known', async () => {
  server.pods = [pod({ currentGeneration: false, releaseId: null })]
  await open(deployments())
  expect(row('release-14')).toContain('Its release is not known.')
  expect(row('release-14')).not.toContain('still serves')
})

it('shows one page at a time and keeps its place in the address', async () => {
  server.pages = {
    '': { items: [change()], nextCursor: 'next' },
    next: { items: [], nextCursor: 'last' },
    last: { items: [earlier()], nextCursor: null },
  }
  await open(deployments())
  expect(row('release-12')).toBeUndefined()
  await click('Show older')
  // An empty page is not the end while there is a cursor.
  expect(main()).toContain('This page is empty')
  await click('Show older')
  expect(row('release-12')).toContain('Release 12')
  expect(window.location.search).toBe('?after=next&after=last')
  await open(deployments() + window.location.search)
  expect(row('release-12')).toContain('Release 12')
  await click('Show newer')
  expect(window.location.search).toBe('?after=next')
})

it('returns to an earlier release with the revision that the reader saw', async () => {
  await open(deployments())
  await click('Roll back to this: release 12')
  await click('Roll back', 'main dialog')
  expect(server.writes).toEqual([
    {
      method: 'POST',
      path: `/web-services/${server.service.name}/rollback`,
      body: { targetRevision: 12, expectedRevision: 14 },
    },
  ])
})

describe('when the deployments and the service know different releases', () => {
  const newer = () =>
    change({
      id: 'release-15',
      release: { ...change().release!, id: 'release-15', revision: 15 },
    })
  const before = () =>
    change({ release: { ...change().release!, isCurrent: false, rollback: 'Available' } })
  const serviceReads = () =>
    server.reads.filter((path) => path === `/web-services/${server.service.id}`).length
  const listReads = () => server.reads.filter((path) => path.includes('/changes')).length

  it('does not show the instances of the earlier release as those of the newer one', async () => {
    server.pages[''].items = [newer(), before()]
    await open(deployments())
    expect(row('release-15')).toContain('applied, instances not known')
    expect(row('release-15')).not.toContain('Live')
    expect(row('release-14')).toContain('Live')
    expect(serviceReads()).toBe(2)
    await open(`${deployments()}/release-15`)
    expect(main()).toContain('applied, instances not known')
    expect(serviceReads()).toBe(4)
  })

  it('does not show the instances of the newer release as those of the earlier one', async () => {
    server.service = { ...server.service, activeRevision: 15 }
    server.pods = [pod({ ready: false, releaseId: 'release-15', reasons: ['ImageRunsAsRoot'] })]
    await open(deployments())
    expect(row('release-14')).toContain('applied, instances not known')
    expect(row('release-14')).not.toContain('The image runs as root')
    expect(listReads()).toBe(2)
  })

  it('does not replace a release that the reader has not seen', async () => {
    server.service = { ...server.service, activeRevision: 15 }
    await open(deployments())
    await click('Roll back to this: release 12')
    expect(main()).not.toContain('This replaces')
    expect(main()).toContain('The service has another release now.')
    await click('Roll back', 'main dialog')
    expect(server.writes).toEqual([])
  })

  it('names the release that a rollback replaces where the page does not show it', async () => {
    await open(`${deployments()}/release-12`)
    await click('Roll back to this: release 12')
    expect(main()).toContain('This replaces release 14, which is the newest one now.')
  })
})

it('explains a refused rollback and reads the page again', async () => {
  await open(deployments())
  await click('Roll back to this: release 12')
  server.refusal = [404, 'resource-connections.not-found']
  await click('Roll back', 'main dialog')
  expect(main()).toContain('The selected release uses a connection that was removed')
  server.refusal = [409, 'raw-server-text']
  server.service = { ...server.service, activeRevision: 15 }
  await click('Roll back', 'main dialog')
  expect(main()).toContain('The service has changed since you opened this question.')
  expect(main()).toContain('The service has another release now.')
  expect(main()).not.toContain('raw-server-text')
  expect(server.writes).toHaveLength(2)
  await click('Roll back', 'main dialog')
  expect(server.writes).toHaveLength(2)
})

it('deploys the current configuration again from the menu and says so', async () => {
  await open(deployments())
  await click('More actions')
  await click('Deploy again')
  expect(main()).toContain('It does not build the source again.')
  await click('Deploy again', 'main dialog')
  expect(server.writes.map(({ path }) => path)).toEqual([
    `/web-services/${server.service.name}/redeploy?expectedRevision=14`,
  ])
  expect(container.textContent).toContain('Release 15 of sample was accepted.')
  expect(container.querySelector('dialog')).toBeNull()
})

it('closes a question when Git takes the service over', async () => {
  await open(deployments())
  await click('More actions')
  await click('Delete service')
  expect(container.querySelector('dialog')).not.toBeNull()
  server.service = { ...server.service, gitOps }
  await reread()
  expect(container.querySelector('dialog')).toBeNull()
  expect(offers('More actions')).toBe(false)
})

it('says in words why a rollout stopped, and that a new deployment starts another attempt', async () => {
  const stopped = (code: string) =>
    change({
      stoppedAt: 'Rollout',
      failure: { code, message: `Deployment failed (${code}).` },
      release: { ...change().release!, outcome: 'Failed' },
    })
  server.service.placement = {
    ...server.service.placement!,
    status: 'Failed',
    failureCode: 'RegistryCredentialMismatch',
    failedAttempts: 1,
  }
  server.pages[''].items = [stopped('RegistryCredentialMismatch')]
  await open(deployments())
  expect(row('release-14')).toContain('credential does not belong to the registry of the image')
  expect(row('release-14')).not.toContain('RegistryCredentialMismatch')
  expect(main()).toContain('Deploy the service again or change its configuration')
  server.pages[''].items = [stopped('WebServiceReleaseNotFound')]
  await open(deployments())
  expect(row('release-14')).toContain('It stopped with the code WebServiceReleaseNotFound.')
  await open(deployments(), 'Viewer')
  expect(main()).not.toContain('Deploy the service again')
})

it('reads a pending deployment often and stops when it is done', async () => {
  const interval = vi.spyOn(window, 'setInterval')
  const quick = () => interval.mock.calls.filter(([, ms]) => ms === 2500).length
  await open(deployments())
  expect(quick()).toBe(0)
  server.pages[''].items = [change({ release: { ...change().release!, outcome: 'Pending' } })]
  await open(deployments())
  expect(quick()).toBeGreaterThan(0)
  interval.mockRestore()
})

it('offers no action that the server refuses, and says why there is no rollback', async () => {
  await open(deployments(), 'Viewer')
  expect(offers('Roll back')).toBe(false)
  expect(offers('Deploy')).toBe(false)
  server.pages[''].items = [change(), earlier('BuiltFromSource')]
  await open(`${deployments()}/release-12`)
  expect(offers('Roll back')).toBe(false)
  expect(main()).toContain('No rollback: vPole builds this service from source')
})

it('offers nothing that Git would undo', async () => {
  server.service = {
    ...server.service,
    gitOps,
  }
  server.pages[''].items = [change(), earlier('ManagedByGit')]
  await open(deployments())
  expect(main()).toContain('Git manages this configuration.')
  expect(offers('Roll back')).toBe(false)
  expect(offers('More actions')).toBe(false)
})

it('says that builds are missing for a reader who may not see them', async () => {
  server.buildsIncluded = false
  server.pages = { '': { items: [change({ action: 'SourceBuild' })], nextCursor: null } }
  await open(deployments())
  expect(main()).toContain('Your access does not include builds here.')
  expect(row('release-14')).toContain('not shown to you')
})

const failed = () =>
  change({
    id: buildId,
    action: 'SourceBuild',
    commit: { sha: '4f1c9ab0123', title: 'Speed up the cart query' },
    stoppedAt: 'Build',
    failure: { code: 'build-failed', message: 'The Dockerfile could not be built.' },
    build: {
      id: buildId,
      sourceRepositoryId: 'repository',
      branch: 'main',
      progress: 'Failed',
      phase: 'Building',
      createdAtUtc: '2026-12-26T10:00:00Z',
      startedAtUtc: '2026-12-26T10:00:00Z',
      finishedAtUtc: '2026-12-26T10:01:00Z',
    },
    release: null,
  })

it('opens an old link to a build on the page of that build, with its log', async () => {
  server.pages[''].items = [failed(), change()]
  await open(`/web-services/${server.service.id}/builds#build-${buildId}`)
  expect(window.location.pathname).toBe(`${deployments()}/${buildId}`)
  expect(window.location.hash).toBe('')
  expect(row(buildId)).toContain('Speed up the cart query')
  expect(row(buildId)).toContain('The Dockerfile could not be built.')
  expect(row(buildId)).toContain('not reached')
  expect(main()).toContain('npm ERR! missing')
})

const builtFromSource = () => {
  server.service = {
    ...server.service,
    spec: {
      ...server.service.spec,
      imageAuthority: {
        mode: 'DeliveredSourceBuild',
        configurationId: 'configuration',
        jobId: null,
        generation: 1,
        digest: null,
      },
    },
  }
}

it('does not start a build that would make the running one fail', async () => {
  builtFromSource()
  const button = () =>
    [...container.querySelectorAll('button')].find(
      (item) => item.textContent === 'Deploy latest commit',
    )!
  server.jobs = [{ id: buildId, state: { status: 'building' } }]
  await open(deployments())
  expect(button().disabled).toBe(true)
  const reason = document.getElementById(button().getAttribute('aria-describedby')!)!
  expect(reason.textContent).toBe('A build is running.')
  expect(reason.getAttribute('href')).toBe(`${deployments()}/${buildId}`)
  // Its image is stored: a newer build may replace it, also when its deployment keeps failing.
  server.jobs = [{ id: buildId, state: { status: 'deploying' } }]
  await reread()
  expect(button().disabled).toBe(false)
  expect(main()).not.toContain('A build is running.')
  // The build that waits still counts when an older one deploys.
  server.jobs = [
    { id: 'newer', state: { status: 'queued' } },
    { id: buildId, state: { status: 'deploying' } },
  ]
  await reread()
  expect(button().disabled).toBe(true)
  server.jobs = [{ id: buildId, state: { status: 'failed' } }]
  await reread()
  expect(button().disabled).toBe(false)
})

it('builds the latest commit and opens the new build', async () => {
  server.pages[''].items = [failed(), change()]
  builtFromSource()
  await open(deployments())
  await click('Deploy latest commit')
  expect(server.writes.map(({ path }) => path)).toEqual([
    '/source-build-configurations/configuration/builds',
  ])
  expect(window.location.pathname).toBe(`${deployments()}/${buildId}`)
})

describe('Overview', () => {
  const overview = () => `/web-services/${server.service.id}/overview`
  const panel = (label: string) =>
    container.querySelector(`main section[aria-label="${label}"]`)?.textContent
  const link = (label: string) =>
    [...container.querySelectorAll('main a')].find((item) => item.textContent === label)

  it('shows the release that runs, and a newer build that failed on a line of its own', async () => {
    server.pages[''].items = [failed(), change(), earlier()]
    server.pods = [pod({ restartCount: 2 })]
    await open(overview())
    expect(panel('Running now')).toContain('Release14')
    expect(panel('Running now')).toContain('Restarts2')
    expect(panel('Running now')).toContain('A newer build failed: Speed up the cart query')
    expect(link('Speed up the cart query')?.getAttribute('href')).toBe(
      `${deployments()}/${buildId}`,
    )
    expect(link('14')?.getAttribute('href')).toBe(`${deployments()}/release-14`)
  })

  it('says nothing about a failed build that is older than the release', async () => {
    server.pages[''].items = [change(), failed()]
    await open(overview())
    expect(panel('Running now')).toContain('Release14')
    expect(panel('Running now')).not.toContain('newer')
  })

  const old = (changes = {}) =>
    pod({ name: 'old', currentGeneration: false, releaseId: 'release-12', ...changes })
  const facts = () =>
    [...container.querySelectorAll('[data-testid^="release-"]')].map((item) => item.textContent)

  it('shows the facts of the release that runs while the newest one starts', async () => {
    server.pods = [old(), pod({ name: 'new', ready: false, reasons: ['ContainersNotReady'] })]
    await open(overview())
    expect(facts()).toEqual([expect.stringMatching(/^Release12/)])
    expect(container.querySelector('[data-testid="newest-release"]')?.textContent).toMatch(
      /^Release 14 is starting\. The application has not answered/,
    )
    expect(link('Release 14')?.getAttribute('href')).toBe(`${deployments()}/release-14`)
  })

  it('names both releases while ready instances run both', async () => {
    server.pods = [old(), pod({ name: 'new' })]
    await open(overview())
    expect(facts()).toEqual([
      expect.stringMatching(/^Release12/),
      expect.stringMatching(/^Release14/),
    ])
  })

  it('does not call a release running when no instance is ready or its release is not known', async () => {
    server.pods = [pod({ ready: false, reasons: ['CrashLoopBackOff'] })]
    await open(overview())
    expect(facts()).toEqual([expect.stringMatching(/^Newest release14/)])
    const why = 'The container stops soon after each start. Its logs may say why.'
    expect(panel('Running now')).toContain(`Release 14 does not start: ${why}`)
    server.pods = [pod({ ready: false, reasons: ['Error'] })]
    await open(overview())
    const error = 'The container stopped with an error. Its logs may say why.'
    expect(panel('Running now')).toContain(`Release 14 does not start: ${error}`)
    await open(`/web-services/${server.service.id}/deployments`)
    expect(main()).toContain(error)
    server.pods = [old({ releaseId: null }), pod({ name: 'new', ready: false })]
    await open(overview())
    expect(facts()).toEqual([expect.stringMatching(/^Newest release14/)])
    expect(panel('Running now')).toContain('Its release is not known.')
  })

  it('offers the User ID for an image with a named user, without naming the kind', async () => {
    server.pods = [pod({ ready: false, reasons: ['ImageUserNotNumeric'] })]
    await open(overview())
    expect(panel('Running now')).toContain('Set the User ID of that user')
    expect(panel('Running now')).not.toContain('For a web service')
  })

  it('shows the addresses only of a public service, with the port of the application', async () => {
    const { placement } = server.service
    const ingress = { ...placement!.ingress!, hostnames: ['shop.example.com', 'www.example.com'] }
    server.service = {
      ...server.service,
      exposure: { ...server.service.exposure, mode: 'Public' },
      placement: { ...placement!, ingress },
    }
    await open(overview())
    expect(link('https://shop.example.com')?.getAttribute('rel')).toContain('noopener')
    expect(link('https://www.example.com')).toBeDefined()
    expect(panel('Address')).toMatch(/Traffic goes to port \w+ of the application/)
    server.service = {
      ...server.service,
      exposure: { ...server.service.exposure, mode: 'Private' },
    }
    await open(overview())
    expect(panel('Address')).toContain('Not open to the internet.')
    expect(link('https://shop.example.com')).toBeUndefined()
  })

  it('lists what this service uses, not what uses it', async () => {
    const own = {
      resourceType: 'pole/web-service',
      resourceId: server.service.id,
      name: 'checkout',
      resourceGroupId: group.id,
    }
    const other = (resourceId: string, name: string | null) => ({
      resourceType: 'pole/postgresql',
      resourceId,
      name,
      resourceGroupId: group.id,
    })
    const connection = { failureCode: null, status: 'Applied', suspension: null } as const
    server.connections = [
      { ...connection, id: '1', name: 'one', source: own, destination: other('pg', 'orders-db') },
      { ...connection, id: '2', name: 'two', source: own, destination: other('gone', null) },
      { ...connection, id: '3', name: 'three', source: other('x', 'caller'), destination: own },
      {
        ...connection,
        id: '4',
        name: 'four',
        source: own,
        destination: other('retired', 'retired-db'),
        status: 'Suspended',
        suspension: {
          sourceRestorableUntilUtc: null,
          destinationRestorableUntilUtc: '2027-01-06T10:00:00Z',
        },
      },
    ]
    server.connections[1].status = 'Failed'
    server.service.spec.config.secretEnvironmentReferences = {
      ONE: { secretId: 'secret', secret: 'shared', key: 'one' },
      TWO: { secretId: 'secret', secret: 'shared', key: 'two' },
    }
    await open(overview())
    expect(panel('Uses')).toMatch(
      /orders-db.*Connected.*gone.*Not connected.*retired-db.*is deleted.*until 6 January 2027.*Suspended.*Values of 1 secret$/,
    )
    expect(panel('Uses')).not.toContain('caller')
    expect(link('Connect a resource')?.getAttribute('href')).toBe(
      `/web-services/${server.service.id}/connections`,
    )
  })

  it('offers a reader no change', async () => {
    await open(overview(), 'Viewer')
    expect(panel('Running now')).toContain('Release14')
    expect(link('Connect a resource')).toBeUndefined()
    expect(link('Change access')).toBeUndefined()
  })
})

it('says that a deployment was not found', async () => {
  await open(`${deployments()}/unknown`)
  expect(main()).toContain('This deployment was not found.')
})
