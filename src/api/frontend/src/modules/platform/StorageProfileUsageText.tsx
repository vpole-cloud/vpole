// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { fetchStorageProfileUsage } from '../../api'
import { usePlatformScope } from '../../data/usePlatformScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { Button } from '../../ui/components'
import { describeDeleted, describeUsage } from '../compute-profiles/model'

/** Nothing announces a change of these numbers, so every opened form and dialog reads them again. */
export function StorageProfileUsageText({ id }: { id: string }) {
  const { baseUrl, origin } = usePlatformScope()
  const {
    resource: usage,
    failure,
    refresh,
  } = useScopedQuery({
    scope: [baseUrl, undefined],
    key: ['platform-storage', 'usage', id],
    privileged: true,
    load: (signal) => fetchStorageProfileUsage(baseUrl, id, origin.credential(), signal),
  })
  if (failure)
    return (
      <p role="alert">
        The number of resources that use this profile could not be loaded. {failure}{' '}
        <Button onClick={() => void refresh()}>Try again</Button>
      </p>
    )
  if (!usage) return <p role="status">Counting what uses it…</p>
  return (
    <p>
      <strong>{describeUsage(usage)}</strong>
      {usage.deletedResources > 0 && ` ${describeDeleted(usage)}`}
    </p>
  )
}
