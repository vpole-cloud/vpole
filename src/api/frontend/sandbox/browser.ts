// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { formatStateCookie, problemHeader, stateFromCookies, type SandboxState } from './state'

/** What the sandbox tells a UI test: everything the console can open. */
export interface SandboxCatalog {
  /** A view `within` another one is opened from its pages, and one in the `topBar` from there. */
  views: {
    id: string
    label: string
    path: string
    access: string
    within?: string
    topBar?: boolean
  }[]
  articles: string[]
  resourceTypes: { id: string; viewId: string }[]
}
declare global {
  interface Window {
    __POLE_SANDBOX__?: SandboxCatalog
  }
}

export const currentState = () => stateFromCookies(document.cookie)

export const storeState = (state: SandboxState) => {
  document.cookie = formatStateCookie(state)
}

export interface SandboxProblem {
  request: string
  text: string
}
const problemEvent = 'pole:sandbox-problem'
let problems: readonly SandboxProblem[] = []

/** The problems of this page's requests, for `useSyncExternalStore`. */
export const currentProblems = () => problems
export const subscribeToProblems = (changed: () => void) => {
  window.addEventListener(problemEvent, changed)
  return () => window.removeEventListener(problemEvent, changed)
}

/**
 * Collects the problems of this page's own requests; another tab reports its own. A frame of the
 * component page has no panel, so it announces them to the page around it.
 */
export const watchRequests = () => {
  window.addEventListener(problemEvent, (event) => {
    const { detail } = event as CustomEvent<SandboxProblem>
    if (!problems.some(({ request, text }) => request === detail.request && text === detail.text))
      problems = [...problems, detail]
  })
  const send = window.fetch.bind(window)
  window.fetch = async (input, init) => {
    const response = await send(input, init)
    const text = response.headers.get(problemHeader)
    if (text) {
      const { pathname, search } = new URL(response.url)
      const method = init?.method ?? (input instanceof Request ? input.method : 'GET')
      const detail = { request: `${method} ${pathname}${search}`, text: decodeURIComponent(text) }
      window.parent.dispatchEvent(new CustomEvent(problemEvent, { detail }))
    }
    return response
  }
}
