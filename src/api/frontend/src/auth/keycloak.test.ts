// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

// @vitest-environment jsdom
import { expect, it, vi } from 'vitest'

const init = vi.hoisted(() => vi.fn(async () => true))
vi.mock('keycloak-js', () => ({
  default: class {
    init = init
  },
}))
import keycloak from './keycloak'

it('starts once when StrictMode mounts the provider twice', async () => {
  await expect(Promise.all([keycloak.init(), keycloak.init()])).resolves.toEqual([true, true])
  expect(init).toHaveBeenCalledTimes(1)
})
