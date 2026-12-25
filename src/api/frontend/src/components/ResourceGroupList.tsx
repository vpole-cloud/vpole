// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { resourceGroupList } from '../modules/resource-groups/listKind'
import { useAppServices } from '../shell/AppContext'
import type { ResourceGroup } from '../types'
import { listState, type ListRead } from '../ui/listState'
import { ResourceList } from '../ui/ResourceList'

interface ResourceGroupListProps {
  items: ResourceGroup[]
  read: ListRead
}

export function ResourceGroupList({ items, read }: ResourceGroupListProps) {
  const { navigation } = useAppServices()
  return (
    <section className="panel">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">Inventory</p>
          <h2 className="panel__title">Resource groups</h2>
        </div>
        <span className="panel__meta">{items.length} visible</span>
      </div>

      <ResourceList
        kind={resourceGroupList}
        state={listState(read, items.length)}
        read={read}
        create={{
          href: navigation.resourceHref({
            resourceTypeId: 'pole/resource-group',
            resourceId: 'create',
          }),
        }}
      >
        <div className="list">
          {items.map((item) => (
            <article className="list-row" key={item.id}>
              <div className="list-row__primary">
                <h3>{item.name}</h3>
                <p>{item.description || 'No description provided yet.'}</p>
              </div>
              <div className="list-row__secondary">
                <span>{item.resourceCount} resources</span>
                <span className="list-row__meta">
                  {item.tags.length > 0 ? item.tags.join(', ') : 'No tags'}
                </span>
              </div>
            </article>
          ))}
        </div>
      </ResourceList>
    </section>
  )
}
