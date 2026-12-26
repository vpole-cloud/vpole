// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { createId } from '../../shell/workspaceState'
import { ChevronIcon } from '../../ui/icons'
import { Menu } from '../../ui/Menu'
import { postgresPermissions } from '../postgres/permissions'
import { redisPermissions } from '../redis/permissions'
import { seaweedFSPermissions } from '../seaweedfs/permissions'
import { secretPermissions } from '../secrets/permissions'
import { webServicePermissions } from '../web-services/permissions'

/** The types that have a creation page. */
const kinds = [
  {
    type: 'pole/web-service',
    label: 'Web service',
    detail: 'Runs an image or a Git repository',
    permission: webServicePermissions.write,
  },
  {
    type: 'pole/postgresql',
    label: 'PostgreSQL database',
    detail: 'Tables and SQL',
    permission: postgresPermissions.write,
  },
  {
    type: 'pole/redis',
    label: 'Redis service',
    detail: 'Cache and queues',
    permission: redisPermissions.write,
  },
  {
    type: 'pole/seaweedfs',
    label: 'SeaweedFS storage',
    detail: 'Files with the S3 API',
    permission: seaweedFSPermissions.write,
  },
  {
    type: 'pole/secret',
    label: 'Secret',
    detail: 'Encrypted values for services',
    permission: secretPermissions.write,
  },
]

/** The creation pages that the reader may use in this group, or nothing. */
export function NewResourceMenu({ groupId }: { groupId: string }) {
  const { tenant, navigation } = useAppServices()
  const offered = kinds.filter(({ permission }) =>
    tenant.can(permission, { resourceGroupId: groupId }),
  )
  if (!offered.length) return null
  return (
    <Menu
      label="New resource"
      className="ui-menu--actions ui-menu--primary"
      trigger={
        <>
          New resource <ChevronIcon />
        </>
      }
      groups={[
        {
          items: offered.map(({ type, label, detail }) => ({
            id: type,
            label,
            detail,
            onSelect: () =>
              navigation.openResource({
                resourceTypeId: type,
                resourceId: createId,
                group: groupId,
              }),
          })),
        },
      ]}
    />
  )
}
