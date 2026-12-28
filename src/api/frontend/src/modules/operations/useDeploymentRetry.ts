// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useAppServices } from '../../shell/AppContext'
import { retryResourceDeployment } from './api'
import type { ResourcePlacement } from './types'

/** Asks the server to repeat the wanted operation of one deployment, at the revision that the reader saw. */
export function useDeploymentRetry() {
  const { api } = useAppServices()
  const origin = useApiScope(api)
  return (
    deploymentId: string,
    {
      deploymentRevision,
      desiredOperation,
    }: Pick<ResourcePlacement, 'deploymentRevision' | 'desiredOperation'>,
    signal: AbortSignal,
  ) =>
    retryResourceDeployment(
      api.baseUrl,
      deploymentId,
      deploymentRevision,
      desiredOperation,
      origin.credential(),
      api.tenantId,
      signal,
    )
}
