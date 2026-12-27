// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { listState, type ListKind } from '../../ui/listState'
import { ResourceList } from '../../ui/ResourceList'
import type { ObservedPods } from '../operations/useObservedPods'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { isPending } from './changeModel'
import { fetchWebServiceChanges } from './changesApi'
import { ChangeSummary } from './ChangeSummary'
import { RollbackAction } from './ReleaseActions'
import { useChangeActors } from './useChangeActors'
import './webServices.css'
import type { WebService } from './types'
import { rolloutNow, useSameRelease } from './useSameRelease'

const deployments: ListKind = {
  one: 'deployment',
  many: 'deployments',
  purpose: 'Every build and every change of the configuration appears here with its result.',
}

/**
 * The changes of a service, newest first, one page at a time. The cursors live in the address, so Reload
 * and Back return to the same page.
 */
export function ChangeList({
  service,
  pods,
  onRefresh,
  onChanged,
}: {
  service: WebService
  pods: ObservedPods | null
  /** Reads the service again. */
  onRefresh: () => Promise<unknown>
  onChanged: () => Promise<unknown>
}) {
  const { api, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const cursors = new URLSearchParams(navigation.search).getAll('after')
  const cursor = cursors.at(-1)
  // A build that gets its release moves to the time of the release, so its page is read again.
  const realtime = (['web-services', 'operations', 'source-builds'] as const).map((topic) => ({
    topic,
    tenantId: api.tenantId,
    resourceId: service.id,
  }))
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['web-services', 'changes', service.id, cursor ?? null],
    resourceGroupId: service.resourceGroupId,
    realtime,
    interval: 20000,
    load: (signal) =>
      fetchWebServiceChanges(api.baseUrl, service.id, cursor, credential(), api.tenantId, signal),
  })
  const page = read.isCurrent ? read.resource : null
  const items = page?.items ?? []
  useVisibleRefresh(items.some(isPending), read.refresh, 2500, realtime)
  const current = items.find(({ release }) => release?.isCurrent)?.release?.revision
  useSameRelease(service, current, read.refresh, onRefresh)
  const actorOf = useChangeActors(items)
  const open = (next: readonly string[]) =>
    navigation.setSearch(new URLSearchParams(next.map((value) => ['after', value])))
  // A page can be empty although older ones follow, so only the cursor says that the list ends.
  const next = page?.nextCursor
  const state = listState(read, items.length, { laterPage: cursors.length > 0 })
  return (
    <section className="web-service-deployments" aria-label="Deployments">
      {page && !page.buildsIncluded && (
        <Notice>
          Your access does not include builds here. A build that made no release is not in this
          list.
        </Notice>
      )}
      <ResourceList
        kind={deployments}
        state={state === 'nothing' && next ? 'empty-page' : state}
        read={read}
        onFirstPage={cursors.length ? () => open([]) : undefined}
        plain
      >
        <ol className="panel change-list">
          {items.map((change) => (
            <li key={change.id} data-testid={`change-${change.id}`}>
              <ChangeSummary
                service={service}
                change={change}
                buildsIncluded={page?.buildsIncluded ?? false}
                now={rolloutNow(service, pods)}
                known={items}
                actor={actorOf(change.actor)}
                href={navigation.href('web-services', service.id, 'deployments', change.id)}
                actions={
                  <RollbackAction
                    service={service}
                    change={change}
                    current={current}
                    onAccepted={onChanged}
                  />
                }
              />
            </li>
          ))}
        </ol>
      </ResourceList>
      {(cursors.length > 0 || next) && (
        <nav className="row-actions" aria-label="Pages of deployments">
          {cursors.length > 0 && (
            <Button onClick={() => open(cursors.slice(0, -1))}>Show newer</Button>
          )}
          <Button
            disabled={!hasHealthyCurrentQueryData(read) || !next}
            onClick={() => next && open([...cursors, next])}
          >
            Show older
          </Button>
        </nav>
      )}
    </section>
  )
}
