// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, vi } from 'vitest'
import { createAppRegistry } from '../../shell/moduleRegistry'
import { jsonResponse, strictFetch } from '../../test/http'
import { TestAppShell } from '../../test/tenantAccess'
import { withTenantAccess } from '../../test/tenantAccessFetch'
import type { TenantRole } from '../../types'
import { gitOpsModule } from './GitOpsModule'
import { NewSourcePage } from './NewSourcePage'
import { SourceListPage } from './SourceListPage'
import { SourcePage } from './SourcePage'
import { sourceSections } from './pages'
import { gitOpsRunFixture, gitOpsSourceFixture } from './testFixtures'
import type {
  AdoptionCandidate,
  GitOpsOperation,
  GitOpsPreview,
  GitOpsRun,
  GitOpsSource,
  SourceResource,
} from './types'

const registry = createAppRegistry([
  {
    ...gitOpsModule,
    views: gitOpsModule.views.map((view) => ({
      ...view,
      // Without the lazy loading of the module.
      component: SourceListPage,
      pages: {
        new: NewSourcePage,
        resource: { component: SourcePage, sections: sourceSections },
      },
    })),
  },
  // The form of a source links to it.
  {
    id: 'integrations',
    views: [
      {
        id: 'integrations',
        path: '/integrations',
        label: 'Integrations',
        component: () => null,
        navigation: { within: 'gitops' },
        access: 'tenant',
      },
    ],
  },
])
const page = <T,>(items: T[]) => ({ items, page: 1, pageSize: 50, hasMore: false })
const root = '/api/v1/gitops/sources'

interface Write {
  method: string
  path: string
  body: unknown
}

/** The GitOps pages in the real shell, with a server that a test fills and changes. */
export function gitOpsConsole() {
  const requests = strictFetch()
  const server = {} as {
    source: GitOpsSource
    run: GitOpsRun
    operations: GitOpsOperation[]
    resources: SourceResource[]
    candidates: AdoptionCandidate[]
    previews: GitOpsPreview[]
    /** The status of every GitOps read that fails now. */
    failure: number | null
    /** Answers one request instead of the rest; undefined leaves it to them. */
    answer: (method: string, path: string, query: URLSearchParams) => Promise<Response> | undefined
    writes: Write[]
    reads: string[]
  }
  let app: Root
  let container: HTMLDivElement
  let tenantId = 'tenant'

  const respond = (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(String(input))
    const path = url.pathname.replace(/\/$/, '')
    const method = init?.method ?? 'GET'
    const short = path.replace(root, '')
    if (method === 'GET') server.reads.push(short)
    else
      server.writes.push({
        method,
        path: short,
        body: init?.body ? JSON.parse(init.body as string) : url.search,
      })
    const special = server.answer(method, short, url.searchParams)
    if (special) return special
    if (path.endsWith('/git-provider-connections'))
      return jsonResponse([{ id: 'connection', technicalName: 'github', accountLogin: 'org' }])
    if (path.endsWith('/repositories'))
      return jsonResponse(page([{ id: 'repo', fullName: 'org/repo', defaultBranch: 'main' }]))
    if (path.endsWith('/branches')) return jsonResponse(page([{ name: 'main' }]))
    if (method !== 'GET' || !path.startsWith(root)) return requests.unhandled(input, init)
    if (server.failure) return jsonResponse({ title: 'private detail' }, server.failure)
    const preview = server.previews.find(({ id }) => short === `/source/previews/${id}`)
    if (preview) return jsonResponse(preview)
    switch (short) {
      case '':
        return jsonResponse(page([server.source]))
      case '/source':
        return jsonResponse(server.source)
      case '/source/resources':
        return jsonResponse({
          ...page(server.resources),
          inventoryRevision: server.source.inventory.revision,
        })
      case '/source/runs':
        return jsonResponse(page([server.run]))
      case '/source/runs/run':
        return jsonResponse(server.run)
      case '/source/runs/run/operations':
        return jsonResponse(page(server.operations))
      case '/source/previews':
        return jsonResponse(page(server.previews))
      case '/source/adoption-candidates':
        return jsonResponse(page(server.candidates))
      default:
        return /^\/source\/(runs|previews)\//.test(short)
          ? jsonResponse({ code: 'gitops.source-not-found' }, 404)
          : requests.unhandled(input, init)
    }
  }

  beforeEach(() => {
    Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
    Object.defineProperty(document, 'hidden', { configurable: true, value: false })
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
    tenantId = 'tenant'
    Object.assign(server, {
      source: structuredClone(gitOpsSourceFixture),
      run: structuredClone(gitOpsRunFixture),
      operations: [],
      resources: [],
      candidates: [],
      previews: [],
      failure: null,
      answer: () => undefined,
      writes: [],
      reads: [],
    })
    requests.reset()
    requests.fetch.mockImplementation(respond)
    vi.stubGlobal('fetch', withTenantAccess(requests.fetch))
    container = document.createElement('div')
    document.body.append(container)
    app = createRoot(container)
  })
  afterEach(async () => {
    await act(async () => app.unmount())
    container.remove()
    requests.verify()
    vi.unstubAllGlobals()
  })

  const settle = async () => {
    for (let i = 0; i < 6; i++)
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 0))
      })
  }
  const render = async (role: TenantRole = 'Owner') => {
    const tenant = { id: tenantId, name: 'Tenant', role, isDefault: true }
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
  const shown = (node: Element) => !node.closest('[hidden]')
  const find = <T extends Element>(selector: string, label: string) =>
    [...container.querySelectorAll<T>(selector)]
      .filter(shown)
      .find((node) => node.textContent?.trim() === label)
  const button = (label: string) => find<HTMLButtonElement>('button', label)
  const control = (label: string) =>
    [...container.querySelectorAll('label.field')]
      .filter(shown)
      .find((node) => node.querySelector('.field__label')?.textContent === label)
      ?.querySelector<HTMLInputElement | HTMLSelectElement>('input,select')
  const setHidden = async (hidden: boolean) => {
    Object.defineProperty(document, 'hidden', { configurable: true, value: hidden })
    await act(async () => document.dispatchEvent(new Event('visibilitychange')))
    await settle()
  }

  return {
    server,
    settle,
    render,
    async open(path: string, role?: TenantRole) {
      window.history.replaceState({}, '', path)
      await render(role)
    },
    /** Shows another tenant in the same tab. */
    async switchTenant() {
      tenantId = 'other'
      await render()
    },
    setHidden,
    /** Reads everything again, as a return to the browser tab does. */
    async refresh() {
      await setHidden(true)
      await setHidden(false)
    },
    button,
    control,
    dialog: () => container.querySelector('dialog[open]'),
    link: (label: string) => find<HTMLAnchorElement>('a', label),
    row: (testId: string) => container.querySelector(`[data-testid="${testId}"]`),
    status: () => container.querySelector('[data-testid="source-status"]')?.textContent,
    all: (selector: string) => [...container.querySelectorAll(selector)].filter(shown),
    text: () =>
      [...container.querySelectorAll('.page')]
        .map((node) => {
          const copy = node.cloneNode(true) as Element
          copy.querySelectorAll('[hidden]').forEach((part) => part.remove())
          return copy.textContent
        })
        .join(' '),
    async click(label: string) {
      const node = button(label) ?? find<HTMLElement>('a, [role="menuitem"]', label)
      if (!node) throw new Error(`Nothing to click with the text “${label}”.`)
      await act(async () => node.click())
      await settle()
    },
    /** A button of the open dialog; the page behind it can have one with the same text. */
    async confirm(label: string) {
      const node = [...container.querySelectorAll<HTMLButtonElement>('dialog button')].find(
        (item) => item.textContent === label,
      )
      if (!node) throw new Error(`The dialog has no button “${label}”.`)
      await act(async () => node.click())
      await settle()
    },
    async check(selector = 'dialog input[type=checkbox]') {
      await act(async () => container.querySelector<HTMLInputElement>(selector)!.click())
      await settle()
    },
    async fill(label: string, value: string) {
      const node = control(label)
      if (!node) throw new Error(`No field “${label}”.`)
      const prototype =
        node instanceof HTMLSelectElement ? HTMLSelectElement.prototype : HTMLInputElement.prototype
      await act(async () => {
        Object.getOwnPropertyDescriptor(prototype, 'value')!.set!.call(node, value)
        node.dispatchEvent(
          new Event(node instanceof HTMLSelectElement ? 'change' : 'input', { bubbles: true }),
        )
      })
      await settle()
    },
    async submit() {
      await act(async () =>
        [...container.querySelectorAll('form')]
          .filter(shown)[0]
          .dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })),
      )
      await settle()
    },
  }
}
