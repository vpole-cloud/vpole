// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { canEditDesiredConfiguration } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { webServicePermissions } from './permissions'
import type { WebService } from './types'

/** Whether the server would take a new release of a configured service from this reader. */
export function useMayDeploy(service: WebService) {
  const { tenant } = useAppServices()
  return (
    canEditDesiredConfiguration(
      tenant.can(webServicePermissions.write, { resourceGroupId: service.resourceGroupId }),
      service.gitOps,
    ) &&
    (service.lifecycle ?? 'Active') === 'Active' &&
    service.spec.image !== null &&
    service.placement?.desiredOperation === 'Apply'
  )
}
