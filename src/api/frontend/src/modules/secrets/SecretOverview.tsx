// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import type { SecretMetadata } from '../../types'
import { StatusBadge } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { RecentChanges } from '../audit/RecentChanges'
import { deliveryWords } from './delivery'
import { secretType } from './pages'
import { SecretDeploymentDetails } from './SecretDeploymentDetails'
import { SecretUserDelivery, SecretUserName } from './SecretUser'
import type { GroupResources, SecretDeliveries } from './useSecretDeliveries'

const shownUsers = 5

/** Who uses the Secret and got its current version, what it holds, and what changed. */
export function SecretOverview({
  secret,
  deliveries,
  resources,
  canReplace,
}: {
  secret: SecretMetadata
  deliveries: SecretDeliveries
  resources: GroupResources
  canReplace: boolean
}) {
  const { navigation } = useAppServices()
  const [detailsOpen, setDetailsOpen] = useState(false)
  const href = (section: string) => navigation.href('secrets', secret.id, section)
  const { users } = deliveries
  return (
    <>
      <div className="page-columns">
        <div className="ui-stack">
          <section className="panel" aria-label="Used by">
            <div className="panel__header">
              <h2 className="panel__title">Used by</h2>
              <a href={href('used-by')}>
                {users && users.length > shownUsers
                  ? `All ${users.length} resources`
                  : 'Manage access'}
              </a>
            </div>
            {!users ? (
              <p className="field__hint">
                {deliveries.error ? 'It is not known who uses this secret.' : 'Loading resources…'}
              </p>
            ) : !users.length ? (
              <p>No resource uses this secret yet.</p>
            ) : (
              <ul className="secret-users">
                {users.slice(0, shownUsers).map((user) => (
                  <li key={user.binding.id}>
                    <div>
                      <SecretUserName user={user} resources={resources} />
                    </div>
                    <div>
                      <SecretUserDelivery user={user} currentVersion={secret.currentVersion} />
                    </div>
                  </li>
                ))}
              </ul>
            )}
          </section>
          <section className="panel" aria-label="Keys">
            <div className="panel__header">
              <h2 className="panel__title">Keys</h2>
              {canReplace && (
                <a href={href('values')}>
                  {secret.missingValueKeys?.length ? 'Supply values' : 'Replace values'}
                </a>
              )}
            </div>
            <SecretKeys secret={secret} />
          </section>
        </div>
        <RecentChanges
          resourceType={secretType}
          resourceId={secret.id}
          resourceGroupId={secret.resourceGroupId}
          allHref={href('activity')}
        />
      </div>
      <Disclosure title="Deployment details" open={detailsOpen} onToggle={setDetailsOpen}>
        <SecretDeploymentDetails secret={secret} deliveries={deliveries} resources={resources} />
      </Disclosure>
    </>
  )
}

/** The names of the keys and which of them have no value. */
export function SecretKeys({ secret }: { secret: SecretMetadata }) {
  return (
    <>
      <ul className="secret-keys" aria-label="Keys of this secret">
        {secret.keyNames.map((key) => (
          <li key={key}>
            <code>{key}</code>
            {secret.missingValueKeys?.includes(key) && (
              <StatusBadge tone={deliveryWords.missing.tone}>Missing</StatusBadge>
            )}
          </li>
        ))}
      </ul>
      <p className="field__hint">
        {secret.currentVersion
          ? `Version ${secret.currentVersion} of the values. Stored values cannot be shown.`
          : 'No values were supplied yet.'}
      </p>
    </>
  )
}
