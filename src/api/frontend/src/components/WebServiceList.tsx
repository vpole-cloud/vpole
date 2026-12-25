// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { imageDescription } from '../modules/web-services/imageModel'
import { webServiceList } from '../modules/web-services/listKind'
import { useAppServices } from '../shell/AppContext'
import type { ResourceGroup, WebService } from '../types'
import { listState, type ListRead } from '../ui/listState'
import { ResourceList } from '../ui/ResourceList'

interface WebServiceListProps {
  items: WebService[]
  groups: ResourceGroup[]
  read: ListRead
}

const resolveResourceGroupName = (webService: WebService, groups: ResourceGroup[]) =>
  groups.find((group) => group.id === webService.resourceGroupId)?.name

export function WebServiceList({ items, groups, read }: WebServiceListProps) {
  const { navigation } = useAppServices()
  return (
    <section className="panel">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">Runtime</p>
          <h2 className="panel__title">Web services</h2>
        </div>
        <span className="panel__meta">{items.length} visible</span>
      </div>

      <ResourceList
        kind={webServiceList}
        state={listState(read, items.length)}
        read={read}
        create={{
          href: navigation.resourceHref({
            resourceTypeId: 'pole/web-service',
            resourceId: 'create',
          }),
        }}
      >
        <div className="list">
          {items.map((item) => {
            const image = imageDescription(item.spec)
            const groupName = resolveResourceGroupName(item, groups)

            return (
              <article className="list-row" key={item.id}>
                <div className="list-row__primary">
                  <h3>{item.name}</h3>
                  <p>
                    {item.deployments
                      .flatMap((deployment) => deployment.ingress?.hostnames ?? [])
                      .join(', ') || 'No public hostname reported yet.'}
                  </p>
                </div>
                <div className="list-row__secondary">
                  <span>
                    {item.deployments.length} target{item.deployments.length === 1 ? '' : 's'}
                  </span>
                  <span className="list-row__meta">
                    {groupName || 'Unknown group'} · {image}
                  </span>
                </div>
              </article>
            )
          })}
        </div>
      </ResourceList>
    </section>
  )
}
