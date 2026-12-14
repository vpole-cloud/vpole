// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceTypeRegistration } from '../../shell/contracts'
import type {
  AuditActor,
  AuditChange,
  AuditNetwork,
  AuditNetworkAttribute,
  AuditNetworkSource,
  UserAuditActor,
} from './types'

/** "pole/web-service.image-tag-changed" reads "Image tag changed"; an unknown action keeps its ID readable. */
export function actionLabel(actionId: string) {
  const name = actionId.slice(actionId.lastIndexOf('.') + 1)
  if (!name || name === actionId) return actionId
  const words = name.replace(/-/g, ' ')
  return words.charAt(0).toUpperCase() + words.slice(1)
}

// Subjects without a registered console resource type. A deployment is named by its target ID, a
// function invocation by its ID and a runtime cell by its namespace; Function Apps have no console
// module yet, domain zones open from their own Domains view and connections from their resources.
// Members and invitations are named by email, a Private Access grant by its endpoint and a SeaweedFS bucket
// by its name; bucket records also name their instance. Platform subjects have no console resource type.
const subjectLabels: Record<string, string> = {
  'pole/resource-deployment': 'deployment target',
  'pole/function-app': 'Function App',
  'pole/function-invocation': 'invocation',
  'pole/isolation-scope': 'isolation scope',
  'pole/runtime-cell': 'runtime cell',
  'pole/domain-zone': 'domain zone',
  'pole/resource-connection': 'connection',
  'pole/tenant-member': 'member',
  'pole/tenant-invitation': 'invitation',
  'pole/private-access-grant': 'Private Access grant',
  'pole/gitops-source': 'GitOps source',
  'pole/git-provider-connection': 'Git provider connection',
  'pole/source-repository': 'source repository',
  'pole/source-build-configuration': 'source build',
  'pole/seaweedfs-bucket': 'bucket',
  'pole/compute-profile': 'compute profile',
  'pole/storage-profile': 'storage profile',
  'pole/deployment-target': 'deployment target',
  'pole/encryption-key': 'encryption key',
  'pole/user': 'user',
  'pole/tenant': 'tenant',
}

/** Subjects of platform records, offered by the platform history's resource type filter. */
export const platformSubjectTypes: readonly { id: string; label: string }[] = [
  { id: 'pole/compute-profile', label: 'Compute profile' },
  { id: 'pole/storage-profile', label: 'Storage profile' },
  { id: 'pole/deployment-target', label: 'Deployment target' },
  { id: 'pole/encryption-key', label: 'Encryption key' },
  { id: 'pole/user', label: 'User' },
  { id: 'pole/tenant', label: 'Tenant' },
  { id: 'pole/tenant-member', label: 'Member' },
  { id: 'pole/tenant-invitation', label: 'Invitation' },
]

export function resourceTypeLabel(
  type: string,
  resourceTypes: readonly ResourceTypeRegistration[],
) {
  return (
    resourceTypes.find((registration) => registration.id === type)?.label ??
    subjectLabels[type] ??
    type
  )
}

const userLabel = (user: UserAuditActor) => user.email ?? user.userId

export function actorLabel(actor: AuditActor, resourceTypes: readonly ResourceTypeRegistration[]) {
  switch (actor.kind) {
    case 'User':
      return userLabel(actor)
    case 'Credential':
      return `${actor.name} (${resourceTypeLabel(actor.credentialType, resourceTypes)})`
    case 'Automation': {
      const source = `${resourceTypeLabel(actor.sourceType, resourceTypes)} ${actor.sourceId}`
      return actor.requestedBy ? `${source}, requested by ${userLabel(actor.requestedBy)}` : source
    }
    case 'System':
      return `vPole (${actor.component})`
  }
}

/** A field without a recorded value is shown as changed; a missing side means added or removed. */
export function changeLabel(change: AuditChange) {
  if (!change.values) return `${change.field} changed`
  const { before, after } = change.values
  if (before === null) return `${change.field} set to ${after ?? ''}`
  if (after === null) return `${change.field} removed (was ${before})`
  return `${change.field}: ${before} → ${after}`
}

type NetworkAttributeName = AuditNetworkAttribute['name']

function networkValue(network: AuditNetwork, name: NetworkAttributeName) {
  return network.attributes.find((attribute) => attribute.name === name)?.value
}

/** The place of a client address, from the city to the country; null when nothing is known. */
export function networkPlaceLabel(network: AuditNetwork) {
  const country = networkValue(network, 'country') ?? networkValue(network, 'countryCode')
  const parts = [networkValue(network, 'city'), networkValue(network, 'region'), country]
  const known = parts.filter((part): part is string => Boolean(part))
  return known.length ? known.join(', ') : null
}

/** The network that holds a client address: its AS number, name and domain. */
export function networkOwnerLabel(network: AuditNetwork) {
  const domain = networkValue(network, 'asDomain')
  const known = [networkValue(network, 'asn'), networkValue(network, 'asName')].filter(
    (part): part is string => Boolean(part),
  )
  if (!known.length) return domain ?? null
  return domain ? `${known.join(' ')} (${domain})` : known.join(' ')
}

/** The credit a source's licence asks for, or its provider name when it asks for none. */
export function networkSourceLabel(source: AuditNetworkSource) {
  return source.attribution ?? source.provider
}

/** A link only to web pages; any other scheme is shown as text. */
export function networkSourceUrl(source: AuditNetworkSource) {
  return source.attributionUrl && /^https?:\/\//i.test(source.attributionUrl)
    ? source.attributionUrl
    : null
}
