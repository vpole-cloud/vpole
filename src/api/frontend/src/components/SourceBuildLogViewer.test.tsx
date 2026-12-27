// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../test/inMenu'
import { strictFetch } from '../test/http'
import { useQuerySession } from '../data/querySession'
import type { QueryClient } from '@tanstack/react-query'
import { act, useLayoutEffect, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { TestAppShell } from '../test/tenantAccess'
import { withTenantAccess } from '../test/tenantAccessFetch'
import { createAppRegistry } from '../shell/moduleRegistry'
import type { SourceBuildLogs } from '../types'
import { SourceBuildLogViewer } from './SourceBuildLogViewer'

let jobId: string
let pages: SourceBuildLogs[]
let cacheClient: QueryClient
let root: Root
let container: HTMLDivElement
let readFailure: boolean
let buildStatus: string
const saved: Blob[] = []
let slowRead: Promise<Response> | null
const json = (data: unknown) => Promise.resolve(new Response(JSON.stringify(data)))
const requests = strictFetch()
const fetchMock = requests.fetch
function View() {
  const client = useQuerySession().client
  useLayoutEffect(() => {
    cacheClient = client
  }, [client])
  const [closed, setClosed] = useState(false)
  return closed ? (
    <p>Log view closed.</p>
  ) : (
    <SourceBuildLogViewer jobId={jobId} webServiceId="service" onClose={() => setClosed(true)} />
  )
}
const registry = createAppRegistry([
  {
    id: 'logs',
    views: [
      {
        id: 'logs',
        label: 'Logs',
        path: '/logs',
        navigation: inMenu,
        access: 'tenant',
        component: View,
      },
    ],
  },
])
function page(
  sequence: number,
  text: string,
  options: Partial<SourceBuildLogs> = {},
): SourceBuildLogs {
  return {
    buildJobId: jobId,
    webServiceId: 'service',
    captureState: 'Open',
    entries: [{ sequence, text, stream: 'stderr', recordedAtUtc: new Date().toISOString() }],
    nextSequence: sequence,
    lastSequence: sequence,
    hasMore: false,
    truncated: false,
    expiresAtUtc: new Date(Date.now() + 86400000).toISOString(),
    capturedBytes: text.length,
    maximumBytes: 1024 * 1024,
    ...options,
  }
}
beforeEach(() => {
  requests.reset()
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  window.history.replaceState(null, '', '/logs')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  jobId = 'aaaaaaaaaaaaaaaaaaaaaaaa'
  pages = [page(1, 'first diagnostic\n')]
  readFailure = false
  buildStatus = 'building'
  saved.length = 0
  slowRead = null
  fetchMock.mockReset().mockImplementation((input) => {
    const url = new URL(String(input))
    if (url.pathname.endsWith('/logs')) {
      if (slowRead) return slowRead
      if (readFailure)
        return Promise.resolve(new Response('raw-private-problem-canary', { status: 503 }))
      const after = Number(url.searchParams.get('afterSequence'))
      return json(
        pages.find((value) => value.nextSequence === after + 1) ??
          pages.find((value) => value.entries.length === 0 && value.nextSequence === after) ??
          page(after, '', { entries: [], nextSequence: after, lastSequence: after }),
      )
    }
    if (url.pathname.includes('/source-build-jobs/'))
      return json({
        id: jobId,
        webServiceId: 'service',
        branch: 'main',
        commitSha: 'abcdef1234',
        state: { status: buildStatus },
      })
    return requests.unhandled(input)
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
  requests.verify()
  vi.useRealTimers()
  vi.unstubAllGlobals()
})
async function render(tenantId = 'active', token = 'token') {
  const tenant = { id: tenantId, name: tenantId, role: 'Viewer' as const, isDefault: true }
  await act(async () =>
    root.render(
      <TestAppShell
        registry={registry}
        api={{ baseUrl: 'http://localhost', token }}
        auth={{
          userId: 'user',
          isPlatformAdmin: false,
          logout: () => {},
        }}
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
}
async function click(label: string) {
  await act(async () =>
    [...container.querySelectorAll('button')]
      .find((button) => button.textContent === label)!
      .click(),
  )
}
const reads = () => fetchMock.mock.calls.filter(([url]) => String(url).includes('/logs?'))
const text = () => container.querySelector('#app-content')!.textContent!
const output = () => container.querySelector('.log__text')?.textContent ?? ''
const button = (label: string) =>
  [...container.querySelectorAll('button')].find(({ textContent }) => textContent === label)
const wait = (milliseconds: number) =>
  act(async () => void (await vi.advanceTimersByTimeAsync(milliseconds)))
const lastCursor = () => new URL(String(reads().at(-1)![0])).searchParams.get('afterSequence')
/** The next read of a log that is followed. */
const follow = () => wait(2000)

it('follows the build without repeated lines, pauses and continues, and shows output as text', async () => {
  vi.useFakeTimers()
  pages = [page(1, '<script>untrusted()</script>\n'), page(2, 'next diagnostic\n')]
  await render()
  expect(output()).toBe('<script>untrusted()</script>\n')
  expect(container.querySelector('.log__text script')).toBeNull()
  expect(text()).toContain('Following the build.')
  await click('Pause')
  expect(text()).toContain('Paused. New lines appear after Continue.')
  const count = reads().length
  await wait(6000)
  expect(reads()).toHaveLength(count)
  await click('Continue')
  await wait(0)
  expect(lastCursor()).toBe('1')
  await follow()
  expect(output().match(/next diagnostic/g)).toHaveLength(1)
  for (const [, init] of fetchMock.mock.calls)
    expect(init?.headers).toEqual(
      expect.objectContaining({ Authorization: 'Bearer token', 'X-Pole-Tenant-ID': 'active' }),
    )
  expect(fetchMock.mock.calls.some(([, init]) => init?.method && init.method !== 'GET')).toBe(false)
})

it('joins lines that the server stored in two parts, and offers nothing to follow at the end', async () => {
  pages = [
    page(1, 'failure: missing-fi', { hasMore: true, lastSequence: 2 }),
    page(2, 'le.txt not found\n', { captureState: 'Completed' }),
  ]
  await render()
  expect(output()).toBe('failure: missing-file.txt not found\n')
  expect(text()).toContain('This is the whole log. It is stored until')
  expect(button('Pause')).toBeUndefined()
  expect(button('Continue')).toBeUndefined()
})

it('keeps the lines when a read fails, reads on after Try again and shows no server error', async () => {
  vi.useFakeTimers()
  await render()
  readFailure = true
  await follow()
  expect(output()).toContain('first diagnostic')
  expect(text()).not.toContain('raw-private-problem-canary')
  // A failed read does not repeat itself.
  const count = reads().length
  await wait(6000)
  expect(reads()).toHaveLength(count)
  pages.push(page(2, 'recovered diagnostic\n', { captureState: 'Completed' }))
  readFailure = false
  await click('Try again')
  await wait(0)
  expect(lastCursor()).toBe('1')
  expect(output()).toBe('first diagnostic\nrecovered diagnostic\n')
  expect(text()).toContain('This is the whole log.')
})

it('stops its read when it closes and ignores the late answer', async () => {
  let complete!: (response: Response) => void
  slowRead = new Promise((resolve) => {
    complete = resolve
  })
  await render()
  const old = reads()[0]
  await click('Close log')
  expect(old[1]?.signal?.aborted).toBe(true)
  await act(async () => complete(new Response(JSON.stringify(page(1, 'late-closed-canary')))))
  expect(text()).toContain('Log view closed')
  expect(text()).not.toContain('late-closed-canary')
})

it('forgets the lines of another tenant and of another build, also when they arrive late', async () => {
  vi.useFakeTimers()
  await render()
  expect(output()).toContain('first diagnostic')
  let complete!: (response: Response) => void
  slowRead = new Promise((resolve) => {
    complete = resolve
  })
  await follow()
  const old = reads().at(-1)!
  slowRead = null
  pages = [page(1, 'new-tenant-diagnostic')]
  await render('new')
  await wait(0)
  expect(old[1]?.signal?.aborted).toBe(true)
  expect(output()).toBe('new-tenant-diagnostic')
  await act(async () => complete(new Response(JSON.stringify(page(2, 'foreign-tenant-canary')))))
  expect(text()).not.toContain('foreign-tenant-canary')
  jobId = 'bbbbbbbbbbbbbbbbbbbbbbbb'
  pages = [page(1, 'new-job-diagnostic')]
  await render('new')
  await wait(0)
  expect(output()).toBe('new-job-diagnostic')
})

const longLog = (options: Partial<SourceBuildLogs> = {}) =>
  Array.from({ length: 40 }, (_, i) =>
    page(i + 1, `${i === 0 ? 'early-canary' : `line-${i + 1}-`}${'x'.repeat(8100)}\n`, {
      hasMore: i < 39,
      lastSequence: 40,
      captureState: 'Completed',
      ...options,
    }),
  )

it('keeps only the end of a long log on the page, and can show it from the beginning', async () => {
  buildStatus = 'failed'
  pages = longLog()
  await render()
  await vi.waitFor(() => expect(output()).toContain('line-40-'))
  expect(text()).toContain('Older lines are not kept on this page.')
  expect(output()).not.toContain('early-canary')
  expect(output().length).toBeLessThan(270000)

  await click('Show from the beginning')
  await vi.waitFor(() => expect(output()).toContain('early-canary'))
  expect(output()).not.toContain('line-2-')
  expect(text()).toContain('There are more lines.')
  await click('Show more lines')
  await vi.waitFor(() => expect(output()).toContain('line-2-'))
  expect(output()).not.toContain('line-3-')

  await click('Continue')
  await vi.waitFor(() => expect(output()).toContain('line-40-'))
  expect(text()).toContain('This is the whole log.')
})

it('downloads every stored line, also those that the page dropped', async () => {
  buildStatus = 'failed'
  pages = longLog()
  await render()
  await vi.waitFor(() => expect(output()).toContain('line-40-'))
  await click('Download the whole log')
  await vi.waitFor(() => expect(saved).toHaveLength(1))
  const file = await saved[0].text()
  expect(file).toBe(pages.map(({ entries }) => entries[0].text).join(''))
  // The page still shows what it showed.
  expect(output()).not.toContain('early-canary')
})

it('says so when the download fails, and saves no part of the log', async () => {
  pages = [page(1, 'only line\n', { captureState: 'Completed' })]
  await render()
  readFailure = true
  await click('Download the whole log')
  await vi.waitFor(() =>
    expect(document.body.textContent).toContain('Unable to download the build log.'),
  )
  expect(saved).toHaveLength(0)
  expect(output()).toBe('only line\n')
})

it('says nothing about a download that the reader left', async () => {
  pages = [page(1, 'only line\n', { captureState: 'Completed' })]
  await render()
  let abort = () => {}
  slowRead = new Promise((_, reject) => {
    abort = () => reject(new DOMException('Aborted', 'AbortError'))
  })
  await click('Download the whole log')
  await click('Close log')
  await act(async () => abort())
  expect(text()).toContain('Log view closed.')
  expect(document.body.textContent).not.toContain('Unable to download the build log.')
  expect(saved).toHaveLength(0)
})

it.each([
  ['Interrupted', 'building', {}, 'vPole stopped before the build ended'],
  ['Unavailable', 'failed', {}, 'vPole could not store the rest of this log.'],
  ['Unavailable', 'failed', { entries: [], lastSequence: 0 }, 'This build left no log.'],
  ['Unavailable', 'queued', { entries: [], lastSequence: 0 }, 'has not written anything yet'],
  ['Expired', 'failed', { entries: [] }, 'This log is no longer stored.'],
  ['Completed', 'failed', { truncated: true }, 'The build wrote more than vPole stores.'],
] as const)('says in words why a log is %s for a %s build', async (state, status, more, words) => {
  buildStatus = status
  pages = [page(1, 'stored line\n', { captureState: state, ...more } as Partial<SourceBuildLogs>)]
  if ('entries' in more) pages[0].nextSequence = 0
  await render()
  await vi.waitFor(() => expect(text()).toContain(words))
})

it('removes the lines when the log expires while it is open', async () => {
  vi.useFakeTimers()
  await render()
  expect(output()).toContain('first diagnostic')
  pages = [page(1, '', { entries: [], captureState: 'Expired' })]
  await follow()
  expect(text()).toContain('This log is no longer stored.')
  expect(output()).toBe('')
})

it('does not show lines after a gap, and reads the changed log from the beginning', async () => {
  vi.useFakeTimers()
  await render()
  pages = [
    page(2, '', {
      entries: [{ sequence: 3, text: 'gap-canary', stream: 'stdout', recordedAtUtc: '' }],
    }),
  ]
  await follow()
  expect(text()).toContain('The stored log changed while it was read.')
  expect(text()).not.toContain('gap-canary')
  pages = [page(1, 'another first line\n')]
  await click('Read it from the beginning')
  await wait(0)
  expect(lastCursor()).toBe('0')
  expect(output()).toBe('another first line\n')
})

it('waits for a slow read and refuses the log of another service', async () => {
  vi.useFakeTimers()
  let complete!: (response: Response) => void
  slowRead = new Promise((resolve) => {
    complete = resolve
  })
  await render()
  const first = reads()[0]
  await wait(10000)
  expect(reads()).toHaveLength(1)
  expect(first[1]?.signal?.aborted).toBe(false)
  await act(async () =>
    complete(
      new Response(
        JSON.stringify(page(1, 'wrong-resource-canary', { webServiceId: 'foreign-service' })),
      ),
    ),
  )
  expect(text()).toContain('The stored log changed')
  expect(text()).not.toContain('wrong-resource-canary')
})

it('reads no log when the build belongs to another service', async () => {
  fetchMock.mockImplementation((input) =>
    String(input).includes('/source-build-jobs/')
      ? json({
          id: jobId,
          webServiceId: 'other-service',
          branch: 'foreign-branch-canary',
          state: { status: 'failed' },
        })
      : json([]),
  )
  await render()
  expect(reads()).toHaveLength(0)
  expect(text()).toContain('This build could not be read.')
  expect(text()).not.toContain('foreign-branch-canary')
})

it('reads on after a new token and keeps the output outside the shared cache', async () => {
  vi.useFakeTimers()
  await render()
  const displayed = output()
  await render('active', 'renewed-token')
  expect(output()).toBe(displayed)
  pages = [page(2, 'next-window-canary')]
  await follow()
  const [, init] = reads().at(-1)!
  expect(lastCursor()).toBe('1')
  expect(init?.headers).toEqual(expect.objectContaining({ Authorization: 'Bearer renewed-token' }))
  expect(output()).toContain('next-window-canary')
  expect(
    JSON.stringify(
      cacheClient
        .getQueryCache()
        .getAll()
        .map((query) => query.state.data),
    ),
  ).not.toContain('next-window-canary')
  expect(cacheClient.getMutationCache().getAll()).toHaveLength(0)
})
