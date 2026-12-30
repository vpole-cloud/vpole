// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AppServices } from '../../shell/contracts'
import { resourceConnectionPermissions } from '../operations/permissions'
import { secretPermissions } from '../secrets/permissions'
import type { ConnectedResource, ConnectionSource } from './model'

/** What this reader can remove of a connection; the rest belongs to Git or needs another permission. */
export function removableParts(
  { networks, secrets }: ConnectedResource,
  { resourceGroupId }: ConnectionSource,
  tenant: AppServices['tenant'],
) {
  const may = (group: string) =>
    tenant.can(resourceConnectionPermissions.delete, { resourceGroupId: group })
  return {
    networks: networks.filter(
      (network) =>
        !network.gitOps &&
        network.status !== 'Deleting' &&
        may(network.sourceResourceGroupId) &&
        may(network.destinationResourceGroupId),
    ),
    secrets: secrets.filter(
      ({ binding }) => !binding.gitOps && tenant.can(secretPermissions.write, { resourceGroupId }),
    ),
  }
}
export type RemovableParts = ReturnType<typeof removableParts>
