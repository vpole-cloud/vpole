// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { typeHeading } from '../audit/labels'
import './telemetry.css'
import { signalNames } from './texts'
import type { TelemetryDestinationUser, TelemetrySignal } from './types'
import { useDestinationUsers } from './useDestinations'

const pageSize = 20
const groupType = 'pole/resource-group'

/** The groups and services that send data to one destination, with the signals of each. */
export function DestinationUsers({
  id,
  groupName,
}: {
  id: string
  groupName: (id: string) => string | undefined
}) {
  const [pageNumber, setPageNumber] = useState(1)
  const read = useDestinationUsers(id, pageNumber, pageSize)
  const page = read.resource?.visible
  const more = page && page.totalCount > pageSize
  return (
    <section className="panel" aria-label="Used by">
      <h2 className="panel__title">Used by</h2>
      {read.failure && (
        <Notice tone="error">
          {read.failure} <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      {!page && !read.failure && <p className="field__hint">Loading…</p>}
      {page && <DestinationUserList users={page.items} groupName={groupName} withSignals />}
      {more && (
        <div className="row-actions">
          <Button disabled={pageNumber <= 1} onClick={() => setPageNumber(pageNumber - 1)}>
            Previous page
          </Button>
          <Button
            disabled={pageNumber * pageSize >= page.totalCount}
            onClick={() => setPageNumber(pageNumber + 1)}
          >
            Next page
          </Button>
          <span className="field__hint" aria-live="polite">
            Page {page.pageNumber} of {Math.ceil(page.totalCount / pageSize)}
          </span>
        </div>
      )}
      {read.resource?.hiddenUsers && (
        <p className="field__hint">
          {page?.totalCount
            ? 'It is also used in groups that you cannot see.'
            : 'Only groups that you cannot see use it.'}
        </p>
      )}
    </section>
  )
}

export function DestinationUserList({
  users,
  groupName,
  withSignals = false,
}: {
  users: readonly TelemetryDestinationUser[]
  groupName: (id: string) => string | undefined
  withSignals?: boolean
}) {
  const { navigation, resourceTypes } = useAppServices()
  return (
    <ul className="telemetry-users">
      {users.map((user) => {
        const group = groupName(user.resourceGroupId) ?? user.resourceGroupId
        const isDefault = user.kind === 'GroupDefault'
        const target = isDefault
          ? { resourceTypeId: groupType, resourceId: user.resourceGroupId }
          : { resourceTypeId: user.resourceType, resourceId: user.resourceId }
        const name = isDefault ? group : (user.name ?? user.resourceId)
        return (
          <li key={`${target.resourceTypeId}:${target.resourceId}`}>
            <div>
              {resourceTypes.some((type) => type.id === target.resourceTypeId) ? (
                <a href={navigation.resourceHref(target)}>{name}</a>
              ) : (
                name
              )}
              <p className="field__hint">
                {isDefault
                  ? 'Resource group, default for its services'
                  : `${typeHeading(user.resourceType, resourceTypes)} in ${group}`}
              </p>
            </div>
            {withSignals && (
              <ul className="telemetry-signals" aria-label="Signals">
                {(Object.keys(signalNames) as TelemetrySignal[])
                  .filter((signal) => user.signals[signal])
                  .map((signal) => (
                    <li key={signal}>{signalNames[signal]}</li>
                  ))}
              </ul>
            )}
          </li>
        )
      })}
    </ul>
  )
}
