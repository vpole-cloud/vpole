// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { dayAndTime } from '../../ui/dayAndTime'
import type {
  Cluster,
  ClusterPermissions,
  ConnectClusterInput,
  ConnectionInput,
  Ingress,
  IsolationInput,
  NetworkSource,
  UpdateClusterInput,
} from './types'

/** The source that the server lets reach public applications. */
export const publicIngress = 'public-ingress'

export interface ClusterChanges {
  enabled?: boolean
  acceptsWorkloads?: boolean
  addresses?: { ingress: Ingress; source: NetworkSource }
}

/**
 * A write replaces the whole configuration. Other sources and destinations, such as those of backups and
 * telemetry, go back as they came: without them running resources would lose their connections.
 */
export function clusterUpdate(
  { displayName, enabled, acceptsWorkloads, workloadConfiguration, revision }: Cluster,
  changes: ClusterChanges,
): UpdateClusterInput {
  const { ingress, networkSources, networkDestinations } = workloadConfiguration
  const { addresses } = changes
  return {
    displayName,
    enabled: changes.enabled ?? enabled,
    acceptsWorkloads: changes.acceptsWorkloads ?? acceptsWorkloads,
    workloadConfiguration: {
      ingress: addresses?.ingress ?? ingress,
      networkSources: {
        entries: {
          ...networkSources.entries,
          ...(addresses && { [publicIngress]: addresses.source }),
        },
      },
      networkDestinations: { entries: networkDestinations.entries },
    },
    revision,
  }
}

export const newCluster = (connection: ConnectionInput): ConnectClusterInput => ({
  technicalName: 'primary',
  displayName: 'Primary cluster',
  enabled: true,
  acceptsWorkloads: true,
  workloadConfiguration: {
    ingress: null,
    networkSources: { entries: {} },
    networkDestinations: { entries: {} },
  },
  connection,
})

/** `ok` works, `attention` keeps something from working, and `open` is neither. */
export interface RowState {
  state: 'ok' | 'attention' | 'open'
  text: string
}

const version = ({ capabilities: { kubernetesVersion } }: Cluster) =>
  kubernetesVersion &&
  `Kubernetes ${/^v?(\d+\.\d+)/.exec(kubernetesVersion)?.[1] ?? kubernetesVersion}`

/** The result of the last check. It says nothing about this moment, so the time always stands beside it. */
export function describeCheck(cluster: Cluster, now: number) {
  const { status, lastCheckedAtUtc, lastHealthyAtUtc } = cluster.health
  if (status === 'Unknown' || !lastCheckedAtUtc)
    return { tone: 'neutral', badge: 'Not checked yet', text: '' } as const
  const checked = `checked ${dayAndTime(lastCheckedAtUtc, now)}`
  const seen = version(cluster)
  const text = seen ? `${seen}, ${checked}` : `C${checked.slice(1)}`
  if (status === 'Healthy') return { tone: 'success', badge: 'Last check passed', text } as const
  return {
    tone: 'danger',
    badge: 'Last check failed',
    text: `${text}. ${lastHealthyAtUtc ? `The last check that passed was ${dayAndTime(lastHealthyAtUtc, now)}.` : 'No check has passed yet.'}`,
  } as const
}

export const connectionKinds = {
  InCluster: 'vPole runs in the cluster',
  Kubeconfig: 'Kubeconfig',
  ServiceAccount: 'Service account token',
} as const
const reachedWith = {
  InCluster: 'with its own service account',
  Kubeconfig: 'with a kubeconfig',
  ServiceAccount: 'with a service account token',
} as const

/** What a failed check means and what to do. The codes come from the server's check of a connection. */
const failures: Record<string, string> = {
  ConnectionTimeout:
    'The cluster did not answer in time. Check the network between vPole and the cluster. If its address changed, replace the credentials.',
  ConnectionUnavailable:
    'vPole could not connect to the cluster. Check the network between them. If its address or certificate changed, replace the credentials.',
  KubernetesApiUnavailable:
    'The cluster refused the check or could not complete it. If the credentials are no longer valid, replace them.',
  StoredConnectionUnavailable: 'vPole cannot use the stored credentials. Replace them.',
  InvalidServerIdentity: 'The cluster answered, but it did not say which cluster it is.',
  ClusterIdentityMismatch:
    'Another cluster answered at this address, so vPole does not use it. Replace the credentials with those of the connected cluster.',
  InsufficientNamespacePermissions:
    'vPole reached the cluster, but its credentials do not allow it to manage namespaces.',
  InsufficientNetworkPolicyPermissions:
    'vPole reached the cluster, but its credentials do not allow it to manage network policies.',
  InsufficientServiceAccountPermissions:
    'vPole reached the cluster, but its credentials do not allow it to create and change service accounts.',
}

export function describeConnection({ health, connection }: Cluster): RowState {
  if (health.status === 'Healthy')
    return {
      state: 'ok',
      text: `vPole reached the cluster ${reachedWith[connection.kind]} and has the permissions it needs`,
    }
  if (health.status === 'Unknown')
    return { state: 'open', text: 'vPole has not checked this connection yet.' }
  return {
    state: 'attention',
    text: failures[health.failureCode ?? ''] ?? health.failureMessage ?? 'The last check failed.',
  }
}

/** The stored answer stays when a check fails, so it is shown then too; the permissions are not known. */
export function describeIsolation(cluster: Cluster): RowState {
  const { networkPolicy, capabilities, health } = cluster
  if (capabilities.isKnown && networkPolicy.reason === 'WriterPermissionsMissing')
    return {
      state: 'attention',
      text: 'The credentials do not allow vPole to manage network policies, so applications cannot start.',
    }
  if (health.failureCode === 'ClusterIdentityMismatch')
    return { state: 'open', text: 'Not known while another cluster answers.' }
  switch (storedAnswer(cluster)) {
    case 'yes':
      return {
        state: 'ok',
        text: `Confirmed: the cluster applies network policies. ${networkPolicy.enforcedFromPodStart ? 'The rules apply before a new pod starts.' : 'New pods wait until their rules apply.'}`,
      }
    case 'allow':
      return {
        state: 'attention',
        text: 'The cluster does not apply network policies. Applications are allowed, and those of different tenants can reach each other.',
      }
    case 'no':
      return {
        state: 'attention',
        text: 'The cluster does not apply network policies, so applications cannot start.',
      }
    case '':
      return {
        state: 'attention',
        text: 'Nobody has confirmed that the cluster applies network policies. Until then applications cannot start.',
      }
  }
}

export function describeAddresses({ workloadConfiguration }: Cluster): RowState {
  const { ingress, networkSources } = workloadConfiguration
  if (ingress?.publicBaseDomain && networkSources.entries[publicIngress])
    return { state: 'ok', text: `Services get names under ${ingress.publicBaseDomain}` }
  return {
    state: 'open',
    text: ingress
      ? 'The settings are not complete, so every application stays private.'
      : 'Not set up. Every application stays private.',
  }
}

export function describeApplications(cluster: Cluster): RowState {
  if (!cluster.enabled)
    return {
      state: 'attention',
      text: 'Paused while the connection is turned off, and changes to existing applications wait. What already runs keeps running.',
    }
  if (!cluster.acceptsWorkloads)
    return { state: 'attention', text: 'Paused. What already runs keeps running.' }
  // The server refuses new applications in these cases too, although nobody has paused them.
  if (cluster.networkPolicy.readiness === 'EnforcementRequired')
    return {
      state: 'attention',
      text: `Paused until ${!cluster.capabilities.isKnown ? 'a check passes' : cluster.networkPolicy.reason === 'WriterPermissionsMissing' ? 'the credentials have the missing permissions' : 'the network isolation is settled'}, and changes to existing applications wait. What already runs keeps running.`,
    }
  return {
    state: 'ok',
    text: 'Accepted. Turn this off before maintenance; what already runs keeps running.',
  }
}

/** `classes` are the storage classes of the cluster, and `mapped` those that a profile uses. */
export function describeStorage(classes: readonly string[], mapped: readonly string[]): RowState {
  if (!classes.length)
    return {
      state: 'attention',
      text: 'The cluster has no storage class, so nothing can keep data.',
    }
  const count = classes.filter((name) => mapped.includes(name)).length
  if (!count)
    return {
      state: 'attention',
      text: 'No storage class has a profile, so databases cannot be created.',
    }
  return {
    state: 'ok',
    text: `${count} of ${classes.length} storage ${classes.length === 1 ? 'class has' : 'classes have'} a profile`,
  }
}

const permissionNames: [keyof ClusterPermissions, string][] = [
  ['canGet', 'read'],
  ['canCreate', 'create'],
  ['canUpdate', 'update'],
  ['canPatch', 'patch'],
  ['canDelete', 'delete'],
]
export function describePermissions(isKnown: boolean, permissions: ClusterPermissions): string {
  if (!isKnown) return 'Not known'
  const missing = permissionNames.filter(([name]) => !permissions[name]).map(([, word]) => word)
  return missing.length ? `Missing: ${missing.join(', ')}` : 'Complete'
}

/** One permission has no field in the answer: the check only fails without it. */
const listMissing = ({ health, capabilities: { networkPolicy } }: Cluster) =>
  health.failureCode === 'InsufficientNetworkPolicyPermissions' &&
  permissionNames.every(([name]) => networkPolicy[name])

export const describeNetworkPolicyPermissions = (cluster: Cluster) =>
  listMissing(cluster)
    ? 'Missing: list'
    : describePermissions(cluster.capabilities.isKnown, cluster.capabilities.networkPolicy)

export type IsolationAnswer = 'yes' | 'no' | 'allow'
/** Both answers as one value, because they are one decision. */
export type IsolationDecision = '' | 'no' | 'allow' | 'yes-wait' | 'yes-start'

export const decisionOf = (
  answer: IsolationAnswer | '',
  fromPodStart: boolean,
): IsolationDecision => (answer === 'yes' ? (fromPodStart ? 'yes-start' : 'yes-wait') : answer)

export const answerOf = (decision: IsolationDecision): IsolationAnswer | '' =>
  decision === 'yes-wait' || decision === 'yes-start' ? 'yes' : decision

/** The stored answer. Empty until a person has answered for these credentials. */
export const storedAnswer = ({
  networkPolicy: { enforcement, overrideEnabled },
}: Cluster): IsolationAnswer | '' =>
  enforcement === 'Supported'
    ? 'yes'
    : enforcement === 'Unsupported'
      ? overrideEnabled
        ? 'allow'
        : 'no'
      : ''

export const isolationInput = (
  answer: IsolationAnswer,
  fromPodStart: boolean,
  revision: number,
): IsolationInput => ({
  enforcement: answer === 'yes' ? 'Supported' : 'Unsupported',
  allowIsolationNotEnforced: answer === 'allow',
  enforcedFromPodStart: answer === 'yes' ? fromPodStart : null,
  revision,
})

/**
 * Whether pods get or lose the wait for their rules, which changes and so restarts them. `maybe` when that depends
 * on the answer for the former credentials, which the server no longer returns.
 */
export function restartsApplications(
  cluster: Cluster,
  answer: IsolationAnswer | '',
  fromPodStart: boolean,
): boolean | 'maybe' {
  if (!answer || answer === 'no') return false
  const stored = storedAnswer(cluster)
  const storedStart = cluster.networkPolicy.enforcedFromPodStart
  // After new credentials the answer is gone, but the pods still run as the last one left them.
  if (!stored) {
    if (storedStart) return answer === 'yes' && !fromPodStart
    // Before the first answer nothing could start.
    return cluster.connection.version > 1 && 'maybe'
  }
  return (stored === 'yes' && !storedStart) !== (answer === 'yes' && !fromPodStart)
}

export interface AddressesDraft {
  baseDomain: string
  ingressClass: string
  issuer: string
  source: 'Pod' | 'Cidr'
  namespace: string
  labels: string
  cidr: string
}

export function addressesOf({ workloadConfiguration }: Cluster): AddressesDraft {
  const { ingress, networkSources } = workloadConfiguration
  const source = networkSources.entries[publicIngress]
  const pods = source?.kind === 'Pod' ? source : undefined
  return {
    baseDomain: ingress?.publicBaseDomain ?? '',
    ingressClass: ingress?.ingressClassName ?? '',
    issuer: ingress?.clusterIssuerName ?? '',
    source: source?.kind ?? 'Pod',
    namespace: pods?.namespace ?? '',
    labels: Object.entries(pods?.podLabels ?? {})
      .map(([name, value]) => `${name}=${value}`)
      // The order says nothing, and the server does not promise one.
      .sort()
      .join('\n'),
    cidr: source?.kind === 'Cidr' ? source.cidr : '',
  }
}

/** The part of the form about the pods of the ingress controller: its values only make sense together. */
export type IngressPods = Pick<AddressesDraft, 'source' | 'namespace' | 'labels' | 'cidr'>

export const describePods = ({ source, namespace, labels, cidr }: IngressPods) =>
  source === 'Cidr'
    ? cidr
    : namespace && `${namespace}: ${labels.split('\n').filter(Boolean).join(', ')}`

/** Pod labels, one per line. Null when a line is no label or repeats one. */
export function readLabels(text: string): Record<string, string> | null {
  const lines = text
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean)
  const entries = lines.map((line) => {
    const at = line.indexOf('=')
    return [line.slice(0, Math.max(at, 0)).trim(), line.slice(at + 1).trim()] as const
  })
  const labels = Object.fromEntries(entries)
  return entries.length &&
    entries.every(([name]) => name) &&
    Object.keys(labels).length === entries.length
    ? labels
    : null
}

/** What the form saves, or null while something is missing. */
export function addressesInput(draft: AddressesDraft): ClusterChanges['addresses'] | null {
  const [baseDomain, ingressClass, issuer, namespace, cidr] = [
    draft.baseDomain,
    draft.ingressClass,
    draft.issuer,
    draft.namespace,
    draft.cidr,
  ].map((value) => value.trim())
  const podLabels = readLabels(draft.labels)
  const source: NetworkSource | null =
    draft.source === 'Cidr'
      ? cidr
        ? { kind: 'Cidr', cidr }
        : null
      : namespace && podLabels
        ? { kind: 'Pod', namespace, podLabels }
        : null
  if (!baseDomain || !ingressClass || !issuer || !source) return null
  return {
    ingress: {
      ingressClassName: ingressClass,
      clusterIssuerName: issuer,
      publicBaseDomain: baseDomain,
    },
    source,
  }
}
