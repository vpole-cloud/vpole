// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { IntroductionOffer } from './IntroductionOffer'
import { SummaryPanel } from './SummaryPanel'
import { ResourceGroupList } from './ResourceGroupList'
import { WebServiceList } from './WebServiceList'
import { resourceGroupList } from '../modules/resource-groups/listKind'
import { useAppServices } from '../shell/AppContext'
import { listState, type ListRead } from '../ui/listState'
import type { OverviewData } from '../types'

interface OverviewPageProps {
  overview: ListRead & { resource: OverviewData | null; data: OverviewData }
}

export function OverviewPage({ overview }: OverviewPageProps) {
  const { tenant } = useAppServices()
  // Everything that runs belongs to a group, and only an empty group can be deleted. So no group means
  // that nothing runs, for a reader who sees every group; no web service alone would not mean it.
  const nothingRuns =
    listState(overview, overview.data.resourceGroups.length) === 'nothing' &&
    tenant.can(resourceGroupList.read)
  const totalResources = overview.data.resourceGroups.reduce(
    (total, group) => total + group.resourceCount,
    0,
  )

  const count = (value: number) =>
    ['loading', 'failed'].includes(listState(overview, value)) ? '—' : String(value)
  return (
    <div className="overview-page">
      <IntroductionOffer />
      <section className="hero-panel hero-panel--plain">
        <div className="hero-panel__main">
          <p className="hero-panel__eyebrow">Overview</p>
          <h1 className="hero-panel__title">
            {nothingRuns ? `Welcome to ${tenant.active?.name}` : 'Control plane'}
          </h1>
          <p className="hero-panel__description">
            {nothingRuns
              ? 'Nothing runs here yet.'
              : 'Inspect resources in the active tenant and open their configuration and deployment details.'}
          </p>
        </div>
      </section>

      {!nothingRuns && (
        <section className="summary-grid" aria-label="Summary">
          <SummaryPanel
            label="Resource groups"
            value={count(overview.data.resourceGroups.length)}
            helper="Organize environments, apps, and platform services."
          />
          <SummaryPanel
            label="Managed resources"
            value={count(totalResources)}
            helper="Resources discovered across the visible groups."
          />
          <SummaryPanel
            label="Web services"
            value={count(overview.data.webServices.length)}
            helper="Current application deployments surfaced by the API."
          />
        </section>
      )}

      <section className="overview-layout">
        <ResourceGroupList items={overview.data.resourceGroups} read={overview} />
        <WebServiceList
          items={overview.data.webServices}
          groups={overview.data.resourceGroups}
          read={overview}
        />
      </section>
    </div>
  )
}
