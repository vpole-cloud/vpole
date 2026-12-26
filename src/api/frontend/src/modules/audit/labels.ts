// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ResourceTypeRegistration } from '../../shell/contracts'
import type { AuditNetwork, AuditNetworkAttribute, AuditNetworkSource } from './types'

/** "pole/web-service.image-tag-changed" reads "Image tag changed"; an unknown action keeps its ID readable. */
export function actionLabel(actionId: string) {
  const name = actionId.slice(actionId.lastIndexOf('.') + 1)
  if (!name || name === actionId) return actionId
  const words = name.replace(/-/g, ' ')
  return words.charAt(0).toUpperCase() + words.slice(1)
}

// Subjects without a registered console resource type. Function Apps have no console module yet, domain zones
// open from their own Domains view and connections from their resources. Platform subjects have no console
// resource type.
const subjectLabels: Record<string, string> = {
  'pole/resource-deployment': 'deployment',
  'pole/function-app': 'function app',
  'pole/function-invocation': 'invocation',
  'pole/isolation-scope': 'isolation scope',
  'pole/runtime-cell': 'runtime cell',
  'pole/domain-zone': 'domain zone',
  'pole/resource-connection': 'connection',
  'pole/tenant-member': 'member',
  'pole/tenant-invitation': 'invitation',
  'pole/private-access-grant': 'private access grant',
  'pole/gitops-source': 'GitOps source',
  'pole/git-provider-connection': 'Git provider connection',
  'pole/source-repository': 'source repository',
  'pole/source-build-configuration': 'source build',
  'pole/seaweedfs-bucket': 'bucket',
  'pole/web-service-deployment-token': 'deployment token',
  'pole/compute-profile': 'compute profile',
  'pole/storage-profile': 'storage profile',
  'pole/deployment-target': 'cluster',
  'pole/encryption-key': 'encryption key',
  'pole/user': 'user',
  'pole/tenant': 'tenant',
}

interface TypeChoice {
  id: string
  /** Several of them, as the filter lists them. */
  label: string
}
/** What the filter of a tenant's Activity offers: everything with a name that people know. */
export const tenantSubjectTypes: readonly TypeChoice[] = [
  { id: 'pole/web-service', label: 'Web services' },
  { id: 'pole/function-app', label: 'Function apps' },
  { id: 'pole/postgresql', label: 'PostgreSQL' },
  { id: 'pole/redis', label: 'Redis' },
  { id: 'pole/seaweedfs', label: 'SeaweedFS' },
  { id: 'pole/seaweedfs-bucket', label: 'Buckets' },
  { id: 'pole/secret', label: 'Secrets' },
  { id: 'pole/domain-zone', label: 'Domain zones' },
  { id: 'pole/resource-group', label: 'Resource groups' },
  { id: 'pole/resource-connection', label: 'Connections' },
  { id: 'pole/backup-policy', label: 'Backup policies' },
  { id: 'pole/backup-destination', label: 'Backup storage' },
  { id: 'pole/telemetry-destination', label: 'Telemetry destinations' },
  { id: 'pole/gitops-source', label: 'GitOps sources' },
  { id: 'pole/git-provider-connection', label: 'Git accounts' },
  { id: 'pole/source-repository', label: 'Repositories' },
  { id: 'pole/source-build-configuration', label: 'Source builds' },
  { id: 'pole/tenant-member', label: 'Members' },
  { id: 'pole/tenant-invitation', label: 'Invitations' },
  { id: 'pole/private-access-grant', label: 'Private access' },
  { id: 'pole/tenant', label: 'Tenant and its limits' },
]
/** The same for the installation. */
export const platformSubjectTypes: readonly TypeChoice[] = [
  { id: 'pole/tenant', label: 'Tenants' },
  { id: 'pole/user', label: 'Users' },
  { id: 'pole/tenant-member', label: 'Members' },
  { id: 'pole/tenant-invitation', label: 'Invitations' },
  { id: 'pole/deployment-target', label: 'Cluster' },
  { id: 'pole/compute-profile', label: 'Compute profiles' },
  { id: 'pole/storage-profile', label: 'Storage profiles' },
  { id: 'pole/encryption-key', label: 'Encryption keys' },
]

/** What every record means, for the one place of a page that says it. */
export const recordMeaning =
  'Each record is an action that vPole accepted. Applying a change takes time and can fail.'

export function resourceTypeLabel(
  type: string,
  resourceTypes: readonly ResourceTypeRegistration[],
) {
  return (
    resourceTypes.find((registration) => registration.id === type)?.label ??
    subjectLabels[type] ??
    // A type of a newer feature is still readable: "pole/backup-policy" is a backup policy.
    type.replace(/^pole\//, '').replaceAll('-', ' ')
  )
}
/** A label in the middle of a sentence, such as "web service"; proper names keep their capital. */
export const inSentence = (label: string) =>
  /^(?!Redis\b|Git\b)[A-Z][a-z]+( |$)/.test(label)
    ? label.charAt(0).toLowerCase() + label.slice(1)
    : label
export const typeInSentence = (type: string, resourceTypes: readonly ResourceTypeRegistration[]) =>
  inSentence(resourceTypeLabel(type, resourceTypes))
/** The type where it starts a line, such as "Web service". */
export const typeHeading = (type: string, resourceTypes: readonly ResourceTypeRegistration[]) => {
  const label = resourceTypeLabel(type, resourceTypes)
  return label.charAt(0).toUpperCase() + label.slice(1)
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
