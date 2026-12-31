// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

/** What the sandbox shows. The first value of each option is its default. */
export const sandboxOptions = {
  content: ['typical', 'empty', 'many'],
  user: ['owner', 'viewer', 'newcomer', 'administrator', 'owner-administrator'],
  deployments: [
    'healthy',
    'mixed',
    'creating',
    'starting',
    'not-ready',
    'progressing',
    'retrying',
    'retrying-long',
    'failed',
  ],
  requirements: [
    'complete',
    'no-profile',
    'no-target',
    'no-isolation',
    'failed-check',
    'no-cluster',
  ],
  api: ['normal', 'slow', 'failing'],
} as const

export type SandboxOption = keyof typeof sandboxOptions
export type SandboxState = { [K in SandboxOption]: (typeof sandboxOptions)[K][number] }

/** Names the cookie; the production bundle check also rejects any bundle that contains it. */
export const sandboxMarker = 'pole-sandbox'

const names = Object.keys(sandboxOptions) as SandboxOption[]

/** Reads a state such as `user=viewer&api=slow`; missing and unknown values take their default. */
export const parseState = (text: string): SandboxState => {
  const values = new URLSearchParams(text)
  return Object.fromEntries(
    names.map((name) => {
      const options: readonly string[] = sandboxOptions[name]
      const value = values.get(name)
      return [name, value && options.includes(value) ? value : options[0]]
    }),
  ) as SandboxState
}

export const formatState = (state: Partial<SandboxState>) => new URLSearchParams(state).toString()

/**
 * The state travels in a cookie: the console's requests carry it unchanged, so the dev server keeps
 * no state and each browser profile has its own.
 */
export const stateFromCookies = (cookies: string): SandboxState => {
  const value = cookies
    .split(';')
    .map((cookie) => cookie.trim())
    .find((cookie) => cookie.startsWith(`${sandboxMarker}=`))
  return parseState(value ? decodeURIComponent(value.slice(sandboxMarker.length + 1)) : '')
}

export const formatStateCookie = (state: SandboxState) =>
  `${sandboxMarker}=${encodeURIComponent(formatState(state))}; Path=/; SameSite=Lax`

/** An API base path whose requests see `state` instead of the cookie's; the component page uses it. */
export const stateBasePath = (state: Partial<SandboxState>) => `/sandbox/with/${formatState(state)}`

/** Carries the URL-encoded problems of a request or its answer. */
export const problemHeader = 'x-pole-sandbox-problem'
