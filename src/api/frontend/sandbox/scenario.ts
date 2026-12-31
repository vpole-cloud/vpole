// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { FakePoleApi, type RecordedRequest } from '../ui-tests/support/fakePoleApi'
import type { OpenApiContract } from '../ui-tests/support/openApiContract'
import { alpha, beta, memberOf } from '../ui-tests/support/world'
import { platformReads, tenantReads } from './reads'
import { sandboxResources, type SandboxResources } from './resources'
import type { SandboxState } from './state'
import { answerWrites } from './writes'

/** A third tenant, so the tenant menu shows a realistic choice. It has no resources either. */
const gamma: typeof alpha = {
  id: 'tenant-c',
  name: 'Payments production',
  role: 'Member',
  isDefault: false,
}

/** The tenants each user belongs to. The platform role adds none: only a membership gives access. */
const memberships = {
  owner: [alpha, beta, gamma],
  viewer: [{ ...alpha, role: 'Viewer' as const }],
  newcomer: [],
  administrator: [],
  'owner-administrator': [alpha, beta, gamma],
} satisfies Record<SandboxState['user'], (typeof alpha)[]>

/** The members of Alpha the sandbox can sign in as. */
const signedIn = ['user-ada', 'user-vera']

const problem = (status: number, title: string, detail: string) => ({
  status,
  headers: { 'Content-Type': 'application/problem+json' },
  body: { status, title, detail },
})

const nothing = (resources: SandboxResources): SandboxResources => ({
  ...(Object.fromEntries(
    Object.keys(resources).map((name) => [name, []]),
  ) as unknown as SandboxResources),
  backups: { destinations: [], policies: [], archives: [], operations: [], copies: {} },
  telemetry: {
    destinations: [],
    users: {},
    defaults: [],
    choices: [],
    servicesOf: () => {
      const none = { count: 0, first: [] }
      return { followDefault: none, ownDestination: none, optedOut: none }
    },
  },
})

/**
 * Signing out ends the realtime session even while realtime is off. The server has this operation but
 * leaves it out of its OpenAPI document, so it is the one exchange the contract cannot check.
 */
const realtimeSession = '/api/v1/realtime/session'

const slowMs = 2000

/** Reads the console cannot start without; a failing API still answers them, so screens open. */
const isSession = (request: RecordedRequest) =>
  request.method === 'GET' && /^\/api\/v1\/tenants(\/[^/]+\/access)?$/.test(request.path)

/** The Pole API in one sandbox state, as `request` sees it. Building it is cheap, so none is kept. */
export const scenario = (
  state: SandboxState,
  request: RecordedRequest,
  contract?: OpenApiContract,
): FakePoleApi => {
  const signsOut = request.method === 'DELETE' && request.path === realtimeSession
  const api = new FakePoleApi(signsOut ? undefined : contract)
  const typical = sandboxResources(state)
  // The other tenants are always empty and know none of Alpha's resources, so switching shows a change.
  const isAlpha = ![beta.id, gamma.id].includes(request.headers['x-pole-tenant-id'])
  const none = nothing(typical)
  // First, because the reads below replace its answer about the cluster.
  memberOf(api, ...memberships[state.user])
  tenantReads(
    api,
    state,
    isAlpha && state.content !== 'empty'
      ? typical
      : // A tenant without resources still has the members of the sandbox.
        { ...none, members: typical.members.filter(({ userId }) => signedIn.includes(userId)) },
    isAlpha ? typical : none,
  )
  answerWrites(api, typical)
  if (state.user.endsWith('administrator')) platformReads(api, state, typical)
  else
    api.on('GET', /^\/api\/v1\/platform\//, () =>
      problem(403, 'Forbidden', 'This operation needs a platform administrator.'),
    )
  api.on('DELETE', realtimeSession, () => ({ status: 204 }))
  if (state.api === 'failing' && !isSession(request))
    api.onlyFor(
      request.method as 'GET',
      request.path,
      () => true,
      () => problem(503, 'Service Unavailable', 'The sandbox API is set to fail.'),
    )
  return api
}

export const answerDelay = (state: SandboxState) => (state.api === 'slow' ? slowMs : 0)
