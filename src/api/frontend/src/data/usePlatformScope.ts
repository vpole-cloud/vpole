// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../shell/AppContext'
import { useApiScope } from './useApiScope'

/**
 * The scope of what belongs to the whole installation. It leaves the tenant out: its switch changes nothing
 * here, and no request may name it, because the platform role gives no access to one.
 */
export function usePlatformScope() {
  const { api } = useAppServices()
  return {
    baseUrl: api.baseUrl,
    origin: useApiScope({ baseUrl: api.baseUrl, token: api.token, privileged: true }),
  }
}
