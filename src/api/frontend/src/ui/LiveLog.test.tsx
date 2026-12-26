// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { ResourcePlacement, RuntimeDiagnosticInstance } from '../modules/operations/types'
import { createAppRegistry } from '../shell/moduleRegistry'
import { inMenu } from '../test/inMenu'
import { TestAppShell } from '../test/tenantAccess'
import { withTenantAccess } from '../test/tenantAccessFetch'
import type { RuntimeLogFrame } from '../types'
import { LiveLog } from './LiveLog'

interface Stream {
  url: URL
  /** The page has the frames, but did not draw them yet. */
  arrive: (...frames: Partial<RuntimeLogFrame>[]) => Promise<void>
  send: (...frames: Partial<RuntimeLogFrame>[]) => Promise<void>
  canceled: boolean
}
let placement: ResourcePlacement
let instances: RuntimeDiagnosticInstance[]
let refusal: string
let streams: Stream[]
let root: Root
let container: HTMLDivElement
const saved: Blob[] = []
const encoder = new TextEncoder()
const fetchMock = vi.fn<(input: RequestInfo | URL, init?: RequestInit) => Promise<Response>>()

const instance = (
  name: string,
  changes: Partial<RuntimeDiagnosticInstance> = {},
): RuntimeDiagnosticInstance => ({
  uid: `uid-${name}`,
  name,
  phase: 'Running',
  ready: true,
  currentGeneration: true,
  restartCount: 0,
  reasons: [],
  containers: [{ name: 'app', kind: 'Application', previousAvailable: false }],
  containersTruncated: false,
  ...changes,
})
const line = (second: number, text: string) =>
  `2026-12-26T20:41:${String(second).padStart(2, '0')}.000000000Z ${text}\n`
const output = (...lines: string[]) => ({ kind: 'Output' as const, text: lines.join('') })
const ended = (reason: string) => ({ kind: 'Ended' as const, reason })

/** Lets answers and frames that are on their way arrive. */
const settle = async () => {
  for (let round = 0; round < 5; round++) await act(async () => vi.advanceTimersByTimeAsync(2))
}

function open(url: URL) {
  let bytes = 0
  let controller: ReadableStreamDefaultController<Uint8Array>
  const write = (frame: Partial<RuntimeLogFrame>) => {
    bytes += frame.text?.length ?? 0
    const whole = { text: null, reason: null, ...frame, outputBytes: bytes }
    controller.enqueue(encoder.encode(`${JSON.stringify(whole)}\n`))
  }
  const stream: Stream = {
    url,
    canceled: false,
    arrive: async (...frames) => {
      await act(async () => frames.forEach(write))
      await settle()
    },
    send: async (...frames) => {
      await stream.arrive(...frames)
      await act(async () => vi.advanceTimersByTimeAsync(100))
      await settle()
    },
  }
  const body = new ReadableStream<Uint8Array>({
    start(value) {
      controller = value
      write({ kind: 'Opened' })
    },
    cancel() {
      stream.canceled = true
    },
  })
  streams.push(stream)
  return new Response(body, { headers: { 'Content-Type': 'application/x-ndjson' } })
}

beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  vi.useFakeTimers({
    toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'],
  })
  localStorage.clear()
  window.history.replaceState(null, '', '/log')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  placement = {
    deploymentId: 'placement',
    runtimeCellId: 'cell',
    desiredGeneration: 2,
    observedGeneration: 2,
    deploymentRevision: 7,
    resourceRevision: 2,
    fixedReplicas: 1,
    desiredOperation: 'Apply',
    failedAttempts: 0,
    retryable: false,
    retryNotBeforeUtc: null,
    status: 'Applied',
    endpoints: [],
    compute: {
      displayName: 'Small',
      profile: { computeProfileId: 'small' },
      requests: { cpuMillis: 100, memoryMi: 128 },
      limits: { cpuMillis: 200, memoryMi: 256 },
      extendedResources: [],
    },
  }
  instances = [instance('web-b'), instance('web-a')]
  refusal = ''
  streams = []
  saved.length = 0
  fetchMock.mockReset().mockImplementation(async (input) => {
    const url = new URL(String(input))
    if (url.pathname.endsWith('/runtime-logs'))
      return refusal
        ? new Response(JSON.stringify({ reason: refusal }), { status: 409 })
        : open(url)
    if (url.pathname.endsWith('/diagnostics'))
      return new Response(
        JSON.stringify({
          deploymentId: 'placement',
          resourceType: 'pole/third-party',
          resourceId: 'resource',
          deploymentRevision: placement.deploymentRevision,
          desiredGeneration: placement.desiredGeneration,
          checkedAtUtc: new Date().toISOString(),
          diagnostics: {
            kind: 'Available',
            instances,
            instancesTruncated: false,
            events: [],
            eventsTruncated: false,
          },
        }),
      )
    return new Response('[]')
  })
  vi.stubGlobal('fetch', withTenantAccess(fetchMock))
  URL.createObjectURL = (blob) => {
    saved.push(blob as Blob)
    return 'blob:log'
  }
  URL.revokeObjectURL = () => {}
  HTMLAnchorElement.prototype.click = () => {}
})
afterEach(async () => {
  await act(async () => root.unmount())
  container.remove()
  hide(false)
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

function View() {
  return (
    <LiveLog
      placement={placement}
      resourceType="pole/third-party"
      resourceId="resource"
      name="checkout"
    />
  )
}
const registry = createAppRegistry([
  {
    id: 'log',
    views: [
      {
        id: 'log',
        label: 'Log',
        path: '/log',
        navigation: inMenu,
        access: 'tenant',
        component: View,
      },
    ],
  },
])
async function render(tenantId = 'active') {
  const tenant = { id: tenantId, name: tenantId, role: 'Viewer' as const, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={createRegistry()}
        api={{ baseUrl: 'http://localhost', token: 'token' }}
        auth={{ userId: 'user', isPlatformAdmin: false, logout: () => {} }}
        tenants={{
          items: [tenant],
          activeTenant: tenant,
          activeTenantId: tenantId,
          selectTenant: () => {},
          status: 'success',
          error: '',
        }}
      />,
    ),
  )
  await settle()
}
/** A new registry draws the view again with the current placement. */
const createRegistry = () => ({ ...registry })
/** Reads the instances again, as the page does by itself. */
const nextRead = async () => {
  await act(async () => vi.advanceTimersByTimeAsync(20500))
  await settle()
}
const text = () => container.querySelector('#app-content')!.textContent!
const lines = () =>
  [...container.querySelectorAll('.log__line span, .log__note')].map((item) => item.textContent)
const button = (label: string) =>
  [...container.querySelectorAll('button')].find((item) => item.textContent === label)
const click = async (label: string) => {
  await act(async () => button(label)!.click())
  await settle()
}
const control = (label: string) =>
  [...container.querySelectorAll('label')]
    .find((item) => item.textContent?.startsWith(label))
    ?.querySelector<HTMLSelectElement>('select')
const select = (label: string, value: string) =>
  act(async () => {
    const element = control(label)!
    element.value = value
    element.dispatchEvent(new Event('change', { bubbles: true }))
  })
function hide(hidden: boolean) {
  Object.defineProperty(document, 'hidden', { configurable: true, value: hidden })
  document.dispatchEvent(new Event('visibilitychange'))
}

it('follows a ready instance at once, and numbers the instances like the other pages', async () => {
  instances = [instance('web-b'), instance('web-a', { ready: false })]
  await render()
  expect(streams).toHaveLength(1)
  expect(Object.fromEntries(streams[0].url.searchParams)).toEqual({
    instanceUid: 'uid-web-b',
    container: 'app',
    expectedRevision: '7',
    follow: 'true',
    previous: 'false',
    tailLines: '500',
  })
  expect([...control('Instance')!.options].map((option) => option.textContent)).toEqual([
    'Instance 1, not ready',
    'Instance 2, ready',
  ])
  expect(control('Container')).toBeUndefined()
  await streams[0].send(output(line(1, '<b>one</b>')), output(line(2, 'two')))
  expect(lines()).toEqual(['<b>one</b>', 'two'])
  expect(text()).toContain('Following live.')
})

it('closes the stream on Pause, and Continue repeats no line and shows a gap', async () => {
  await render()
  await streams[0].send(output(line(1, 'one'), line(2, 'two')))
  await click('Pause')
  expect(streams[0].canceled).toBe(true)
  expect(text()).toContain('Paused.')
  await click('Continue')
  await streams[1].send(output(line(1, 'one'), line(2, 'two'), line(3, 'three')))
  expect(lines()).toEqual(['one', 'two', 'three'])
  await click('Pause')
  await click('Continue')
  await streams[2].send(output(line(50, 'later')))
  expect(lines()).toEqual(['one', 'two', 'three', 'Lines may be missing here.', 'later'])
})

it('keeps the lines that arrived just before Pause', async () => {
  await render()
  await streams[0].arrive(output(line(1, 'one')))
  expect(lines()).toEqual(['No lines yet.'])
  await click('Pause')
  expect(lines()).toEqual(['one'])
})

it('renews the stream after its time, but not while nobody looks', async () => {
  await render()
  await streams[0].send(output(line(1, 'one')), ended('LifetimeLimit'))
  expect(streams).toHaveLength(2)
  await act(async () => hide(true))
  await streams[1].send(output(line(1, 'one')), ended('LifetimeLimit'))
  expect(streams).toHaveLength(2)
  await act(async () => hide(false))
  expect(streams).toHaveLength(3)
  await streams[2].send(output(line(1, 'one'), line(2, 'two')))
  expect(lines()).toEqual(['one', 'two'])
})

it('does not renew by itself a stream that filled its limit at once', async () => {
  await render()
  await streams[0].send(output(line(1, 'one')), ended('OutputLimit'))
  expect(streams).toHaveLength(1)
  expect(text()).toContain('writes faster than vPole can follow')
  await click('Try again')
  expect(streams).toHaveLength(2)
})

it('says that too many logs are open, and tries again only when asked', async () => {
  refusal = 'CapacityBusy'
  await render()
  const reads = () =>
    fetchMock.mock.calls.filter(([url]) => String(url).includes('/runtime-logs')).length
  expect(text()).toContain('Too many logs are open now.')
  await nextRead()
  expect(reads()).toBe(1)
  refusal = ''
  await click('Try again')
  expect(text()).toContain('Following live.')
})

it('continues by itself when the container starts again, and when the service changes', async () => {
  await render()
  await streams[0].send(output(line(1, 'crash')), ended('StreamEnded'))
  expect(text()).toContain('The container stopped.')
  expect(streams).toHaveLength(1)
  instances = [instance('web-b'), instance('web-a', { restartCount: 1 })]
  await nextRead()
  expect(streams).toHaveLength(2)
  await streams[1].send(ended('Superseded'))
  expect(text()).toContain('The service changed.')
  placement = { ...placement, deploymentRevision: 8, desiredGeneration: 3 }
  await render()
  expect(streams.at(-1)!.url.searchParams.get('expectedRevision')).toBe('8')
  expect(lines()).toEqual(['crash'])
})

it('keeps the lines of an instance that is gone and offers another one', async () => {
  await render()
  await streams[0].send(output(line(1, 'last words')), ended('InstanceRemoved'))
  instances = [instance('web-c')]
  await nextRead()
  expect(text()).toContain('This instance is gone.')
  expect(lines()).toEqual(['last words'])
  expect(button('Try again')).toBeUndefined()
  await click('Follow instance 1')
  expect(streams.at(-1)!.url.searchParams.get('instanceUid')).toBe('uid-web-c')
  expect(lines()).toEqual(['No lines yet.'])
})

it('reads the output before the last restart once, to its end', async () => {
  instances = [
    instance('web-a', {
      containers: [
        { name: 'prepare', kind: 'Init', previousAvailable: false },
        { name: 'app', kind: 'Application', previousAvailable: true },
      ],
    }),
  ]
  await render()
  expect(control('Container')!.value).toBe('app')
  await act(async () => container.querySelector<HTMLInputElement>('input[type=checkbox]')!.click())
  const { searchParams } = streams[1].url
  expect([searchParams.get('previous'), searchParams.get('follow')]).toEqual(['true', 'false'])
  await streams[1].send(output('no line end'), ended('EndOfWindow'))
  expect(lines()).toEqual(['no line end'])
  expect(text()).toContain('This is all that is kept')
  expect(button('Pause')).toBeUndefined()
  await select('Container', 'prepare')
  expect(streams[2].url.searchParams.get('container')).toBe('prepare')
})

it.each(['OutputLimit', 'LifetimeLimit'])(
  'does not read a finished output again after %s, because it would end there again',
  async (reason) => {
    instances = [
      instance('web-a', {
        containers: [{ name: 'app', kind: 'Application', previousAvailable: true }],
      }),
    ]
    await render()
    await act(async () =>
      container.querySelector<HTMLInputElement>('input[type=checkbox]')!.click(),
    )
    const later = vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 60_000)
    await streams[1].send(output(line(1, 'one')), ended(reason))
    later.mockRestore()
    expect(streams).toHaveLength(2)
    expect(text()).toContain('its end is missing here')
    expect(button('Try again')).toBeUndefined()
  },
)

it('finds lines, and saves all of them with their full times', async () => {
  await render()
  expect(button('Download these lines')!.disabled).toBe(true)
  await streams[0].send(output(line(1, 'GET /cart'), line(2, 'POST /orders')))
  const search = container.querySelector<HTMLInputElement>('input[type=search]')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(search, 'cart')
    search.dispatchEvent(new Event('input', { bubbles: true }))
  })
  expect(lines()).toEqual(['GET /cart'])
  expect(text()).toContain('1 of 2 lines have this text.')
  await click('Download these lines')
  expect(saved[0].size).toBe((line(1, 'GET /cart') + line(2, 'POST /orders')).length)
})

it('says that no instance runs', async () => {
  instances = []
  await render()
  expect(text()).toContain('No instance runs now.')
  expect(streams).toEqual([])
})

it('drops the output and the stream when the tenant changes', async () => {
  await render()
  await streams[0].send(output(line(1, 'secret of the first tenant')))
  await render('other')
  expect(streams[0].canceled).toBe(true)
  expect(text()).not.toContain('secret of the first tenant')
})
