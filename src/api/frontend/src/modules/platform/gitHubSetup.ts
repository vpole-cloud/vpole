// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const handoffKey = 'pole.github.setup-handoff'

/** What the server gives the console after GitHub: the setup token, and the account just installed. */
export interface GitHubSetup {
  token: string
  /** Only chooses an account in the list, because anyone can change the address that brought it. */
  installationId: string
}

const parse = (fragment: string): GitHubSetup | null => {
  const values = new URLSearchParams(fragment)
  const token = values.get('github-setup')
  return token ? { token, installationId: values.get('installation') ?? '' } : null
}

// Runs before Keycloak.init(), which would send the whole address to the identity provider. A sign-in
// or a reload leaves the page, so the setup waits in this tab's storage. Its address keeps
// `github=choose`; a page that loads with any other address drops a setup that was not finished.
function capture(): GitHubSetup | null {
  const fragment = window.location.hash.slice(1)
  const returned = parse(fragment)
  const choosing = new URLSearchParams(window.location.search).get('github') === 'choose'
  try {
    if (returned) sessionStorage.setItem(handoffKey, fragment)
    else if (choosing) return parse(sessionStorage.getItem(handoffKey) ?? '')
    else sessionStorage.removeItem(handoffKey)
  } catch {
    /* Without storage the setup lasts as long as the page. */
  }
  if (returned) {
    const url = new URL(window.location.href)
    url.hash = ''
    window.history.replaceState(window.history.state, '', url)
  }
  return returned
}

let setup = capture()

export const currentGitHubSetup = () => setup

/** Forgets a setup that is spent or can no longer be used. */
export function endGitHubSetup() {
  setup = null
  try {
    sessionStorage.removeItem(handoffKey)
  } catch {
    /* Nothing was stored. */
  }
}
