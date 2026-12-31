// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import { usePlatformScope } from '../../data/usePlatformScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice, StatusBadge } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { Facts } from '../../ui/Facts'
import { AttentionIcon, CheckIcon } from '../../ui/icons'
import { PageHeader } from '../../ui/ResourcePage'
import { fetchKubernetesStorageClasses, fetchStorageProfiles } from '../platform/storageApi'
import { ClusterGate } from './ClusterGate'
import {
  connectionKinds,
  describeAddresses,
  describeApplications,
  describeCheck,
  describeConnection,
  describeIsolation,
  describePermissions,
  describeStorage,
  storedAnswer,
  type ClusterChanges,
  type RowState,
} from './model'
import { addressesView, applicationsAnchor, credentialsView, isolationView } from './pages'
import { refusalText } from './refusals'
import type { Cluster } from './types'
import { useClusterWrites } from './useClusters'

export function ClusterPage() {
  return <ClusterGate>{(cluster) => <Details key={cluster.id} cluster={cluster} />}</ClusterGate>
}

function Details({ cluster }: { cluster: Cluster }) {
  const { navigation } = useAppServices()
  const now = useNow()
  const checking = useClusterWrites()
  const writes = useClusterWrites()
  const [open, setOpen] = useState(false)
  const busy = checking.busy || writes.busy
  const check = describeCheck(cluster, now)
  const refusal = refusalText(checking.error ?? writes.error)
  const change = (changes: ClusterChanges) => {
    checking.clearError()
    void writes.update(cluster, changes)
  }
  const link = (view: string, label: string) => (
    <a className="button" href={navigation.href(view)}>
      {label}
    </a>
  )
  const { capabilities, enabled, acceptsWorkloads } = cluster
  return (
    <>
      <PageHeader
        title="Cluster"
        status={<StatusBadge tone={check.tone}>{check.badge}</StatusBadge>}
        actions={
          <Button
            disabled={busy}
            onClick={() => {
              writes.clearError()
              void checking.check(cluster.id)
            }}
          >
            {checking.busy ? 'Checking…' : 'Check now'}
          </Button>
        }
      >
        {check.text}
      </PageHeader>
      {refusal && <Notice tone="error">{refusal}</Notice>}
      <section className="panel cluster-rows" aria-label="State of the cluster">
        <Row
          name="Connection"
          {...describeConnection(cluster)}
          action={link(credentialsView, 'Replace credentials')}
        />
        <Row
          name="Network isolation"
          {...describeIsolation(cluster)}
          action={link(isolationView, storedAnswer(cluster) ? 'Change' : 'Confirm')}
        />
        <StorageRow cluster={cluster} action={link('storage', 'Open storage')} />
        <Row
          name="Public addresses"
          {...describeAddresses(cluster)}
          action={link(addressesView, cluster.workloadConfiguration.ingress ? 'Change' : 'Set up')}
        />
        <Row
          id={applicationsAnchor}
          name="New applications"
          {...describeApplications(cluster)}
          action={
            <Button
              disabled={busy}
              onClick={() =>
                change(enabled ? { acceptsWorkloads: !acceptsWorkloads } : { enabled: true })
              }
            >
              {!enabled
                ? 'Turn on the connection'
                : acceptsWorkloads
                  ? 'Stop accepting'
                  : 'Accept again'}
            </Button>
          }
        />
      </section>
      <Disclosure title="Connection details" open={open} onToggle={setOpen}>
        <Facts
          facts={[
            ['Name', cluster.displayName],
            ['Kind of connection', connectionKinds[cluster.connection.kind]],
            ['Identity of the cluster', <code key="identity">{cluster.clusterIdentity}</code>],
            [
              'Permissions for namespaces',
              describePermissions(capabilities.isKnown, capabilities.namespace),
            ],
            [
              'Permissions for network policies',
              describePermissions(capabilities.isKnown, capabilities.networkPolicy),
            ],
          ]}
        />
        <p className="panel__meta">
          vPole does not show the address of the API server or the credentials. A new connection
          must lead to the cluster with this identity.
        </p>
      </Disclosure>
    </>
  )
}

function Row({
  id,
  name,
  state,
  text,
  action,
}: RowState & { id?: string; name: string; action: ReactNode }) {
  return (
    <div className="cluster-row" id={id}>
      <span className={`cluster-row__mark cluster-row__mark--${state}`} aria-hidden="true">
        {state === 'ok' ? <CheckIcon /> : state === 'attention' ? <AttentionIcon /> : '–'}
      </span>
      <div>
        <h2>{name}</h2>
        <p>{text}</p>
      </div>
      {action}
    </div>
  )
}

/** The cluster itself lists its storage classes, so nothing is known while it does not answer. */
function StorageRow({ cluster, action }: { cluster: Cluster; action: ReactNode }) {
  const { baseUrl, origin } = usePlatformScope()
  const reached = cluster.enabled && cluster.capabilities.isKnown
  const { resource, failure } = useScopedQuery({
    scope: [baseUrl, undefined],
    key: ['platform-storage', 'coverage', cluster.id, cluster.connection.version],
    enabled: reached,
    privileged: true,
    realtime: [{ topic: 'storage-profiles' }],
    load: async (signal) => {
      const [classes, profiles] = await Promise.all([
        fetchKubernetesStorageClasses(baseUrl, cluster.id, origin.credential(), signal),
        fetchStorageProfiles(baseUrl, origin.credential(), signal),
      ])
      return { classes, profiles }
    },
  })
  const row: RowState = !reached
    ? {
        state: 'open',
        text: `The storage classes are not known while ${cluster.enabled ? 'the cluster does not answer' : 'the connection is turned off'}`,
      }
    : resource
      ? describeStorage(
          resource.classes.map(({ name }) => name),
          resource.profiles.flatMap(({ targetMappings }) =>
            targetMappings.map(({ storageClassName }) => storageClassName),
          ),
        )
      : {
          state: 'open',
          text: failure ? `The storage classes could not be loaded. ${failure}` : 'Loading…',
        }
  return <Row name="Storage" {...row} action={action} />
}
