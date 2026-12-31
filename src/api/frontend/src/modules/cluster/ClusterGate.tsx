// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice } from '../../ui/components'
import { PageHeader } from '../../ui/ResourcePage'
import { clusterView, connectView } from './pages'
import type { Cluster } from './types'
import { useClusters } from './useClusters'
// Every page of the cluster opens on its own, so the styles come with the part that all of them use.
import './cluster.css'

/** A page of the one cluster. Without exactly one it says so and offers no change. */
export function ClusterGate({
  title,
  description,
  children,
}: {
  /** The heading of a page below the cluster page. The cluster page has its own heading. */
  title?: string
  description?: string
  children: (cluster: Cluster) => ReactNode
}) {
  const { navigation } = useAppServices()
  const { resource: clusters, failure, refresh } = useClusters()
  const [cluster, ...others] = clusters ?? []
  const retry = <Button onClick={() => void refresh()}>Try again</Button>
  const known = cluster && !others.length
  return (
    <div className="page">
      {(title || !known) && (
        <PageHeader
          parent={title ? { label: 'Cluster', href: navigation.href(clusterView) } : undefined}
          title={title ?? 'Cluster'}
        >
          {description}
        </PageHeader>
      )}
      {!clusters ? (
        failure ? (
          <EmptyState title="Unable to load the cluster." error>
            <p>{failure}</p>
            {retry}
          </EmptyState>
        ) : (
          <EmptyState title="Loading the cluster…" />
        )
      ) : others.length ? (
        <EmptyState title="This installation has more than one cluster." error>
          <p>vPole works with one cluster. The console changes none of them.</p>
        </EmptyState>
      ) : !cluster ? (
        <EmptyState title="No cluster is connected">
          <p>vPole needs a Kubernetes cluster to run applications.</p>
          <a className="button button--primary" href={navigation.href(connectView)}>
            Connect the cluster
          </a>
        </EmptyState>
      ) : (
        <>
          {failure && (
            <Notice tone="error">
              {failure} The values shown may be out of date. {retry}
            </Notice>
          )}
          {children(cluster)}
        </>
      )}
    </div>
  )
}
