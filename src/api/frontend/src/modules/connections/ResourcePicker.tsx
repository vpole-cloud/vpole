// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useState } from 'react'
import { fetchResourceGroupResources } from '../../api'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { Button, Field, Notice } from '../../ui/components'
import { postgresPermissions } from '../postgres/permissions'
import {
  connectableKinds,
  secretType,
  type ConnectedResource,
  type ConnectionSource,
} from './model'
import { resourceConnectionPermissions } from '../operations/permissions'

export interface PickedResource {
  type: string
  id: string
  /** Null until it is read, when a link named only the ID. */
  name: string | null
}

const pageSize = 20

/** Finds a resource or a Secret by its name. It reads one page at a time, also in a large group. */
export function ResourcePicker({
  source,
  active,
  picked,
  connected,
  disabled,
  onPick,
}: {
  source: ConnectionSource
  active: boolean
  picked: PickedResource | null
  connected: readonly ConnectedResource[]
  /** While a connection is saved. */
  disabled: boolean
  onPick: (resource: PickedResource) => void
}) {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const [groupId, setGroupId] = useState(source.resourceGroupId)
  const [type, setType] = useState('')
  const [search, setSearch] = useState('')
  const [pageNumber, setPageNumber] = useState(1)
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: true,
    active,
    permits: (resourceGroupId) =>
      tenant.can(resourceConnectionPermissions.write, { resourceGroupId }),
  })
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['resource-groups', 'inventory', groupId, 'connectable', type, search.trim(), pageNumber],
    load: (signal) =>
      fetchResourceGroupResources(
        api.baseUrl,
        groupId,
        pageNumber,
        pageSize,
        credential(),
        api.tenantId,
        signal,
        { search, ...(type && { resourceType: type }) },
      ),
    active,
    realtime: groupInterests(api.tenantId, groupId),
    resourceGroupId: groupId,
  })
  const radio = useId()
  const inOwnGroup = groupId === source.resourceGroupId
  const kinds = [
    ...Object.entries(connectableKinds).map(([value, { label }]) => ({ value, label })),
    ...(inOwnGroup ? [{ value: secretType, label: 'Secret' }] : []),
  ]
  const page = read.resource
  const offered = (page?.items ?? []).filter(
    ({ resourceId, resourceTypeId }) =>
      resourceId !== source.id && kinds.some(({ value }) => value === resourceTypeId),
  )
  const pages = page ? Math.max(1, Math.ceil(page.totalCount / pageSize)) : 1
  // The way back leads here, so only a page that knows it may create.
  const mayCreate = tenant.can(postgresPermissions.write, { resourceGroupId: groupId })
  const filter = (apply: () => void) => {
    apply()
    setPageNumber(1)
  }
  return (
    <section className="panel" aria-label="Resource">
      <h2 className="panel__title">Resource</h2>
      <div className="connect-resource__filters">
        <Field label="Find by name">
          <input
            className="field__control"
            type="search"
            autoComplete="off"
            maxLength={200}
            value={search}
            onChange={(event) => filter(() => setSearch(event.target.value))}
          />
        </Field>
        <Field label="Kind">
          <select
            className="field__control"
            value={type}
            onChange={(event) => filter(() => setType(event.target.value))}
          >
            <option value="">Everything</option>
            {kinds.map(({ value, label }) => (
              <option key={value} value={value}>
                {label}
              </option>
            ))}
          </select>
        </Field>
        <Field label="Resource group">
          <select
            className="field__control"
            value={groupId}
            onChange={(event) =>
              filter(() => {
                setGroupId(event.target.value)
                if (type === secretType) setType('')
              })
            }
          >
            {/* Its Secrets need no permission for connections. */}
            {!groups.items.some(({ id }) => id === source.resourceGroupId) && (
              <option value={source.resourceGroupId}>The group of the {source.noun}</option>
            )}
            {groups.items.map(({ id, name }) => (
              <option key={id} value={id}>
                {name}
              </option>
            ))}
          </select>
        </Field>
      </div>
      {read.failure && (
        <Notice tone="error">
          {read.failure} <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      <div className="choice-cards" role="radiogroup" aria-label="Resource">
        {offered.map(({ resourceId, resourceTypeId, displayName }) => {
          const chosen = picked?.id === resourceId
          // Only the Secrets of the application are read here, so the others cannot say whose they are.
          const owner = connected.find(
            ({ id, secrets }) =>
              id !== resourceId && secrets.some(({ secret }) => secret.id === resourceId),
          )
          return (
            <label key={resourceId} className={`choice-card${chosen ? ' is-selected' : ''}`}>
              <input
                type="radio"
                name={radio}
                checked={chosen}
                disabled={disabled}
                onChange={() => onPick({ type: resourceTypeId, id: resourceId, name: displayName })}
              />
              <span className="choice-card__text">
                <strong>{displayName}</strong>
                {owner && <span className="field__hint">The password of {owner.name}.</span>}
                {connected.some(({ id }) => id === resourceId) && (
                  <span className="field__hint">
                    Connected already. You can change its variables.
                  </span>
                )}
              </span>
              <span className="field__hint">
                {kinds.find(({ value }) => value === resourceTypeId)?.label}
              </span>
            </label>
          )
        })}
      </div>
      <p role="status">
        {!page
          ? !read.failure && 'Looking for resources…'
          : !offered.length &&
            (search.trim() || type || pages > 1
              ? 'Nothing here matches.'
              : 'This group has nothing to connect to.')}
      </p>
      {pages > 1 && (
        <div className="row-actions">
          <Button disabled={pageNumber <= 1} onClick={() => setPageNumber(pageNumber - 1)}>
            Previous page
          </Button>
          <span>
            Page {pageNumber} of {pages}
          </span>
          <Button disabled={pageNumber >= pages} onClick={() => setPageNumber(pageNumber + 1)}>
            Next page
          </Button>
        </div>
      )}
      {mayCreate && (
        <p className="field__hint">
          Nothing suitable?{' '}
          <a
            href={navigation.resourceHref({
              resourceTypeId: 'pole/postgresql',
              resourceId: 'new',
              group: groupId,
              query: { connectTo: source.id, connectType: source.type },
            })}
          >
            Create a new database
          </a>{' '}
          and come back here.
        </p>
      )}
    </section>
  )
}
