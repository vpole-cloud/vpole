// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

const handoffKey = 'pole.github.confirmation-handoff'
const parameter = 'github-confirmation'

// Runs before Keycloak.init(), which would send the whole address to the identity provider. A sign-in
// leaves the page, so the token waits for the return in this tab's storage. The return keeps
// `github=confirm`; any other address drops a token that was never sent.
function capture(): string {
  const linked = new URLSearchParams(window.location.hash.slice(1)).get(parameter)
  const confirming = new URLSearchParams(window.location.search).get('github') === 'confirm'
  try {
    if (linked !== null) sessionStorage.setItem(handoffKey, linked)
    else if (confirming) return sessionStorage.getItem(handoffKey) ?? ''
    else sessionStorage.removeItem(handoffKey)
  } catch {
    /* Without storage the confirmation works only when no sign-in is needed. */
  }
  if (linked !== null)
    window.history.replaceState(
      window.history.state,
      '',
      `${window.location.pathname}${window.location.search}`,
    )
  return linked ?? ''
}

let token = capture()
let running: { scope: string; result: Promise<string> } | null = null

export const hasGitHubConfirmation = () => token !== ''

/**
 * Spends the captured token once. A repeated call for the same scope joins the running request, so an
 * effect that React runs twice does not report the spent token as a failure.
 */
export function confirmGitHubSetup(
  scope: string,
  send: (token: string) => Promise<string>,
): Promise<string> | null {
  if (!running) {
    if (!token) return null
    const captured = token
    token = ''
    try {
      sessionStorage.removeItem(handoffKey)
    } catch {
      /* Nothing was stored. */
    }
    const result = send(captured).finally(() => {
      running = null
    })
    running = { scope, result }
  }
  return running.scope === scope ? running.result : null
}
