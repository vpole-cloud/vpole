// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { AuditChange } from './types'

/** A recorded value in words; `unit` is apart, so that "from 50 to 100 GiB" says it once. */
interface FieldValue {
  text: string
  unit?: string
}
type Format = (recorded: string) => FieldValue

const plain: Format = (text) => ({ text })
const withUnit =
  (unit: string, one = unit): Format =>
  (text) =>
    Number.isFinite(Number(text)) ? { text, unit: text === '1' ? one : unit } : { text }
const oneOf =
  (words: Record<string, string>): Format =>
  (recorded) => ({ text: words[recorded] ?? recorded })

const yesNo = oneOf({ true: 'yes', false: 'no', True: 'yes', False: 'no' })
const onOff = oneOf({ true: 'on', false: 'off' })
const gibibytes = withUnit('GiB')
const limit =
  (format: Format): Format =>
  (recorded) =>
    recorded === 'unlimited' ? { text: 'no limit' } : format(recorded)
/** Thousandths of a core, recorded as "500" or "500m". */
const cpu: Format = (recorded) => {
  const cores = Number(recorded.replace(/m$/, '')) / 1000
  if (!recorded || !Number.isFinite(cores)) return { text: recorded }
  return { text: String(cores), unit: cores === 1 ? 'core' : 'cores' }
}
/** Mebibytes, recorded as "2048" or "2048Mi". */
const memory: Format = (recorded) => {
  const size = Number(recorded.replace(/Mi$/, ''))
  if (!recorded || !Number.isFinite(size)) return { text: recorded }
  return size >= 1024 && size % 256 === 0
    ? { text: String(size / 1024), unit: 'GiB' }
    : { text: String(size), unit: 'MiB' }
}
const time: Format = (recorded) => ({
  text: Number.isNaN(Date.parse(recorded)) ? recorded : new Date(recorded).toLocaleString(),
})

/**
 * The words of a recorded field inside a sentence, and how its values read. Features name their fields
 * themselves; a field that is not here keeps its recorded name and values.
 */
const fields: Record<string, readonly [name: string, format?: Format]> = {
  account: ['account'],
  accountType: ['account type'],
  allowedResourceTypes: ['allowed resource types'],
  architecture: ['architecture'],
  args: ['arguments'],
  'autoscaling.maxReplicas': ['largest number of instances'],
  'autoscaling.metric': ['scaling metric'],
  'autoscaling.minReplicas': ['smallest number of instances'],
  acceptsWorkloads: ['new applications', onOff],
  backupId: ['copy'],
  branch: ['branch'],
  bucket: ['bucket'],
  command: ['command'],
  commit: ['commit'],
  computeProfile: ['compute profile'],
  connectionEnvironmentReferences: ['variables from connections'],
  'connection.kind': ['kind of credentials'],
  'connection.version': ['version of the credentials'],
  credentials: ['credentials'],
  delivery: ['telemetry', oneOf({ Destination: 'sent to a destination', OptedOut: 'turned off' })],
  description: ['description'],
  destination: ['destination'],
  displayName: ['name'],
  dockerfile: ['Dockerfile'],
  domain: ['domain'],
  email: ['email'],
  enabled: ['use of the cluster', onOff],
  endpoint: ['endpoint'],
  environmentVariables: ['environment variables'],
  expiresAt: ['end of the access', time],
  exposure: ['public address'],
  extendedResources: ['additional resources'],
  firstName: ['first name'],
  handlers: ['handlers'],
  headers: ['headers'],
  hostname: ['hostname'],
  image: ['image'],
  'image.tag': ['image'],
  'ingress.clusterIssuerName': ['certificate issuer'],
  'ingress.ingressClassName': ['ingress class'],
  'ingress.publicBaseDomain': ['base domain'],
  instances: ['instances'],
  intent: [
    'plan',
    oneOf({
      'resource-changes': 'apply the branch',
      adoption: 'adopt existing resources',
      removal: 'remove resources',
      replacement: 'rename or replace resources',
      detach: 'detach from Git',
      relocate: 'move to another repository',
    }),
  ],
  internetAccess: ['internet access', onOff],
  invitation: ['invitation'],
  isDefault: ['use as the default', yesNo],
  isEnabled: ['availability', onOff],
  keyId: ['encryption key'],
  keyMappings: ['names of the variables'],
  keyNames: ['keys'],
  keyVersion: ['key version'],
  keyWrapAlgorithm: ['key algorithm'],
  keyWrapAlgorithmVersion: ['version of the key algorithm'],
  label: ['label'],
  lastName: ['last name'],
  'limits.cpu': ['CPU limit', cpu],
  'limits.cpuMillis': ['CPU', limit(cpu)],
  'limits.functionAppCount': ['functions', limit(plain)],
  'limits.memory': ['memory limit', memory],
  'limits.memoryMi': ['memory', limit(memory)],
  'limits.postgresClusterCount': ['databases', limit(plain)],
  'limits.redisServiceCount': ['Redis services', limit(plain)],
  'limits.seaweedFSServiceCount': ['SeaweedFS instances', limit(plain)],
  'limits.storageGb': ['storage', limit(gibibytes)],
  'limits.webServiceCount': ['web services', limit(plain)],
  'limits.workloadInstances': ['instances', limit(plain)],
  manifestDirectory: ['directory'],
  mediaType: ['media type'],
  metadata: ['metadata'],
  metrics: ['metrics port'],
  mode: ['mode'],
  name: ['name'],
  networkDestinations: ['network destinations'],
  'networkPolicy.allowIsolationNotEnforced': ['use without network isolation', onOff],
  'networkPolicy.enforcedFromPodStart': [
    'network isolation from the start of a pod',
    oneOf({ true: 'confirmed', false: 'not confirmed' }),
  ],
  'networkPolicy.enforcement': [
    'network isolation',
    oneOf({ Supported: 'works', Unsupported: 'does not work', Unknown: 'not checked' }),
  ],
  networkSources: ['network sources'],
  operation: ['operation'],
  performanceTier: ['performance tier'],
  pollIntervalSeconds: ['interval of checks', withUnit('seconds', 'second')],
  portMappings: ['ports'],
  prefix: ['folder'],
  probes: ['health checks'],
  protocol: ['protocol'],
  providerId: ['key provider'],
  prune: ['policy for removed resources'],
  purpose: ['purpose'],
  reason: ['reason'],
  replicas: ['instances'],
  replicationMode: ['replication mode'],
  repository: ['repository'],
  repositorySelection: ['shared repositories'],
  'requests.cpu': ['reserved CPU', cpu],
  'requests.memory': ['reserved memory', memory],
  resourceGroupRoles: ['roles in resource groups'],
  resources: ['resources'],
  retentionDays: ['time that copies are kept', withUnit('days', 'day')],
  role: ['role in the tenant'],
  run: ['run'],
  scaling: ['scaling'],
  'scaling.maxInstances': ['largest number of instances'],
  'scaling.minInstances': ['smallest number of instances'],
  schedule: ['schedule'],
  secretEnvironmentReferences: ['variables from secrets'],
  secretReferences: ['secrets'],
  signals: ['signals'],
  'sizeLimits.maxSizeGb': ['largest size', gibibytes],
  'sizeLimits.minSizeGb': ['smallest size', gibibytes],
  'storage.profile': ['storage profile'],
  'storage.sizeGb': ['storage', gibibytes],
  storageGiB: ['storage', gibibytes],
  storageProfile: ['storage profile'],
  suspended: ['pause of the schedule', onOff],
  tags: ['tags'],
  targetMappings: ['settings for the cluster'],
  targetName: ['name of the new resource'],
  targetTime: ['point in time', time],
  tenantAccess: ['tenants that may use it'],
  tls: ['TLS'],
  'tls.certificate': ['certificate'],
  tokenName: ['token'],
  user: ['given to'],
  userId: ['user ID'],
  version: ['version'],
}

const known = (field: string) => (Object.hasOwn(fields, field) ? fields[field] : undefined)

/** The field inside a sentence, such as "storage". */
export const fieldName = (field: string) => known(field)?.[0] ?? field
/** The field as the heading of a row, such as "Storage". An unknown field keeps its recorded name. */
export const fieldLabel = (field: string) => {
  const name = known(field)?.[0]
  return name ? name.charAt(0).toUpperCase() + name.slice(1) : field
}

const read = (field: string, recorded: string) => (known(field)?.[1] ?? plain)(recorded)
const words = ({ text, unit }: FieldValue) => (unit ? `${text} ${unit}` : text)
export const fieldValue = (field: string, recorded: string) => words(read(field, recorded))

/** "from 50 to 100 GiB", "to 3"; null when the record holds no new value. */
export function fromTo({ field, values }: AuditChange): string | null {
  if (values?.after == null) return null
  const after = read(field, values.after)
  if (values.before === null) return `to ${words(after)}`
  const before = read(field, values.before)
  return `from ${before.unit === after.unit ? before.text : words(before)} to ${words(after)}`
}
