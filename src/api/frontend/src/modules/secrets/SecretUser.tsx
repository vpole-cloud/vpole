// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import type { SecretMetadata } from '../../types'
import { Notice, StatusBadge } from '../../ui/components'
import { deliveryText, deliveryWords, type SecretUser } from './delivery'
import type { GroupResources } from './useSecretDeliveries'
import { userIdentity } from './userIdentity'

/** The name of a resource that uses a Secret, as a link, with its type. */
export function SecretUserName({
  user,
  resources,
}: {
  user: SecretUser
  resources: GroupResources
}) {
  const { navigation, resourceTypes } = useAppServices()
  const identity = userIdentity(user.binding, resources, resourceTypes)
  if (identity.kind !== 'named')
    return (
      <>
        <strong>{identity.type}</strong>
        <p className="field__hint">
          {identity.kind === 'hidden'
            ? 'You cannot see it, or it was just deleted.'
            : identity.kind === 'failed'
              ? 'Its name could not be loaded.'
              : 'Loading its name…'}
        </p>
      </>
    )
  return (
    <>
      <a
        href={navigation.resourceHref({
          resourceTypeId: user.binding.consumerType,
          resourceId: user.binding.consumerId,
        })}
      >
        {identity.name}
      </a>
      <p className="field__hint">{identity.type}</p>
    </>
  )
}

/** Whether a resource got the current version, in a word and a sentence. */
export function SecretUserDelivery({
  user,
  currentVersion,
}: {
  user: SecretUser
  currentVersion: number
}) {
  const { binding, deliveries, state } = user
  if (binding.usage === 'Bootstrap') return <>Read once, when the resource is created</>
  if (binding.usage === 'TelemetryExport') return <>vPole reads it for telemetry export</>
  if (!state) return <>Delivered when the resource is deployed</>
  const count = deliveries.length
  const done = deliveries.filter((item) => item.state === 'delivered').length
  return (
    <>
      <StatusBadge tone={deliveryWords[state].tone}>{deliveryWords[state].label}</StatusBadge>
      <p className="field__hint">
        {deliveryText(
          deliveries.find((item) => item.state === state)!,
          currentVersion,
        )}
        {count > 1 &&
          ` ${done} of ${count} deployments ${done === 1 ? 'has' : 'have'} version ${currentVersion}.`}
      </p>
    </>
  )
}

const shown = 3

/** Which resources did not get the current version and why, above every section of the page. */
export function DeliveryProblems({
  secret,
  users,
  resources,
  usersHref,
}: {
  secret: SecretMetadata
  users: readonly SecretUser[]
  resources: GroupResources
  usersHref: string
}) {
  const { resourceTypes } = useAppServices()
  const problems = users.filter(
    ({ state }) =>
      state === 'failed' ||
      state === 'retrying' ||
      // The page already names the missing keys.
      (state === 'missing' && !secret.missingValueKeys?.length),
  )
  if (!problems.length) return null
  return (
    <Notice tone={problems.some(({ state }) => state !== 'retrying') ? 'error' : 'info'}>
      <ul className="delivery-problems">
        {problems.slice(0, shown).map((user) => {
          const identity = userIdentity(user.binding, resources, resourceTypes)
          return (
            <li key={user.binding.id}>
              {deliveryText(
                user.deliveries.find((item) => item.state === user.state)!,
                secret.currentVersion,
                identity.kind === 'named' ? identity.name : identity.type,
              )}
            </li>
          )
        })}
      </ul>
      {problems.length > shown && (
        <>
          <a href={usersHref}>{problems.length - shown} more under “Used by”</a>.{' '}
        </>
      )}
      {problems.some(({ state }) => state !== 'retrying')
        ? 'vPole checks again every minute.'
        : 'vPole tries again every minute.'}
    </Notice>
  )
}
