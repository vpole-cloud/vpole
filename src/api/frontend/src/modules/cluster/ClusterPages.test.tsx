// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { AppShell } from '../../shell/AppShell'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { jsonResponse, strictFetch } from '../../test/http'
import { observed, reread } from '../../test/observedPage'
import { readyCluster, unreachableCluster } from '../../test/platformCluster'
import { guideModule } from '../guide/GuideModule'
import { storageModule } from '../platform/PlatformModules'
import { AddressesPage } from './AddressesPage'
import { clusterModule } from './ClusterModule'
import { CredentialsPage } from './ConnectionPages'
import { IsolationPage } from './IsolationPage'
import { addressesView, credentialsView, isolationView } from './pages'
import type { Cluster } from './types'

const forms: Record<string, ComponentType> = {
  [credentialsView]: observed(CredentialsPage),
  [isolationView]: observed(IsolationPage),
  [addressesView]: observed(AddressesPage),
}
const registry = createAppRegistry([
  {
    ...clusterModule,
    views: clusterModule.views.map((view) => ({
      ...view,
      component: forms[view.id] ?? view.component,
    })),
  },
  storageModule,
  guideModule,
])
const root = '/api/v1/platform/deployment-targets'
const requests = strictFetch()
let container: HTMLDivElement
let reactRoot: Root
let clusters: Cluster[]
let failing: string
let answer: () => Promise<Response>
let writes: { method: string; url: string; body: unknown }[]
let reads: string[]

const problem = (status: number, code: string, extra = {}) =>
  jsonResponse({ status, code, title: 'Refused', ...extra }, status)
const unanswered: Cluster = {
  ...readyCluster,
  networkPolicy: {
    ...readyCluster.networkPolicy,
    enforcement: 'Unknown',
    readiness: 'EnforcementRequired',
    reason: 'EnforcementNotEstablished',
  },
}

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  HTMLDialogElement.prototype.showModal ??= () => {}
  HTMLDialogElement.prototype.close ??= () => {}
  localStorage.clear()
  sessionStorage.clear()
  clusters = [readyCluster]
  failing = ''
  answer = () => Promise.resolve(jsonResponse(clusters[0]))
  writes = []
  reads = []
  requests.reset()
  requests.fetch.mockImplementation((input, init) => {
    const url = new URL(String(input), 'http://localhost')
    // The platform role gives no access to a tenant, so no request may name one.
    expect(new Headers(init?.headers).has('X-Pole-Tenant-ID')).toBe(false)
    if (init?.method && init.method !== 'GET') {
      const body = init.body ? JSON.parse(String(init.body)) : undefined
      writes.push({ method: init.method, url: url.pathname, body })
      return answer()
    }
    reads.push(url.pathname)
    if (failing === url.pathname) return problem(500, 'failed')
    if (url.pathname === root) return jsonResponse(clusters)
    if (url.pathname.endsWith('/storage-classes'))
      return jsonResponse(['fast', 'slow'].map((name) => ({ name, provisioner: 'x' })))
    if (url.pathname.endsWith('/storage/profiles'))
      return jsonResponse([{ targetMappings: [{ storageClassName: 'fast' }] }])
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
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  requests.verify()
})

const main = () => container.querySelector('main')!
const text = () => main().textContent
const until = (check: () => void) =>
  vi.waitFor(async () => {
    await act(async () => {})
    check()
  })
async function open(path: string, expected: string) {
  window.history.replaceState({}, '', `/admin/cluster${path}`)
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
  [...main().querySelectorAll('button')].find((node) => node.textContent?.trim() === label)!
const press = (label: string) => act(async () => button(label).click())
const link = (label: string) =>
  [...main().querySelectorAll('a')].find((node) => node.textContent?.trim() === label)
const choice = (title: string) =>
  [...main().querySelectorAll('.choice-card')]
    .find((node) => node.querySelector('strong')?.textContent === title)!
    .querySelector('input')!
const choose = (title: string) => act(async () => choice(title).click())
const field = (label: string) =>
  [...main().querySelectorAll('label')]
    .find((node) => node.querySelector('.field__label')?.textContent === label)!
    .querySelector<HTMLInputElement | HTMLTextAreaElement>('input, textarea')!
const type = (label: string, value: string) =>
  act(async () => {
    const input = field(label)
    const prototype =
      input instanceof HTMLTextAreaElement
        ? HTMLTextAreaElement.prototype
        : HTMLInputElement.prototype
    Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
const paste = (label: string, value: string) =>
  act(async () => {
    const event = new Event('paste', { bubbles: true, cancelable: true })
    Object.assign(event, { clipboardData: { getData: () => value } })
    field(label).dispatchEvent(event)
  })
const submit = () =>
  act(async () => {
    main()
      .querySelector('form')!
      .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
  })

it('shows the state of the one cluster, and neither its revisions nor the address behind it', async () => {
  await open('', '1 of 2 storage classes have a profile')

  expect(text()).toContain('Last check passed')
  expect(text()).toContain('Services get names under apps.example.com')
  await act(async () =>
    [...main().querySelectorAll('summary')]
      .find((node) => node.textContent?.includes('Connection details'))!
      .click(),
  )
  expect(text()).toContain(readyCluster.clusterIdentity)
  for (const hidden of ['target-1', 'revision', '198.51.100.7', 'collector'])
    expect(text()).not.toContain(hidden)
  expect(link('Change')!.getAttribute('href')).toBe('/admin/cluster/network-isolation')
})

it('offers the connection while there is no cluster', async () => {
  clusters = []
  await open('', 'No cluster is connected')
  expect(link('Connect the cluster')!.getAttribute('href')).toBe('/admin/cluster/connect')
  expect(button('Check now')).toBeUndefined()
})

it.each(['', '/credentials', '/network-isolation', '/public-addresses'])(
  'never takes the first of several clusters at "%s"',
  async (path) => {
    clusters = [readyCluster, { ...readyCluster, id: 'target-2' }]
    await open(path, 'This installation has more than one cluster.')
    expect(main().querySelectorAll('button, form')).toHaveLength(0)
  },
)

it('checks the connection on demand and shows the answer at once', async () => {
  answer = () => {
    clusters = [unreachableCluster]
    return Promise.resolve(jsonResponse(unreachableCluster))
  }
  await open('', 'Last check passed')
  await press('Check now')
  await until(() => expect(text()).toContain('Last check failed'))
  expect(writes).toEqual([{ method: 'POST', url: `${root}/target-1/validate`, body: undefined }])
  expect(text()).toContain('Paused until a check passes')
  expect(text()).toContain('not known while the cluster does not answer')
})

it('stops new applications and keeps every other setting', async () => {
  await open('', 'Stop accepting')
  await press('Stop accepting')
  expect(writes).toEqual([
    {
      method: 'PUT',
      url: `${root}/target-1`,
      body: {
        displayName: 'Primary cluster',
        enabled: true,
        acceptsWorkloads: false,
        workloadConfiguration: readyCluster.workloadConfiguration,
        revision: 5,
      },
    },
  ])
})

it('explains a conflict and reads the cluster again', async () => {
  answer = () => Promise.resolve(problem(409, 'deployment-targets.revision-conflict'))
  await open('', 'Stop accepting')
  reads = []
  await press('Stop accepting')
  await until(() => expect(text()).toContain('Somebody changed the cluster meanwhile.'))
  expect(reads).toContain(root)
})

it('asks about network policies without an answer of its own', async () => {
  clusters = [unanswered]
  await open('/network-isolation', 'Does this cluster apply network policies?')
  expect(main().querySelectorAll('input:checked')).toHaveLength(0)
  expect(button('Save').disabled).toBe(true)
  expect(text()).not.toContain('Do the rules apply before a new pod starts?')

  await choose('Yes, I checked it')
  expect(text()).toContain('Do the rules apply before a new pod starts?')
  expect(choice('No, or not sure').checked).toBe(true)
  // The answer for the former credentials is not known any more.
  expect(text()).toContain('Another answer than before restarts applications')
  await submit()
  expect(writes[0]).toEqual({
    method: 'PUT',
    url: `${root}/target-1/network-policy`,
    body: {
      enforcement: 'Supported',
      allowIsolationNotEnforced: false,
      enforcedFromPodStart: false,
      revision: 5,
    },
  })
  await until(() => expect(location.pathname).toBe('/admin/cluster'))
})

/** Another administrator found out that the cluster does not apply the rules. */
const deniedMeanwhile: Cluster = {
  ...unanswered,
  networkPolicy: { ...unanswered.networkPolicy, enforcement: 'Unsupported' },
  revision: 6,
}

it.each([
  ['a new read', false],
  ['a refused save', true],
])('asks again when somebody else answered meanwhile, after %s', async (_, refused) => {
  clusters = [unanswered]
  await open('/network-isolation', 'Does this cluster apply network policies?')
  await choose('Yes, I checked it')
  clusters = [deniedMeanwhile]
  if (refused) {
    answer = () => Promise.resolve(problem(409, 'deployment-targets.revision-conflict'))
    await submit()
  } else await reread()
  await until(() => expect(text()).toContain('Somebody saved “No” while you were deciding.'))
  expect(choice('Yes, I checked it').checked).toBe(true)
  writes = []
  await submit()
  expect(writes).toEqual([])
  expect(document.activeElement).toBe(button('Use the saved answer'))

  await press('Keep mine')
  expect(text()).not.toContain('Somebody')
  answer = () => Promise.resolve(jsonResponse(clusters[0]))
  await submit()
  expect(writes[0].body).toMatchObject({ enforcement: 'Supported', revision: 6 })
})

it('takes the answer that somebody else saved, and has nothing left to save', async () => {
  clusters = [unanswered]
  await open('/network-isolation', 'Does this cluster apply network policies?')
  await choose('Yes, I checked it')
  clusters = [deniedMeanwhile]
  await reread()
  await press('Use the saved answer')
  expect(choice('No').checked).toBe(true)
  expect(button('Save').disabled).toBe(true)
})

it('names both saved answers, and says when new credentials removed them', async () => {
  await open('/network-isolation', 'Does this cluster apply network policies?')
  await choose('No, but allow applications')
  const started = { ...readyCluster.networkPolicy, enforcedFromPodStart: true }
  clusters = [{ ...readyCluster, networkPolicy: started, revision: 6 }]
  await reread()
  expect(text()).toContain(
    'Somebody saved “Yes, I checked it” while you were deciding, and “Yes, I checked it” for the start of a pod.',
  )
  clusters = [{ ...unanswered, revision: 7 }]
  await reread()
  expect(text()).toContain('so the saved answer is gone')
  await press('Start again')
  expect(main().querySelectorAll('input:checked')).toHaveLength(0)
})

it('warns before a change that restarts applications', async () => {
  await open('/network-isolation', 'Does this cluster apply network policies?')
  expect(button('Save').disabled).toBe(true)
  await choose('No, but allow applications')
  expect(text()).toContain('Saving restarts applications')
  await submit()
  expect(writes[0].body).toMatchObject({
    enforcement: 'Unsupported',
    allowIsolationNotEnforced: true,
  })
})

const token = 'eyJ-very-secret'
async function enterToken() {
  await open('/credentials', 'How does vPole connect?')
  await choose('With a service account token')
  await type('Address of the API server', 'https://kubernetes.example.com:6443')
  await type('Certificate of the API server', 'QUJD\nREVG\n')
  await type('Token', token)
}
/** Everything the browser keeps or shows as text. The value of a password field is the one place for it. */
const visible = () =>
  JSON.stringify([
    text(),
    location.href,
    { ...localStorage },
    { ...sessionStorage },
    history.state,
    [...main().querySelectorAll('textarea, input:not([type=password])')].map(
      (node) => (node as HTMLInputElement).value,
    ),
  ])

it('hides a token, sends it once and forgets it after success', async () => {
  await enterToken()
  expect(field('Token').getAttribute('type')).toBe('password')
  expect(button('Show')).toBeUndefined()
  expect(visible()).not.toContain(token)
  await submit()
  expect(writes).toEqual([
    {
      method: 'PUT',
      url: `${root}/target-1/credentials`,
      body: {
        revision: 5,
        connection: {
          kind: 'ServiceAccount',
          serverUrl: 'https://kubernetes.example.com:6443',
          certificateAuthorityData: 'QUJDREVG',
          token,
        },
      },
    },
  ])
  await until(() => expect(location.pathname).toBe('/admin/cluster'))
  expect(visible()).not.toContain(token)
  expect(container.innerHTML).not.toContain(token)
})

it('keeps the entered token after a refusal, so a typo can be corrected', async () => {
  answer = () =>
    Promise.resolve(
      problem(422, 'deployment-targets.connection-rejected', {
        errors: { 'Body.Connection': ['The Kubernetes API validation timed out.'] },
      }),
    )
  await enterToken()
  await submit()
  await until(() => expect(text()).toContain('The Kubernetes API validation timed out.'))
  expect(text()).toContain('Nothing was saved')
  expect((field('Token') as HTMLInputElement).value).toBe(token)
  expect(visible()).not.toContain(token)
})

it('asks before it replaces credentials that somebody else has just replaced', async () => {
  await enterToken()
  const { connection } = readyCluster
  clusters = [{ ...unanswered, connection: { ...connection, version: 4 }, revision: 6 }]
  await reread()
  expect(text()).toContain('Somebody replaced the credentials while this page was open.')
  await submit()
  expect(writes).toEqual([])
  expect(document.activeElement).toBe(button('Keep the new ones'))

  await press('Replace them with mine')
  expect((field('Token') as HTMLInputElement).value).toBe(token)
  await submit()
  expect(writes[0].body).toMatchObject({ revision: 6 })
})

it('leaves the credentials that somebody else entered, and forgets the token', async () => {
  await enterToken()
  const { connection } = readyCluster
  clusters = [{ ...unanswered, connection: { ...connection, version: 4 }, revision: 6 }]
  await reread()
  await press('Keep the new ones')
  await until(() => expect(location.pathname).toBe('/admin/cluster'))
  expect(writes).toEqual([])
  expect(visible()).not.toContain(token)
})

it('forgets the token when the reader was away for five minutes, and says so', async () => {
  await enterToken()
  const start = Date.now()
  await act(async () => {
    window.dispatchEvent(new Event('blur'))
  })
  vi.spyOn(Date, 'now').mockReturnValue(start + 5 * 60_000 + 1)
  await act(async () => {
    window.dispatchEvent(new Event('focus'))
  })
  expect((field('Token') as HTMLInputElement).value).toBe('')
  expect(text()).toContain('The token was cleared because you were away')
  expect(button('Check and replace').disabled).toBe(true)
  expect(writes).toEqual([])
})

it('forgets the token with another kind of connection', async () => {
  await enterToken()
  await choose('With a kubeconfig')
  expect((field('Kubeconfig') as HTMLInputElement).value).toBe('')
  await choose('With a service account token')
  expect((field('Token') as HTMLInputElement).value).toBe('')
})

it('connects the first cluster with a kubeconfig that is never shown', async () => {
  clusters = []
  const kubeconfig = 'apiVersion: v1\nkind: Config\nusers: []\n'
  answer = () => {
    clusters = [unanswered]
    return Promise.resolve(jsonResponse(unanswered, 201))
  }
  await open('/connect', 'Where is the cluster?')
  expect(main().querySelectorAll('input:checked')).toHaveLength(0)
  await choose('Somewhere else, I have a kubeconfig')
  await paste('Kubeconfig', kubeconfig)
  expect(text()).toContain('3 lines. Paste another value to replace this one.')
  expect(container.innerHTML).not.toContain('kind: Config')
  await submit()
  expect(writes[0]).toEqual({
    method: 'POST',
    url: root,
    body: {
      technicalName: 'primary',
      displayName: 'Primary cluster',
      enabled: true,
      acceptsWorkloads: true,
      workloadConfiguration: {
        ingress: null,
        networkSources: { entries: {} },
        networkDestinations: { entries: {} },
      },
      connection: { kind: 'Kubeconfig', kubeconfig },
    },
  })
  await until(() => expect(text()).toContain('Nobody has confirmed'))
})

it('offers no second connection', async () => {
  await open('/connect', 'A cluster is already connected')
  expect(main().querySelector('form')).toBeNull()
})

it('explains a base domain in use at its field and keeps the other changes', async () => {
  answer = () => Promise.resolve(problem(409, 'deployment-targets.public-base-domain-referenced'))
  await open('/public-addresses', 'DNS records')
  await type('Base domain', 'services.example.com')
  await type('Certificate issuer', 'other-issuer')
  expect(text()).toContain('*.services.example.com')
  await submit()
  await until(() => expect(text()).toContain('Nothing was saved'))
  expect(text()).toContain('Tenants already have addresses under apps.example.com')
  expect(field('Base domain').getAttribute('aria-invalid')).toBe('true')
  // The records of the domain that stays.
  expect(text()).toContain('*.apps.example.com')

  answer = () => Promise.resolve(jsonResponse(readyCluster))
  await press('Use apps.example.com again')
  await submit()
  expect(writes[1].body).toMatchObject({
    workloadConfiguration: {
      ingress: { publicBaseDomain: 'apps.example.com', clusterIssuerName: 'other-issuer' },
      networkSources: readyCluster.workloadConfiguration.networkSources,
      networkDestinations: readyCluster.workloadConfiguration.networkDestinations,
    },
  })
})

it('asks about each address setting that somebody else changed too, and keeps their other changes', async () => {
  await open('/public-addresses', 'DNS records')
  await type('Base domain', 'mine.example.com')
  await type('Namespace', 'mine')
  const { ingress, networkSources, networkDestinations } = readyCluster.workloadConfiguration
  clusters = [
    {
      ...readyCluster,
      workloadConfiguration: {
        ingress: {
          ...ingress!,
          publicBaseDomain: 'theirs.example.com',
          clusterIssuerName: 'their-issuer',
        },
        networkSources: {
          entries: {
            ...networkSources.entries,
            'public-ingress': { kind: 'Cidr', cidr: '203.0.113.0/24' },
          },
        },
        networkDestinations,
      },
      revision: 6,
    },
  ]
  await reread()
  expect(field('Certificate issuer').value).toBe('their-issuer')
  expect(text()).toContain('Somebody changed this to “theirs.example.com” while you edited it.')
  expect(text()).toContain('Somebody changed this to “203.0.113.0/24” while you edited it.')
  await submit()
  expect(writes).toEqual([])

  await press('Use the new value')
  expect(field('Base domain').value).toBe('theirs.example.com')
  await press('Keep mine')
  await submit()
  expect(writes[0].body).toMatchObject({
    workloadConfiguration: {
      ingress: { publicBaseDomain: 'theirs.example.com', clusterIssuerName: 'their-issuer' },
      networkSources: {
        entries: { 'public-ingress': { kind: 'Pod', namespace: 'mine' } },
      },
    },
    revision: 6,
  })
})

it('takes an address range instead of pods, and refuses a line that is no label', async () => {
  await open('/public-addresses', 'Pod labels')
  await type('Pod labels', 'traefik')
  expect(text()).toContain('Write each label once')
  expect(button('Save').disabled).toBe(true)
  await press('Use an address range (CIDR) instead')
  await type('Address range', '203.0.113.0/24')
  await submit()
  expect(writes[0].body).toMatchObject({
    workloadConfiguration: {
      networkSources: {
        entries: {
          ...readyCluster.workloadConfiguration.networkSources.entries,
          'public-ingress': { kind: 'Cidr', cidr: '203.0.113.0/24' },
        },
      },
    },
  })
})

it('offers another try when the cluster cannot be loaded', async () => {
  failing = root
  await open('', 'Unable to load the cluster.')
  failing = ''
  await press('Try again')
  await until(() => expect(text()).toContain('Last check passed'))
})
