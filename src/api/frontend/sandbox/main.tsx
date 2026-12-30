// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Replaces src/main.tsx when the dev server runs in sandbox mode; see vitePlugin.ts.
import type { ReactNode } from 'react'
import { createRoot } from 'react-dom/client'
import type { AppView, Theme } from '../src/shell/contracts'
import type { UiTestIdentity } from '../src/test/uiTestKeycloak'
import { currentState, watchRequests } from './browser'
import { Panel } from './Panel'
import { sandboxMarker, type SandboxState } from './state'

const identities: Record<SandboxState['user'], UiTestIdentity> = {
  owner: { subject: 'user-ada', username: 'ada' },
  viewer: { subject: 'user-vera', username: 'vera' },
  // The address that the sandbox invitation is for.
  newcomer: { subject: 'user-new', username: 'new.colleague', email: 'new.colleague@example.com' },
  administrator: { subject: 'user-root', username: 'root', roles: ['pole-platform-admin'] },
}

const render = (page: ReactNode) => createRoot(document.getElementById('root')!).render(page)

async function start() {
  watchRequests()
  const state = currentState()
  const components = window.location.pathname === '/sandbox/components'
  if (components && window.parent !== window) {
    const { Components } = await import('./ComponentsPage')
    const { SessionQueries } = await import('../src/data/SessionQueries')
    const theme: Theme = window.location.search.includes('theme=dark') ? 'dark' : 'light'
    document.documentElement.dataset.theme = theme
    return render(
      <SessionQueries identity="sandbox-components">
        <Components theme={theme} />
      </SessionQueries>,
    )
  }
  const host = document.createElement('div')
  host.id = sandboxMarker
  document.body.append(host)
  createRoot(host).render(<Panel state={state} components={components} />)
  if (components) {
    const { Themes } = await import('./ComponentsPage')
    return render(<Themes />)
  }
  window.__POLE_UI_TEST__ = { identity: identities[state.user] }
  const { appRegistry } = await import('../src/modules')
  // The mockup of issue #494 stands in the real shell, but only for somebody who opens its address.
  if (window.location.pathname.startsWith('/deletion-mockup')) {
    const { deletionMockupView } = await import('./deletionMockupView')
    ;(appRegistry.views as AppView[]).push(deletionMockupView)
  }
  window.__POLE_SANDBOX__ = {
    views: appRegistry.views.map(({ id, label, path, access, navigation }) => ({
      id,
      label,
      path,
      access,
      ...('within' in navigation && { within: navigation.within }),
      ...('topBar' in navigation && { topBar: true }),
    })),
    resourceTypes: appRegistry.resourceTypes.map(({ id, viewId }) => ({ id, viewId })),
    articles: appRegistry.articles.map(({ id }) => id),
  }
  await import('../src/main')
}

void start()
