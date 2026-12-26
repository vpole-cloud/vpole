// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ResourceStatus } from '../../ui/PlacementSummary'
import { StatusBadge } from '../../ui/components'
import type { ObservedPods } from '../operations/useObservedPods'
import type { WebService } from './types'

/** The state of a service. Before its first build there is nothing to deploy, so one word says it all. */
export function ServiceStatus({
  service,
  observed,
}: {
  service: WebService
  observed?: ObservedPods['current']
}) {
  return service.lifecycle === 'AwaitingFirstArtifact' ? (
    <StatusBadge>Waiting for its first build</StatusBadge>
  ) : (
    <ResourceStatus
      lifecycle={service.lifecycle ?? 'Active'}
      placement={service.placement}
      observed={observed}
    />
  )
}
