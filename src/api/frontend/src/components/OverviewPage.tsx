// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { SummaryPanel } from './SummaryPanel'
import { ResourceGroupList } from './ResourceGroupList'
import { WebServiceList } from './WebServiceList'
import type { LoadStatus, OverviewData } from '../types'

interface OverviewPageProps {
  overview: {
    status: LoadStatus
    error: string
    data: OverviewData
  }
}

export function OverviewPage({ overview }: OverviewPageProps) {
  const totalResources = overview.data.resourceGroups.reduce(
    (total, group) => total + group.resourceCount,
    0,
  )

  return (
    <div className="overview-page">
      <section className="hero-panel hero-panel--plain">
        <div className="hero-panel__main">
          <p className="hero-panel__eyebrow">Overview</p>
          <h1 className="hero-panel__title">Control plane</h1>
          <p className="hero-panel__description">
            Inspect resources in the active tenant and open their configuration and deployment
            details.
          </p>
        </div>
      </section>

      <section className="summary-grid" aria-label="Summary">
        <SummaryPanel
          label="Resource groups"
          value={String(overview.data.resourceGroups.length)}
          helper="Organize environments, apps, and platform services."
        />
        <SummaryPanel
          label="Managed resources"
          value={String(totalResources)}
          helper="Resources discovered across the visible groups."
        />
        <SummaryPanel
          label="Web services"
          value={String(overview.data.webServices.length)}
          helper="Current application deployments surfaced by the API."
        />
      </section>

      <section className="overview-layout">
        <ResourceGroupList
          items={overview.data.resourceGroups}
          status={overview.status}
          error={overview.error}
        />
        <WebServiceList
          items={overview.data.webServices}
          groups={overview.data.resourceGroups}
          status={overview.status}
          error={overview.error}
        />
      </section>
    </div>
  )
}
