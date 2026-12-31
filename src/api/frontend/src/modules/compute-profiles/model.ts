// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import {
  applicationsAnchor,
  clusterView,
  connectView,
  credentialsView,
  isolationView,
} from '../cluster/pages'
import type { Cluster } from '../cluster/types'
import type {
  ComputeProfile,
  ComputeProfilePolicy,
  ComputeProfileUsage,
  CreateComputeProfileInput,
} from './types'

/** The types that run containers, in the order of the menu. */
export const profileResourceTypes = [
  { id: 'pole/web-service', label: 'Web services' },
  { id: 'pole/function-app', label: 'Functions' },
  { id: 'pole/postgresql', label: 'PostgreSQL' },
  { id: 'pole/redis', label: 'Redis' },
  { id: 'pole/seaweedfs', label: 'SeaweedFS' },
] as const

const cpu = (millis: number) => ({
  value: String(millis / 1000),
  unit: millis === 1000 ? 'core' : 'cores',
})
const memory = (mebibytes: number) =>
  mebibytes >= 1024 && mebibytes % 256 === 0
    ? { value: String(mebibytes / 1024), unit: 'GiB' }
    : { value: String(mebibytes), unit: 'MiB' }

type Amount = ReturnType<typeof cpu>
/** "0.5 cores reserved, 1 core maximum" */
const inWords = (reserved: Amount, maximum: Amount) =>
  `${reserved.value} ${reserved.unit} reserved, ${maximum.value} ${maximum.unit} maximum`
/** "128 to 512 MiB", "256 MiB to 1 GiB", "4 GiB" */
const asRange = (reserved: Amount, maximum: Amount, sameUnit: boolean) =>
  reserved.value === maximum.value && reserved.unit === maximum.unit
    ? `${maximum.value} ${maximum.unit}`
    : `${reserved.value}${sameUnit ? '' : ` ${reserved.unit}`} to ${maximum.value} ${maximum.unit}`

export function describeSize({ requests, limits }: ComputeProfile['resources']) {
  const [cpuReserved, cpuMaximum] = [cpu(requests.cpuMillis), cpu(limits.cpuMillis)]
  const [memoryReserved, memoryMaximum] = [memory(requests.memoryMi), memory(limits.memoryMi)]
  return {
    cpu: inWords(cpuReserved, cpuMaximum),
    memory: inWords(memoryReserved, memoryMaximum),
    cpuRange: asRange(cpuReserved, cpuMaximum, true),
    memoryRange: asRange(memoryReserved, memoryMaximum, memoryReserved.unit === memoryMaximum.unit),
  }
}

export function describeTypes(types: readonly string[]) {
  const known = profileResourceTypes.filter(({ id }) => types.includes(id))
  if (known.length === profileResourceTypes.length) return 'Everything'
  const names = [
    ...known.map(({ label }) => label),
    ...types.filter((type) => !profileResourceTypes.some(({ id }) => id === type)),
  ]
  // Only a plain word can lose its capital inside a list.
  return names
    .map((name, index) =>
      index && ['Web services', 'Functions'].includes(name) ? name.toLowerCase() : name,
    )
    .join(', ')
}

const selectedTenants = 'selected-tenants'
export const allTenants = { kind: 'all-tenants', tenantIds: [] }
export const describeAccess = ({ kind, tenantIds }: ComputeProfilePolicy['tenantAccess']) =>
  kind === selectedTenants
    ? `${tenantIds.length} selected ${tenantIds.length === 1 ? 'tenant' : 'tenants'}`
    : 'All tenants, also those that you create later.'
export const accessCount = ({ kind, tenantIds }: ComputeProfilePolicy['tenantAccess']) =>
  kind === selectedTenants ? `${tenantIds.length} selected` : 'All'

export const describeArchitecture = (architecture: string) =>
  ({ any: 'Any architecture', amd64: 'AMD64', arm64: 'ARM64' })[architecture.toLowerCase()] ??
  architecture

/** Extended resources, such as "2 × example.com/gpu". */
export const describeExtended = ({ extendedResources }: ComputeProfile) =>
  extendedResources.map(({ name, quantity }) => `${quantity} × ${name}`).join(', ')

/** Whether a mapping limits the nodes. Only the API can set these rules. */
export const choosesNodes = (profile: ComputeProfile) =>
  profile.targetMappings.some(
    (mapping) =>
      mapping.runtimeClassName !== null ||
      mapping.nodeSelector.length > 0 ||
      mapping.requiredNodeAffinity.length > 0 ||
      mapping.preferredNodeAffinity.length > 0 ||
      mapping.tolerations.length > 0,
  )

/** What a copy takes over although the form cannot edit it. */
export function describeCopied(source: ComputeProfile) {
  const copied = [
    source.architecture.toLowerCase() !== 'any' &&
      `the processor (${describeArchitecture(source.architecture)})`,
    describeExtended(source),
    choosesNodes(source) && 'the rules that choose the nodes',
  ].filter(Boolean)
  return copied.length ? `Also the same as in “${source.displayName}”: ${copied.join(', ')}.` : ''
}

const count = (number: number, one: string) => `${number} ${one}${number === 1 ? '' : 's'}`
export const describeUsage = ({ resources, tenants }: ComputeProfileUsage) =>
  resources
    ? `${count(resources, 'resource')} in ${count(tenants, 'tenant')} ${resources === 1 ? 'uses' : 'use'} it.`
    : 'Nothing uses it.'

/** What a new default replaces. An unread list must not look like a catalog without a default. */
export const describeReplacedDefault = (
  profiles: readonly ComputeProfile[] | null | undefined,
  failed: boolean,
) => {
  const current = profiles?.find(({ isDefault }) => isDefault)
  if (current) return `This one would replace “${current.displayName}”.`
  if (profiles) return 'There is none yet.'
  return failed ? 'vPole could not load the current one, which this one would replace.' : ''
}

export const describeDeleted = ({ resources, deletedResources }: ComputeProfileUsage) => {
  if (!deletedResources) return ''
  if (resources === 1)
    return 'It is deleted but still kept. It stops using the profile when vPole erases it.'
  return deletedResources === 1
    ? '1 of them is deleted but still kept. It stops using the profile when vPole erases it.'
    : `${deletedResources} of them are deleted but still kept. They stop using the profile when vPole erases them.`
}

/** The policy as an update sends it: complete, so whatever the reader did not change stays as it is stored. */
export const policyOf = (
  {
    displayName,
    description,
    allowedResourceTypes,
    tenantAccess,
    targetMappings,
    isEnabled,
    isDefault,
  }: ComputeProfile,
  changes: Partial<ComputeProfilePolicy> = {},
): ComputeProfilePolicy => ({
  displayName,
  description,
  allowedResourceTypes,
  tenantAccess,
  targetMappings,
  isEnabled,
  isDefault,
  ...changes,
})

/** Only the values that differ from the stored ones, so an answer of the server settles them. */
export function withoutStored(
  profile: ComputeProfile,
  changes: Partial<ComputeProfilePolicy>,
): Partial<ComputeProfilePolicy> {
  const comparable = (value: unknown) =>
    JSON.stringify(Array.isArray(value) ? [...(value as string[])].sort() : value)
  return Object.fromEntries(
    Object.entries(changes).filter(
      ([name, value]) =>
        comparable(value) !== comparable(profile[name as keyof ComputeProfilePolicy]),
    ),
  )
}

/** The form of a new profile. Numbers stay text while they are typed. */
export interface NewProfileDraft {
  displayName: string
  description: string
  /** Null while it follows the name. */
  technicalName: string | null
  cpuReserved: string
  cpuMaximum: string
  memoryReserved: string
  memoryMaximum: string
  allowedResourceTypes: string[]
  isDefault: boolean
}
const text = (value: number) => String(value)
/** An empty form, or one with the values of another profile. Its names stay empty, because they have to differ. */
export const newProfileDraft = (from?: ComputeProfile): NewProfileDraft => ({
  displayName: '',
  description: from?.description ?? '',
  technicalName: null,
  cpuReserved: from ? text(from.resources.requests.cpuMillis / 1000) : '',
  cpuMaximum: from ? text(from.resources.limits.cpuMillis / 1000) : '',
  memoryReserved: from ? text(from.resources.requests.memoryMi) : '',
  memoryMaximum: from ? text(from.resources.limits.memoryMi) : '',
  allowedResourceTypes: from?.allowedResourceTypes ?? profileResourceTypes.map(({ id }) => id),
  isDefault: false,
})

export const technicalNameMaximumLength = 63
/** The rule of the server's `ResourceTechnicalName`, also as an input `pattern`. */
export const technicalNamePattern = '[a-z]([a-z0-9\\-]*[a-z0-9])?'
export const technicalNameFrom = (name: string) =>
  name
    .normalize('NFKD')
    .replace(/\p{M}/gu, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^[^a-z]+/, '')
    .slice(0, technicalNameMaximumLength)
    .replace(/-+$/, '')
export const technicalNameOf = ({ technicalName, displayName }: NewProfileDraft) =>
  technicalName ?? technicalNameFrom(displayName)

const millis = (cores: string) => Math.round(Number(cores) * 1000)
const less = (maximum: string, reserved: string) =>
  maximum !== '' && reserved !== '' && Number(maximum) < Number(reserved)
export const lessThanReserved = (draft: NewProfileDraft) => ({
  cpu: less(draft.cpuMaximum, draft.cpuReserved),
  memory: less(draft.memoryMaximum, draft.memoryReserved),
})
export const canCreate = (draft: NewProfileDraft) =>
  Boolean(
    draft.displayName.trim() &&
    technicalNameOf(draft) &&
    [draft.cpuReserved, draft.cpuMaximum].every((value) => millis(value) > 0) &&
    [draft.memoryReserved, draft.memoryMaximum].every((value) => Number(value) > 0) &&
    draft.allowedResourceTypes.length,
  ) && !Object.values(lessThanReserved(draft)).some(Boolean)

/** What the form does not show, such as rules for the nodes, comes from the copied profile. */
export const creationInput = (
  draft: NewProfileDraft,
  targetId: string,
  from?: ComputeProfile,
): CreateComputeProfileInput => ({
  technicalName: technicalNameOf(draft),
  displayName: draft.displayName.trim(),
  description: draft.description.trim(),
  resources: {
    requests: { cpuMillis: millis(draft.cpuReserved), memoryMi: Number(draft.memoryReserved) },
    limits: { cpuMillis: millis(draft.cpuMaximum), memoryMi: Number(draft.memoryMaximum) },
  },
  architecture: from?.architecture ?? 'Any',
  extendedResources: from?.extendedResources ?? [],
  allowedResourceTypes: draft.allowedResourceTypes,
  tenantAccess: from?.tenantAccess ?? allTenants,
  targetMappings: from?.targetMappings.length
    ? from.targetMappings
    : [
        {
          deploymentTargetId: targetId,
          nodeSelector: [],
          requiredNodeAffinity: [],
          preferredNodeAffinity: [],
          tolerations: [],
          runtimeClassName: null,
        },
      ],
  isEnabled: true,
  isDefault: draft.isDefault,
})

export interface CreationObstacle {
  text: string
  /** The page that removes it. */
  action?: { view: string; label: string; anchor?: string }
}
/** Why the installation cannot take a profile yet: the rule of the server's workload admission. */
export function creationObstacle(targets: readonly Cluster[]): CreationObstacle | null {
  const [cluster, ...others] = targets
  if (!cluster)
    return {
      text: 'No cluster is connected. vPole takes new profiles after that.',
      action: { view: connectView, label: 'Connect the cluster' },
    }
  if (others.length)
    return {
      text: 'This installation has more than one cluster, and the console works only with one.',
    }
  if (!cluster.enabled || !cluster.acceptsWorkloads || cluster.deletionRequestedAtUtc)
    return {
      text: 'New applications are paused in the cluster. vPole takes new profiles after they are allowed again.',
      action: { view: clusterView, label: 'Open the cluster', anchor: applicationsAnchor },
    }
  if (cluster.networkPolicy.readiness !== 'EnforcementRequired') return null
  // A failed check hides the permissions, so nothing can be said about them or the isolation.
  if (!cluster.capabilities.isKnown)
    return {
      text: 'The last check of the cluster failed. vPole takes new profiles after a check passes.',
      action: { view: clusterView, label: 'Open the cluster' },
    }
  if (cluster.networkPolicy.reason === 'WriterPermissionsMissing')
    return {
      text: 'The credentials of the cluster do not allow vPole to separate tenants from each other. vPole takes new profiles after they do.',
      action: { view: credentialsView, label: 'Replace credentials' },
    }
  if (cluster.networkPolicy.enforcement === 'Unsupported')
    return {
      text: 'The cluster does not separate tenants from each other, and applications are not allowed on it. vPole takes new profiles after that changes.',
      action: { view: isolationView, label: 'Open network isolation' },
    }
  return {
    text: 'Nobody has confirmed that the cluster separates tenants from each other. vPole takes new profiles after that.',
    action: { view: isolationView, label: 'Confirm network isolation' },
  }
}
