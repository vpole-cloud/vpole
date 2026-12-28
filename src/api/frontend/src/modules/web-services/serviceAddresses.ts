// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { HostnameBinding, TenantDomainZone, WebService } from '../../types'
import type { StatusTone } from '../../ui/components'
import { deploymentStatus } from '../operations/deploymentStatus'
import type { WebServiceChangePage } from './changeTypes'
import { technicalNameOf } from './newService'

/** An address that nobody added yet. Null is a value that vPole suggests. */
export interface AddressDraft {
  name: string
  zoneId: string | null
  technicalName: string | null
}
export const emptyAddress: AddressDraft = { name: '', zoneId: null, technicalName: null }

/** The zone itself, without a name before it. */
const apex = '@'

export const zonesForAddresses = (zones: readonly TenantDomainZone[]) =>
  zones.filter(({ kind }) => kind === 'managed-reservation')

/** The draft with what vPole suggests: the only zone, and a technical name made of the address. */
export function editedAddress(draft: AddressDraft, zones: readonly TenantDomainZone[]) {
  const name = draft.name.trim().toLowerCase()
  const zoneId = draft.zoneId ?? (zones.length === 1 ? zones[0].id : '')
  const zone = zones.find(({ id }) => id === zoneId)
  const hostname = !zone || !name ? '' : name === apex ? zone.domain : `${name}.${zone.domain}`
  return {
    name,
    zoneId,
    zone,
    hostname,
    technicalName: draft.technicalName ?? technicalNameOf(hostname),
  }
}

export const isAddressName = (name: string) =>
  name === apex ||
  name.split('.').every((label) => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label))

/**
 * What vPole knows about one address of a service, or null while it is not known. Each address comes with a
 * release, so while a newer release waits or fails, the ones from before the last successful release still work.
 */
export function addressState(
  { createdAtUtc }: Pick<HostnameBinding, 'createdAtUtc'>,
  { lifecycle, placement, exposure }: Pick<WebService, 'lifecycle' | 'placement' | 'exposure'>,
  changes: Pick<WebServiceChangePage, 'items' | 'nextCursor'> | null,
): { label: string; tone: StatusTone } | null {
  if (lifecycle === 'AwaitingFirstArtifact')
    return { label: 'Waits for the first build', tone: 'neutral' }
  if (!placement || placement.desiredOperation === 'Delete') return null
  // The list keeps the address until the private release has succeeded, but the cluster loses it before.
  if (exposure.mode === 'Private') return { label: 'Being removed', tone: 'info' }
  const { kind, label } = deploymentStatus(placement)
  if (label === 'Deployed') return { label: 'Set up', tone: 'done' }
  if (!changes) return null
  const succeeded = changes.items.flatMap(({ release }) =>
    release?.outcome === 'Succeeded' ? [Date.parse(release.requestedAtUtc)] : [],
  )
  if (Date.parse(createdAtUtc) <= Math.max(...succeeded)) return { label: 'Set up', tone: 'done' }
  // An earlier page can have a successful release that this address came with.
  if (!succeeded.length && changes.nextCursor) return null
  return kind === 'failed'
    ? { label: 'Not set up', tone: 'danger' }
    : { label: 'Being set up', tone: 'info' }
}
