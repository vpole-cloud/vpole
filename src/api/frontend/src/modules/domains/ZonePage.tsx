// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Fragment, useState } from 'react'
import { fetchDomainZone, fetchDomainZoneBindings } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { readListQuery } from '../../shell/workspaceState'
import type { DomainZoneBindingUsage, TenantDomainZone } from '../../types'
import { Button, DataTable, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { Facts } from '../../ui/Facts'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { ChevronIcon } from '../../ui/icons'
import { Pagination } from '../../ui/InventoryControls'
import { Menu } from '../../ui/Menu'
import { PlacementStatus } from '../../ui/PlacementSummary'
import { PageHeader, ResourceNotFound, ResourcePage } from '../../ui/ResourcePage'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { ResourceActivity } from '../audit/ResourceActivity'
import { isRemovable, zoneList, zoneManager, zoneSections, zoneType } from './pages'
import { domainPermissions } from './permissions'
import { useDomainQuery } from './queries'
import { ZoneRemovalDialog } from './ZoneRemovalDialog'

export function ZonePage(props: { id: string; section: string }) {
  return (
    <TenantAccessGate title={zoneList} permission={domainPermissions.read}>
      <Zone {...props} />
    </TenantAccessGate>
  )
}

function Zone({ id, section }: { id: string; section: string }) {
  const { api, tenant, navigation } = useAppServices()
  const details = useDomainQuery(['domains', 'zone', id], (token, signal) =>
    fetchDomainZone(api.baseUrl, id, token, api.tenantId, signal),
  )
  const { pageNumber, pageSize } = readListQuery(navigation.search)
  const addresses = useDomainQuery(
    ['domains', 'owners', id, pageNumber, pageSize],
    (token, signal) =>
      fetchDomainZoneBindings(
        api.baseUrl,
        id,
        { pageNumber, pageSize },
        token,
        api.tenantId,
        signal,
      ),
    { interval: 20000 },
  )
  const [removing, setRemoving] = useState(false)
  const zone = details.resource
  const parent = { label: zoneList, href: navigation.href('domains') }
  if (details.errorStatus === 404 || (!zone && details.errorStatus === 400))
    return <ResourceNotFound kind="domain zone" parent={parent} />
  if (!zone)
    return (
      <div className="page">
        <PageHeader parent={parent} title="Domain zone" />
        <EmptyState
          title={
            details.status === 'error' ? 'Unable to open this domain zone.' : 'Loading domain zone…'
          }
          error={details.status === 'error'}
        >
          {details.error && <p>{details.error}</p>}
          {details.status === 'error' && (
            <Button onClick={() => void details.refresh()}>Try again</Button>
          )}
        </EmptyState>
      </div>
    )
  const canRemove = isRemovable(zone, tenant.can(domainPermissions.delete))
  return (
    <ResourcePage
      id={id}
      parent={parent}
      title={zone.domain}
      description={
        zone.kind === 'generated'
          ? 'vPole made this zone for the addresses that it generates. It cannot be removed here.'
          : 'Reserved for the addresses of this tenant’s services.'
      }
      // A zone runs nothing, so it has no status.
      status={null}
      actions={
        canRemove && (
          <Menu
            label="More actions"
            className="ui-menu--actions"
            trigger={
              <>
                More actions <ChevronIcon />
              </>
            }
            groups={[
              {
                items: [
                  {
                    id: 'remove',
                    label: 'Remove zone',
                    danger: true,
                    onSelect: () => setRemoving(true),
                  },
                ],
              },
            ]}
          />
        )
      }
      notices={
        <>
          <GitOwnershipNotice status={zone.gitOps} />
          {details.error && (
            <Notice tone="error">
              {details.error} The zone shown may be out of date.{' '}
              <Button onClick={() => void details.refresh()}>Try again</Button>
            </Notice>
          )}
        </>
      }
      section={section}
      sections={zoneSections}
    >
      {section === 'overview' && (
        <>
          <Addresses zone={zone} read={addresses} pageNumber={pageNumber} pageSize={pageSize} />
          <section className="panel" aria-label="Details">
            <h2 className="panel__title">Details</h2>
            <Facts
              facts={[
                ['Managed by', zoneManager(zone)],
                ['Technical name', zone.technicalName],
                [
                  zone.kind === 'generated' ? 'Created' : 'Reserved',
                  new Date(zone.createdAtUtc).toLocaleString(),
                ],
              ]}
            />
          </section>
        </>
      )}
      {section === 'activity' && <ResourceActivity resourceType={zoneType} resourceId={id} />}
      {removing && canRemove && (
        <ZoneRemovalDialog
          zone={zone}
          addressCount={
            hasHealthyCurrentQueryData(addresses) ? addresses.resource.totalCount : null
          }
          onClose={() => setRemoving(false)}
          onOutdated={() => Promise.all([details.refresh(), addresses.refresh()])}
        />
      )}
    </ResourcePage>
  )
}

/** A narrow screen breaks a long address before a dot rather than within a word. */
const Hostname = ({ children }: { children: string }) =>
  children.split('.').map((label, index) => (
    <Fragment key={index}>
      {index > 0 && (
        <>
          <wbr />.
        </>
      )}
      {label}
    </Fragment>
  ))

function Addresses({
  zone,
  read,
  pageNumber,
  pageSize,
}: {
  zone: TenantDomainZone
  read: ReturnType<typeof useDomainQuery<Awaited<ReturnType<typeof fetchDomainZoneBindings>>>>
  pageNumber: number
  pageSize: number
}) {
  const { api, tenant, navigation, resourceTypes } = useAppServices()
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    tenantId: api.tenantId,
    token: api.token,
    enabled: Boolean(tenant.active),
  })
  const page = read.resource
  const generated = zone.kind === 'generated'
  const open = (values: { page: number; pageSize?: number }) => {
    const params = new URLSearchParams(navigation.search)
    params.set('page', String(values.page))
    params.set('pageSize', String(values.pageSize ?? pageSize))
    navigation.setSearch(params)
  }
  const service = ({ binding, resourceDisplayName }: DomainZoneBindingUsage) =>
    !resourceDisplayName ? (
      'Not available'
    ) : resourceTypes.some(({ id }) => id === binding.resourceType) ? (
      <a
        href={navigation.resourceHref({
          resourceTypeId: binding.resourceType,
          resourceId: binding.resourceId,
          section: binding.resourceType === 'pole/web-service' ? 'configuration' : undefined,
        })}
      >
        {resourceDisplayName}
      </a>
    ) : (
      resourceDisplayName
    )
  const group = ({ resourceGroupId }: DomainZoneBindingUsage) =>
    resourceGroupId ? (
      <a
        href={navigation.resourceHref({
          resourceTypeId: 'pole/resource-group',
          resourceId: resourceGroupId,
        })}
      >
        {groups.items.find(({ id }) => id === resourceGroupId)?.name ??
          (groups.isInitialLoading ? 'Loading…' : resourceGroupId)}
      </a>
    ) : (
      '—'
    )
  return (
    <section className="panel" aria-label="Addresses">
      <h2 className="panel__title">Addresses</h2>
      {read.error && (
        <Notice tone="error">
          {read.error} <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      {!page && !read.error && <p className="field__hint">Loading addresses…</p>}
      {page && page.totalCount === 0 && (
        <p>
          {generated ? (
            'No address uses this zone now. vPole adds one for each web service that is open to the internet.'
          ) : (
            <>
              No address uses this zone yet. To add one, open a{' '}
              <a href={navigation.href('web-services')}>web service</a>, go to its section
              Configuration and choose “Add an address”.
            </>
          )}
        </p>
      )}
      {page && page.totalCount > 0 && page.items.length === 0 && (
        <EmptyState title="This page is empty">
          <Button onClick={() => open({ page: 1 })}>Go to the first page</Button>
        </EmptyState>
      )}
      {page && page.items.length > 0 && (
        <>
          <DataTable
            label="Addresses"
            items={page.items}
            itemKey={({ binding }) => binding.id}
            columns={[
              {
                id: 'address',
                label: 'Address',
                render: (usage) => (
                  <>
                    <a
                      className="ui-table__long"
                      href={`https://${usage.binding.hostname}`}
                      target="_blank"
                      rel="noopener noreferrer"
                    >
                      <Hostname>{usage.binding.hostname}</Hostname>
                    </a>
                    <small className="narrow-only">
                      {service(usage)}
                      {usage.resourceGroupId && <> in {group(usage)}</>}
                    </small>
                  </>
                ),
              },
              { id: 'service', label: 'Web service', wideOnly: true, render: service },
              {
                id: 'status',
                label: 'Service status',
                render: ({ placement }) =>
                  placement ? (
                    <PlacementStatus placement={placement} />
                  ) : (
                    <StatusBadge>Not available</StatusBadge>
                  ),
              },
              { id: 'group', label: 'Resource group', wideOnly: true, render: group },
              {
                id: 'origin',
                label: 'Added by',
                render: ({ binding, gitOps }) =>
                  gitOps ? 'Git' : binding.kind === 'generated' ? 'vPole' : 'This tenant',
              },
            ]}
          />
          <p className="field__hint">
            {generated
              ? 'An address appears when its service opens to the internet, and goes when the service becomes private.'
              : 'An address is added and removed in the section Configuration of its web service.'}{' '}
            vPole does not check DNS or the certificate.
          </p>
        </>
      )}
      {page && (page.totalCount > 8 || pageNumber > 1) && (
        <Pagination
          label="Addresses"
          page={page}
          pageNumber={pageNumber}
          pageSize={pageSize}
          onPage={(number) => open({ page: number })}
          onPageSize={(size) => open({ page: 1, pageSize: size })}
        />
      )}
    </section>
  )
}
