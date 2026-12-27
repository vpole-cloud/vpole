// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { inMenu } from '../test/inMenu'
import { act, lazy, useEffect, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AppShell } from './AppShell'
import { useAppServices } from './AppContext'
import { createAppRegistry } from './moduleRegistry'
import { groupPermission } from './permissions'
import { accessFor } from '../test/permissionCatalog'
import { ConfirmationDialog, Field } from '../ui/components'
import type { AppModule, AppServices } from './contracts'
import type { Tenant } from '../types'

let container: HTMLDivElement
let root: Root
const auth: AppServices['auth'] = {
  userId: 'user-a',
  userName: 'Developer',
  isPlatformAdmin: false,
  logout: vi.fn(),
}
const tenant = (id: string): Tenant => ({ id, name: id, role: 'Owner', isDefault: true })
function tenants(id: string) {
  return {
    items: [tenant(id)],
    activeTenant: tenant(id),
    activeTenantId: id,
    status: 'success' as const,
    error: '',
    selectTenant: vi.fn(),
  }
}
const button = (label: string) =>
  [...container.querySelectorAll('button')].find((node) => node.textContent === label)!
const link = (label: string) =>
  [...container.querySelectorAll('a')].find((node) => node.textContent === label)!
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true })
  localStorage.clear()
  window.history.replaceState({}, '', '/')
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})
afterEach(async () => {
  await act(async () => {
    root.unmount()
  })
  container.remove()
  vi.restoreAllMocks()
})

describe('app module composition', () => {
  it('blocks Overview with zero memberships and preserves platform/account access', async () => {
    const registry = createAppRegistry([
      {
        id: 'home',
        views: [
          {
            id: 'overview',
            label: 'Overview',
            path: '/',
            navigation: inMenu,
            component: () => <p>Tenant summary resources</p>,
            access: 'tenant',
          },
        ],
      },
      {
        id: 'members',
        views: [
          {
            id: 'members',
            label: 'Members',
            path: '/members',
            navigation: inMenu,
            component: () => <p>Private members</p>,
            access: 'tenant',
          },
        ],
      },
      {
        id: 'platform',
        views: [
          {
            id: 'platform',
            label: 'Platform',
            path: '/platform',
            navigation: inMenu,
            component: () => <p>Platform administration</p>,
            access: 'authenticated',
          },
        ],
      },
    ])
    const check = vi.fn(async (): Promise<Tenant[] | null> => [])
    const empty = {
      ...tenants('alpha'),
      items: [],
      activeTenant: null,
      activeTenantId: '',
      // A background read runs, and the page must not depend on it.
      status: 'loading' as const,
      none: { check, failure: 'The server did not answer.' },
    }
    const platformAuth = { ...auth, isPlatformAdmin: true, email: 'root@example.test' }
    await act(async () =>
      root.render(
        <AppShell
          registry={registry}
          auth={platformAuth}
          api={{ baseUrl: '/api' }}
          tenants={empty}
        />,
      ),
    )
    expect(container.querySelector('h1')?.textContent).toBe('You have no tenant yet')
    expect(container.textContent).toContain('Ask an owner to invite root@example.test.')
    expect(document.title).toBe('You have no tenant yet · vPole')
    expect(container.textContent).not.toContain('Tenant summary resources')
    expect(link('Members')).toBeUndefined()
    const result = container.querySelector('p.entry__result[role="status"]')!
    button('Check again').focus()
    await act(async () => button('Check again').click())
    expect(result.textContent).toContain('Still no tenant.')
    expect(container.querySelector('[role="alert"]')).toBeNull()
    expect(document.activeElement).toBe(button('Check again'))
    check.mockResolvedValueOnce(null)
    await act(async () => button('Check again').click())
    expect(container.querySelector('[role="alert"]')?.textContent).toBe(
      'The server did not answer.',
    )
    expect(result.isConnected && result.textContent).toBe('')
    // A later background read answers, so its answer replaces the failure.
    await act(async () =>
      root.render(
        <AppShell
          registry={registry}
          auth={platformAuth}
          api={{ baseUrl: '/api' }}
          tenants={{ ...empty, none: { check, failure: '' } }}
        />,
      ),
    )
    expect(container.querySelector('[role="alert"]')).toBeNull()
    expect(result.textContent).toContain('Still no tenant.')
    await act(async () => button('Sign out').click())
    expect(auth.logout).toHaveBeenCalledTimes(1)

    await act(async () => link('Open the platform pages').click())
    expect(container.textContent).toContain('Platform administration')
    expect(link('Members')).toBeUndefined()
    await act(async () => container.querySelector<HTMLElement>('.user-menu button')!.click())
    expect(button('Sign out')).toBeDefined()
    await act(async () =>
      root.render(
        <AppShell
          registry={registry}
          auth={platformAuth}
          api={{ baseUrl: '/api' }}
          tenants={tenants('alpha')}
        />,
      ),
    )
    expect(link('Members')).toBeDefined()
    await act(async () => link('Overview').click())
    expect(container.textContent).toContain('Tenant summary resources')
  })

  it('keeps control names separate from hints and preserves existing validation descriptions', async () => {
    await act(async () =>
      root.render(
        <>
          <p id="validation">Choose an enabled target.</p>
          <Field label="Target" hint="Inventory belongs to this cluster.">
            <select aria-describedby="validation">
              <option>East</option>
            </select>
          </Field>
        </>,
      ),
    )
    const control = container.querySelector('select')!
    const name = document.getElementById(control.getAttribute('aria-labelledby')!)!.textContent
    expect(name).toBe('Target')
    const descriptions = control
      .getAttribute('aria-describedby')!
      .split(' ')
      .map((id) => document.getElementById(id)?.textContent)
    expect(descriptions).toEqual([
      'Choose an enabled target.',
      'Inventory belongs to this cluster.',
    ])
  })
  it('preserves explicit accessible names while attaching field hints', async () => {
    await act(async () =>
      root.render(
        <>
          <p id="custom-name">Group page size</p>
          <Field label="Per page" hint="Service inventory size.">
            <select aria-label="Services per page">
              <option>8</option>
            </select>
          </Field>
          <Field label="Per page" hint="Group inventory size.">
            <select aria-labelledby="custom-name">
              <option>8</option>
            </select>
          </Field>
        </>,
      ),
    )
    const [services, groups] = [...container.querySelectorAll('select')]
    expect(services.getAttribute('aria-label')).toBe('Services per page')
    expect(services.hasAttribute('aria-labelledby')).toBe(false)
    expect(groups.getAttribute('aria-labelledby')).toBe('custom-name')
    expect(document.getElementById(services.getAttribute('aria-describedby')!)?.textContent).toBe(
      'Service inventory size.',
    )
    expect(document.getElementById(groups.getAttribute('aria-describedby')!)?.textContent).toBe(
      'Group inventory size.',
    )
  })
  it('names controls with validation or action siblings independently of hint and error text', async () => {
    await act(async () =>
      root.render(
        <>
          <Field label="Name" hint="Use lowercase letters.">
            <input />
            {false}
          </Field>
          <Field label="Value" hint="Values stay write-only.">
            <input aria-describedby="value-error" />
            <span id="value-error">A value is required.</span>
            <button type="button">Use empty value</button>
          </Field>
          <Field label="Per page" hint="Service inventory size.">
            <select aria-label="Services per page">
              <option>8</option>
            </select>
            <span>Validation</span>
          </Field>
        </>,
      ),
    )
    const [name, value] = [...container.querySelectorAll('input')]
    expect(document.getElementById(name.getAttribute('aria-labelledby')!)?.textContent).toBe('Name')
    expect(document.getElementById(name.getAttribute('aria-describedby')!)?.textContent).toBe(
      'Use lowercase letters.',
    )
    expect(document.getElementById(value.getAttribute('aria-labelledby')!)?.textContent).toBe(
      'Value',
    )
    expect(
      value
        .getAttribute('aria-describedby')!
        .split(' ')
        .map((id) => document.getElementById(id)?.textContent),
    ).toEqual(['A value is required.', 'Values stay write-only.'])
    const select = container.querySelector('select')!
    expect(select.getAttribute('aria-label')).toBe('Services per page')
    expect(select.hasAttribute('aria-labelledby')).toBe(false)
    expect(document.getElementById(select.getAttribute('aria-describedby')!)?.textContent).toBe(
      'Service inventory size.',
    )
    expect(container.querySelector('button')!.textContent).toBe('Use empty value')
  })
  it('loads a deferred module in the current tenant after a scope change', async () => {
    window.history.replaceState({}, '', '/deferred')
    let release!: () => void
    const pending = new Promise<void>((resolve) => {
      release = resolve
    })
    const observed: string[] = []
    const Deferred = lazy(async () => {
      await pending
      return {
        default: function Loaded() {
          const { tenant } = useAppServices()
          observed.push(tenant.active!.id)
          return <p>Deferred tenant: {tenant.active!.id}</p>
        },
      }
    })
    const registry = createAppRegistry([
      {
        id: 'deferred',
        views: [
          {
            id: 'deferred',
            label: 'Deferred',
            path: '/deferred',
            navigation: inMenu,
            component: Deferred,
            access: 'tenant',
          },
        ],
      },
    ])
    const render = (id: string) =>
      root.render(
        <AppShell
          registry={registry}
          auth={auth}
          api={{ baseUrl: '/api' }}
          tenants={tenants(id)}
        />,
      )
    await act(async () => render('alpha'))
    expect(container.textContent).toContain('Loading view…')
    await act(async () => render('beta'))
    await act(async () => {
      release()
    })
    expect(container.textContent).toContain('Deferred tenant: beta')
    expect(observed).not.toContain('alpha')
  })

  it('contains a failed module download and permits navigation to another view', async () => {
    window.history.replaceState({}, '', '/broken')
    vi.spyOn(console, 'error').mockImplementation(() => {})
    const Broken = lazy(async () => {
      throw new Error('internal chunk diagnostic')
    })
    const registry = createAppRegistry([
      {
        id: 'home',
        views: [
          {
            id: 'broken',
            label: 'Broken',
            path: '/broken',
            navigation: inMenu,
            component: Broken,
            access: 'tenant',
          },
          {
            id: 'overview',
            label: 'Overview',
            path: '/',
            navigation: inMenu,
            component: () => <p>Available view</p>,
            access: 'tenant',
          },
        ],
      },
    ])
    await act(async () =>
      root.render(
        <AppShell
          registry={registry}
          auth={auth}
          api={{ baseUrl: '/api' }}
          tenants={tenants('alpha')}
        />,
      ),
    )
    expect(container.textContent).toContain('This view could not be loaded.')
    expect(container.textContent).not.toContain('internal chunk diagnostic')
    await act(async () => link('Overview').click())
    expect(container.textContent).toContain('Available view')
  })
  it('passes the resource of the path to a view that keeps its resources in tabs', async () => {
    window.history.replaceState({}, '', '/widgets/widget')
    function Widget() {
      const { navigation } = useAppServices()
      const params = new URLSearchParams(navigation.search)
      return (
        <p>
          Widget {params.get('resource')} / {params.get('section')}
        </p>
      )
    }
    const registry = createAppRegistry([
      {
        id: 'widgets',
        views: [
          {
            id: 'widgets',
            label: 'Widgets',
            path: '/widgets',
            navigation: inMenu,
            component: Widget,
            workspace: { defaultSection: 'overview' },
            access: 'tenant',
          },
        ],
        resourceTypes: [{ id: 'test/widget', label: 'Widget', viewId: 'widgets' }],
      },
    ])
    await act(async () =>
      root.render(
        <AppShell
          registry={registry}
          auth={auth}
          api={{ baseUrl: '/api' }}
          tenants={tenants('alpha')}
        />,
      ),
    )
    expect(container.textContent).toContain('Widget widget / overview')
    expect(window.location.pathname).toBe('/widgets/widget')
  })
  it('reports an unknown address and recovers from it', async () => {
    window.history.replaceState({}, '', '/removed-provider/old-resource')
    const registry = createAppRegistry([
      {
        id: 'home',
        views: [
          {
            id: 'overview',
            label: 'Overview',
            path: '/',
            navigation: inMenu,
            component: () => <p>Home</p>,
            access: 'tenant',
          },
        ],
      },
    ])
    await act(async () => {
      root.render(
        <AppShell
          registry={registry}
          auth={auth}
          api={{ baseUrl: '/api' }}
          tenants={tenants('alpha')}
        />,
      )
    })
    expect(container.textContent).toContain('Page not found.')
    await act(async () => {
      link('Open overview').click()
    })
    expect(container.textContent).toContain('Home')
    expect(window.location.pathname).toBe('/')
  })

  it('navigates an independent module and passes current services to its view and command', async () => {
    const command = vi.fn()
    function ExtraView() {
      const { api, tenant: activeTenant, theme } = useAppServices()
      return (
        <p>
          {api.baseUrl} / {activeTenant.active?.id} / {theme.value}
        </p>
      )
    }
    const extra: AppModule = {
      id: 'extra',
      views: [
        {
          id: 'extra',
          label: 'Test resource',
          path: '/extra',
          navigation: inMenu,
          component: ExtraView,
          access: 'tenant',
        },
      ],
      resourceTypes: [{ id: 'test/resource', label: 'Test', viewId: 'extra' }],
      commands: [{ id: 'test.command', label: 'Run test', viewId: 'extra', run: command }],
    }
    const registry = createAppRegistry([
      {
        id: 'home',
        views: [
          {
            id: 'overview',
            label: 'Overview',
            path: '/',
            navigation: inMenu,
            component: () => <p>Home</p>,
            access: 'tenant',
          },
        ],
      },
      extra,
    ])
    await act(async () => {
      root.render(
        <AppShell
          registry={registry}
          auth={auth}
          api={{ baseUrl: '/api', token: 'test-token' }}
          tenants={tenants('alpha')}
        />,
      )
    })
    const tenantMenu = container.querySelector('[data-testid="tenant-menu"]')!
    expect(tenantMenu.querySelector('button')?.getAttribute('aria-label')).toBe('Tenant: alpha')
    expect(tenantMenu.textContent).toBe('AalphaOwner · Default')
    await act(async () => {
      link('Test resource').click()
    })
    expect(container.textContent).toContain('/api / alpha / light')
    expect(window.location.pathname + window.location.search).toBe('/extra')
    await act(async () => {
      button('Run test').click()
    })
    expect(command).toHaveBeenCalledWith(
      expect.objectContaining({ api: { baseUrl: '/api', token: 'test-token', tenantId: 'alpha' } }),
    )
    await act(async () => container.querySelector<HTMLElement>('.user-menu button')!.click())
    await act(async () => {
      button('Dark').click()
    })
    expect(document.documentElement.dataset.theme).toBe('dark')
    expect(container.textContent).toContain('/api / alpha / dark')
    expect(localStorage.getItem('pole.console.theme')).toBe('dark')
  })

  it('authorizes actions from the tenant access read and never from the role name', async () => {
    window.history.replaceState({}, '', '/extra')
    const write = groupPermission('pole/redis.write')
    function Permissions() {
      const { tenant: current } = useAppServices()
      return <p>{current.can(write) ? 'writer' : 'reader'}</p>
    }
    const registry = createAppRegistry([
      {
        id: 'extra',
        views: [
          {
            id: 'extra',
            label: 'Extra',
            path: '/extra',
            navigation: inMenu,
            component: Permissions,
            access: 'tenant',
          },
        ],
        commands: [
          {
            id: 'extra.write',
            label: 'Write extra',
            viewId: 'extra',
            available: ({ tenant: current }) => current.can(write),
            run: vi.fn(),
          },
        ],
      },
    ])
    let answer = accessFor('alpha', 'Viewer')
    const fetchMock = vi.fn<(input: RequestInfo | URL, init?: RequestInit) => Promise<Response>>(
      async () => Response.json(answer),
    )
    vi.stubGlobal('fetch', fetchMock)
    const render = (role: Tenant['role']) =>
      act(async () => {
        root.render(
          <AppShell
            registry={registry}
            auth={auth}
            api={{ baseUrl: '/api', token: 'test-token' }}
            tenants={{
              ...tenants('alpha'),
              items: [{ ...tenant('alpha'), role }],
              activeTenant: { ...tenant('alpha'), role },
            }}
          />,
        )
      })
    try {
      // Discovery reports Owner, but the API answers Viewer permissions: the answer wins.
      await render('Owner')
      expect(container.textContent).toContain('reader')
      expect(container.textContent).not.toContain('Write extra')
      const [url, init] = fetchMock.mock.calls[0]
      expect(String(url)).toBe('/api/api/v1/tenants/alpha/access')
      expect(new Headers(init?.headers).has('X-Pole-Tenant-ID')).toBe(false)
      expect(new Headers(init?.headers).get('Authorization')).toBe('Bearer test-token')
      answer = accessFor('alpha', 'Member')
      await render('Member')
      expect(container.textContent).toContain('writer')
      expect(container.textContent).toContain('Write extra')
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it.each(['module', 'view', 'resource type', 'command'])(
    'rejects duplicate %s identifiers with a useful diagnostic',
    (category) => {
      const view = {
        id: 'view',
        label: 'View',
        path: '/view',
        navigation: inMenu,
        component: () => null,
        access: 'tenant' as const,
      }
      const first: AppModule = { id: 'first', views: [view] }
      const second: AppModule = {
        id: 'second',
        views: [{ ...view, id: 'second-view', path: '/second' }],
      }
      if (category === 'module') second.id = first.id
      if (category === 'view') second.views = [{ ...view, path: '/other' }]
      if (category === 'resource type')
        first.resourceTypes = second.resourceTypes = [
          { id: 'resource', label: 'Resource', viewId: view.id },
        ]
      if (category === 'command')
        first.commands = second.commands = [
          { id: 'command', label: 'Command', viewId: view.id, run: () => {} },
        ]
      expect(() => createAppRegistry([first, second])).toThrow(
        `Duplicate app ${category} identifier`,
      )
    },
  )

  it('rejects a resource registration pointing at a missing view', () => {
    expect(() =>
      createAppRegistry([
        {
          id: 'broken',
          views: [],
          resourceTypes: [{ id: 'resource', label: 'Resource', viewId: 'missing' }],
        },
      ]),
    ).toThrow('references missing view missing')
  })

  it('rejects an article with a repeated or reserved ID, or about a missing view', () => {
    const article = (id: string, viewId = 'articles') => ({
      id,
      title: id,
      summary: id,
      group: 'Basics' as const,
      viewId,
      load: () => Promise.reject(new Error('Not used.')),
    })
    const register =
      (...articles: ReturnType<typeof article>[]) =>
      () =>
        createAppRegistry([
          {
            id: 'articles',
            views: [
              {
                id: 'articles',
                label: 'Articles',
                path: '/articles',
                navigation: inMenu,
                component: () => null,
                access: 'authenticated',
              },
            ],
            articles,
          },
        ])
    expect(register(article('one'), article('two'))).not.toThrow()
    expect(register(article('one'), article('one'))).toThrow(
      'Duplicate app article identifier: one',
    )
    expect(register(article('one', 'missing'))).toThrow('references missing view missing')
    for (const id of ['new', 'create', 'catalog', 'One', 'a/b'])
      expect(register(article(id))).toThrow(`invalid identifier: ${id}`)
  })

  it('rejects a view within one that has no entry in the menu', () => {
    const within = (id: string, outer: string) => ({
      id,
      label: id,
      path: `/${id}`,
      navigation: { within: outer },
      component: () => null,
      access: 'tenant' as const,
    })
    const rejected = 'App view inner is within outer, which has no entry in the menu.'
    expect(() => createAppRegistry([{ id: 'broken', views: [within('inner', 'outer')] }])).toThrow(
      rejected,
    )
    expect(() =>
      createAppRegistry([
        { id: 'broken', views: [within('inner', 'outer'), within('outer', 'missing')] },
      ]),
    ).toThrow(rejected)
  })

  it('remounts tenant views and ignores previous-tenant results and notifications', async () => {
    window.history.replaceState({}, '', '/async')
    let completeOld!: () => void
    const oldResult = new Promise<void>((resolve) => {
      completeOld = resolve
    })
    function AsyncView() {
      const services = useAppServices()
      const id = services.tenant.active!.id
      const publish = services.notifications.publish
      const [value, setValue] = useState('loading')
      useEffect(() => {
        void (id === 'alpha' ? oldResult : Promise.resolve()).then(() => {
          setValue(id)
          publish(`Loaded ${id}`)
        })
        // This test provider deliberately leaves its old read running to exercise the shell boundary.
      }, [id, publish])
      return <p>Result: {value}</p>
    }
    const registry = createAppRegistry([
      {
        id: 'async',
        views: [
          {
            id: 'async',
            label: 'Async',
            path: '/async',
            navigation: inMenu,
            component: AsyncView,
            access: 'tenant',
          },
        ],
      },
    ])
    const render = (id: string) =>
      root.render(
        <AppShell
          registry={registry}
          auth={auth}
          api={{ baseUrl: '/api' }}
          tenants={tenants(id)}
        />,
      )
    await act(async () => {
      render('alpha')
    })
    await act(async () => {
      render('beta')
    })
    expect(container.textContent).toContain('Result: beta')
    await act(async () => {
      completeOld()
    })
    expect(container.textContent).toContain('Result: beta')
    expect(container.textContent).toContain('Loaded beta')
    expect(container.textContent).not.toContain('Loaded alpha')
  })

  it('clears existing notifications when the account changes', async () => {
    window.history.replaceState({}, '', '/notice')
    function NoticeProbe() {
      const { tenant: activeTenant, notifications } = useAppServices()
      const publish = notifications.publish
      const id = activeTenant.active?.id
      useEffect(() => {
        if (id) publish(`Notice for ${id}`)
      }, [id, publish])
      return <p>Context: {id}</p>
    }
    const registry = createAppRegistry([
      {
        id: 'notice',
        views: [
          {
            id: 'notice',
            label: 'Notice',
            path: '/notice',
            navigation: inMenu,
            component: NoticeProbe,
            access: 'tenant',
          },
        ],
      },
    ])
    const render = (userId: string) =>
      root.render(
        <AppShell
          registry={registry}
          auth={{ ...auth, userId }}
          api={{ baseUrl: '/api' }}
          tenants={tenants(userId === 'user-a' ? 'alpha' : 'beta')}
        />,
      )
    await act(async () => {
      render('user-a')
    })
    expect(container.textContent).toContain('Notice for alpha')
    await act(async () => {
      render('user-b')
    })
    expect(container.textContent).not.toContain('Notice for alpha')
    expect(container.textContent).toContain('Notice for beta')
  })
})

it('focuses cancel and restores focus after keyboard dismissal of a confirmation', async () => {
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
  function DialogProbe() {
    const [open, setOpen] = useState(false)
    return (
      <>
        <button onClick={() => setOpen(true)}>Delete resource</button>
        {open && (
          <ConfirmationDialog
            title="Delete resource?"
            confirmLabel="Delete"
            onCancel={() => setOpen(false)}
            onConfirm={() => {}}
          >
            This removes the resource.
          </ConfirmationDialog>
        )}
      </>
    )
  }
  await act(async () => {
    root.render(<DialogProbe />)
  })
  button('Delete resource').focus()
  await act(async () => {
    button('Delete resource').click()
  })
  expect(document.activeElement?.textContent).toBe('Cancel')
  await act(async () => {
    container.querySelector('dialog')!.dispatchEvent(new Event('cancel', { cancelable: true }))
  })
  expect(container.querySelector('dialog')).toBeNull()
  expect(document.activeElement?.textContent).toBe('Delete resource')
})

it('opens global commands by Ctrl+K and closes with Escape while restoring header focus', async () => {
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
  const registry = createAppRegistry([
    {
      id: 'home',
      views: [
        {
          id: 'overview',
          label: 'Overview',
          path: '/',
          navigation: inMenu,
          component: () => <p>Home</p>,
          access: 'tenant',
        },
      ],
    },
  ])
  await act(async () =>
    root.render(
      <AppShell
        registry={registry}
        auth={auth}
        api={{ baseUrl: '/api' }}
        tenants={tenants('alpha')}
      />,
    ),
  )
  const opener = container.querySelector<HTMLButtonElement>('[aria-label="Search and commands"]')!
  opener.focus()
  await act(async () =>
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true })),
  )
  expect(container.querySelector('dialog')).not.toBeNull()
  expect(document.activeElement?.getAttribute('role')).toBe('combobox')
  await act(async () =>
    container
      .querySelector('dialog')!
      .dispatchEvent(new Event('cancel', { bubbles: true, cancelable: true })),
  )
  expect(container.querySelector('dialog')).toBeNull()
  expect(document.activeElement).toBe(opener)
})

it('constructs resource links with only the destination fragment and clears it on ordinary navigation', async () => {
  function Links() {
    const { navigation } = useAppServices()
    const resource = { resourceTypeId: 'test/resource', resourceId: 'next' }
    return (
      <>
        <a href={navigation.resourceHref(resource)}>Plain resource</a>
        <a
          href={navigation.resourceHref({ ...resource, section: 'builds', fragment: 'build-new' })}
        >
          Selected build
        </a>
        <button onClick={() => navigation.openResource(resource)}>Open plain resource</button>
      </>
    )
  }
  const registry = createAppRegistry([
    {
      id: 'links',
      views: [
        {
          id: 'links',
          label: 'Links',
          path: '/links',
          navigation: inMenu,
          component: Links,
          workspace: { defaultSection: 'overview' },
          access: 'tenant',
        },
      ],
      resourceTypes: [{ id: 'test/resource', label: 'Resource', viewId: 'links' }],
    },
  ])
  window.history.replaceState({}, '', '/links#build-old')
  await act(async () =>
    root.render(
      <AppShell
        registry={registry}
        auth={auth}
        api={{ baseUrl: '/api' }}
        tenants={tenants('alpha')}
      />,
    ),
  )
  const links = [...container.querySelectorAll<HTMLAnchorElement>('a')]
  expect(new URL(links.find((link) => link.textContent === 'Plain resource')!.href).hash).toBe('')
  expect(new URL(links.find((link) => link.textContent === 'Selected build')!.href).hash).toBe(
    '#build-new',
  )
  await act(async () => button('Open plain resource').click())
  expect(window.location.hash).toBe('')
  expect(window.location.pathname).toBe('/links/next')
})
