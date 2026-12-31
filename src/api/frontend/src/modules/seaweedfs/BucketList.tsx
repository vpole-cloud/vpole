// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { StatusBadge } from '../../ui/components'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import { lifecycleLabel } from '../../ui/deletion/retention'
import { newBucket } from './pages'
import { seaweedFSPermissions } from './permissions'
import type { SeaweedFSInstance } from './types'
import { useBuckets } from './useBuckets'

/** The buckets of an instance, in the order of the server. */
export function BucketList({ instance }: { instance: SeaweedFSInstance }) {
  const { tenant, navigation } = useAppServices()
  const buckets = useBuckets(instance)
  const items = buckets.resource ?? []
  const now = useNow(items.some((bucket) => bucket.lifecycle !== 'Active'))
  const kind = {
    one: 'bucket',
    many: 'buckets',
    purpose: 'A bucket keeps the files of an application and has a key of its own.',
    // Nothing can be created in an instance that does not run or waits for its deletion.
    ...(instance.lifecycle === 'Active' && {
      create: {
        label: 'New bucket',
        permission: seaweedFSPermissions.write,
        context: { resourceGroupId: instance.resourceGroupId },
      },
    }),
  } satisfies ListKind
  const state = listState(buckets, items.length)
  const href = (bucket: string) => navigation.href('seaweedfs', instance.id, 'buckets', bucket)
  return (
    <section className="ui-stack" aria-label="Buckets">
      {showsListTools(state, buckets) && mayCreate(tenant, kind) && (
        <div className="row-actions">
          <a className="button button--primary" href={href(newBucket)}>
            New bucket
          </a>
        </div>
      )}
      <ResourceList
        kind={kind}
        state={state}
        read={buckets}
        items={items}
        create={{ href: href(newBucket) }}
        table={{
          label: 'Buckets',
          itemKey: (bucket) => bucket.id,
          rowTestId: (bucket) => `bucket-row-${bucket.id}`,
          columns: [
            {
              id: 'name',
              label: 'Bucket',
              render: (bucket) => <a href={href(bucket.id)}>{bucket.name}</a>,
            },
            {
              id: 'state',
              label: 'State',
              render: (bucket) => <StatusBadge>{lifecycleLabel(bucket, now)}</StatusBadge>,
            },
            {
              id: 'deadline',
              label: 'Kept until',
              render: ({ deletionDeadlineUtc }) =>
                deletionDeadlineUtc ? new Date(deletionDeadlineUtc).toLocaleString() : '—',
            },
          ],
        }}
      />
    </section>
  )
}
