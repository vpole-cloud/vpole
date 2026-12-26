// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useCluster } from '../../data/useCluster'
import { eligibilityKeys } from '../../data/queryKeys'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useEffect, useState } from 'react'
import {
  createDomainZone,
  deleteDomainZone,
  fetchAvailableDeploymentTargets,
  fetchDomainZone,
  fetchDomainZoneBindings,
  fetchDomainZones,
  fetchResourceGroup,
} from '../../api'
import { useDomainQuery, useDomainScope } from './queries'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { DomainZoneBindingUsage, TenantDomainZone } from '../../types'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import {
  Button,
  ConfirmationDialog,
  EmptyState,
  Field,
  Notice,
  StatusBadge,
  RequiredFieldsNote,
} from '../../ui/components'
import { listState, mayCreate, showsListTools, type ListKind } from '../../ui/listState'
import { PlacementStatus } from '../../ui/PlacementSummary'
import { ResourceList } from '../../ui/ResourceList'
import { ResourceWorkspace, type WorkspaceActions } from '../../ui/ResourceWorkspace'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { TabPanel, Tabs } from '../../ui/Tabs'
import { ResourceActivity } from '../audit/ResourceActivity'
import { domainPermissions } from './permissions'

const sections = ['overview', 'activity'] as const
type Section = (typeof sections)[number]
type Actions = WorkspaceActions<Section>
const domainZoneType = 'pole/domain-zone'
const date = (value: string) => new Date(value).toLocaleString()

const zones = {
  one: 'domain zone',
  many: 'domain zones',
  purpose:
    'A zone reserves a name under the domain of the cluster, for the addresses of your services.',
  create: { label: 'Reserve zone', verb: 'reserve', permission: domainPermissions.write },
} satisfies ListKind

export function DomainsView() {
  return (
    <TenantAccessGate title="Domains" permission={domainPermissions.read}>
      <ResourceWorkspace
        id="domain-zones"
        label="zones"
        newLabel={zones.create.label}
        sections={sections}
        defaultSection="overview"
        Catalog={ZoneCatalog}
        Create={ZoneCreate}
        Resource={ZoneDetails}
        createPermission={domainPermissions.write}
      />
    </TenantAccessGate>
  )
}

function ZoneCatalog({ actions, active }: { actions: Actions; active: boolean }) {
  const { api, tenant, navigation } = useAppServices()
  const list = useDomainQuery(
    ['domains', 'zones'],
    (token, signal) => fetchDomainZones(api.baseUrl, token, api.tenantId, signal),
    { active },
  )
  const targets = useDomainQuery(
    eligibilityKeys.targets('pole/web-service', undefined, true),
    (token, signal) =>
      fetchAvailableDeploymentTargets(api.baseUrl, undefined, token, api.tenantId, signal),
    { active },
  )
  const [search, setSearch] = useState('')
  const items =
    list.resource?.filter((zone) => zone.domain.includes(search.trim().toLowerCase())) ?? []
  const state = listState(list, items.length, {
    // The whole list is here, so an empty one is empty with any filter.
    filtered: Boolean(search.trim() && list.resource?.length),
  })
  const tools = showsListTools(state, list, Boolean(search.trim()))
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Networking</p>
          <h1>Domain zones</h1>
          <p>Tenant-owned reservations and the hostnames assigned to exact deployment targets.</p>
        </div>
        <div className="row-actions">
          <Button
            onClick={() => {
              void list.refresh()
              void targets.refresh()
            }}
          >
            Refresh zones
          </Button>
          {tools && mayCreate(tenant, zones) && (
            <Button variant="primary" onClick={() => actions.open('create')}>
              {zones.create.label}
            </Button>
          )}
        </div>
      </header>
      {tools && (
        <Field label="Find zone">
          <input
            className="field__control"
            value={search}
            onChange={(event) => setSearch(event.target.value)}
            placeholder="Filter by domain"
          />
        </Field>
      )}
      {targets.error && (
        <Notice tone="error">
          Target names could not be loaded. Zone ownership remains available.
        </Notice>
      )}
      <ResourceList
        kind={zones}
        state={state}
        read={list}
        items={items}
        filter={search.trim()}
        onClearFilters={() => setSearch('')}
        create={{ onClick: () => actions.open('create') }}
        table={{
          label: 'Domain zones',
          itemKey: (zone) => zone.id,
          rowTestId: (zone) => `resource-row-${zone.id}`,
          columns: [
            {
              id: 'domain',
              label: 'Domain',
              render: (zone) => (
                <a
                  href={navigation.href('domains', zone.id)}
                  onClick={(event) => {
                    if (!event.ctrlKey && !event.metaKey && !event.shiftKey && event.button === 0) {
                      event.preventDefault()
                      actions.loaded(zone.id, zone.domain)
                      actions.open(zone.id)
                    }
                  }}
                >
                  {zone.domain}
                </a>
              ),
            },
            {
              id: 'kind',
              label: 'Ownership',
              render: (zone) => (
                <StatusBadge>
                  {zone.gitOps
                    ? 'Managed by GitOps'
                    : zone.kind === 'generated'
                      ? 'Generated by deployments'
                      : 'Tenant reservation'}
                </StatusBadge>
              ),
            },
            {
              id: 'target',
              label: 'Target',
              render: (zone) =>
                targets.resource?.find((target) => target.id === zone.deploymentTargetId)
                  ?.displayName ?? 'Target unavailable',
            },
            {
              id: 'name',
              label: 'Technical name',
              render: (zone) => zone.technicalName ?? 'System identity',
            },
            { id: 'updated', label: 'Updated', render: (zone) => date(zone.updatedAtUtc) },
          ],
        }}
      />
      <p className="field__hint">
        Reservations record ownership under configured target domains. External DNS automation and
        domain verification are separate.
      </p>
    </section>
  )
}

function ZoneCreate({ actions, active }: { actions: Actions; active: boolean }) {
  const { api, tenant } = useAppServices()
  const origin = useDomainScope()
  const scope = origin.writeIdentity
  const targets = useDomainQuery(
    eligibilityKeys.targets('pole/web-service', undefined, true),
    (token, signal) =>
      fetchAvailableDeploymentTargets(api.baseUrl, undefined, token, api.tenantId, signal),
    { active },
  )
  const cluster = useCluster(active)
  const [targetId, setTargetId] = useState('')
  const [label, setLabel] = useState('')
  const [technicalName, setTechnicalName] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const mutation = useScopedMutation(scope)
  const dirty = !submitted && Boolean(targetId || label || technicalName)
  useUnsavedChanges(dirty, 'Reserve domain zone')
  const onDirty = actions.dirty
  useEffect(() => {
    onDirty('create', dirty)
    return () => onDirty('create', false)
  }, [dirty, onDirty])
  const target = targets.resource?.find(
    (item) => item.id === targetId && item.hasPublicIngress && item.publicBaseDomain,
  )
  const validTechnicalName = /^[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(technicalName)
  const validLabel = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label.trim().toLowerCase())
  return (
    <section className="panel">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Domains</p>
          <h1>Reserve a domain zone</h1>
          <p>
            Choose a target with configured public ingress. A reservation belongs to this tenant.
          </p>
        </div>
      </header>
      <ClusterPauseNotice cluster={cluster} onCheck={() => void targets.refresh()} />
      <form
        className="database-form"
        onSubmit={(event) => {
          event.preventDefault()
          if (
            cluster.paused ||
            !target ||
            !validLabel ||
            !validTechnicalName ||
            !tenant.can(domainPermissions.write)
          )
            return
          void mutation
            .run(
              (signal) =>
                createDomainZone(
                  api.baseUrl,
                  {
                    deploymentTargetId: targetId,
                    label: label.trim().toLowerCase(),
                    technicalName,
                  },
                  origin.credential(),
                  api.tenantId,
                  signal,
                ),
              async (zone) => {
                setSubmitted(true)
                await Promise.all(
                  [['domains'], ['audit-records']].map((key) =>
                    origin.session.client.invalidateQueries({
                      queryKey: origin.key(key),
                      refetchType: 'active',
                    }),
                  ),
                )
                if (origin.isCurrent()) actions.created(zone.id, zone.domain)
              },
            )
            .catch(() => {})
        }}
      >
        <RequiredFieldsNote />
        <fieldset disabled={mutation.busy || cluster.paused}>
          <div className="form-grid">
            <Field label="Deployment target">
              <select
                className="field__control"
                required
                value={targetId}
                onChange={(event) => setTargetId(event.target.value)}
              >
                <option value="">Select a target</option>
                {targets.resource
                  ?.filter((target) => target.hasPublicIngress && target.publicBaseDomain)
                  .map((target) => (
                    <option key={target.id} value={target.id}>
                      {target.displayName} · {target.publicBaseDomain}
                    </option>
                  ))}
              </select>
            </Field>
            <Field
              label="Technical name"
              hint="Immutable tenant-wide name, separate from the DNS label."
            >
              <input
                className="field__control"
                required
                maxLength={63}
                value={technicalName}
                onChange={(event) => setTechnicalName(event.target.value)}
                placeholder="company-zone"
              />
            </Field>
            <Field label="Zone label" hint="One DNS label: letters, numbers and internal hyphens.">
              <input
                className="field__control"
                required
                maxLength={63}
                value={label}
                onChange={(event) => setLabel(event.target.value)}
                placeholder="company"
              />
            </Field>
          </div>
        </fieldset>
        {target && (
          <p className="form-message">
            Reservation:{' '}
            <strong>
              {label.trim().toLowerCase() || 'label'}.{target.publicBaseDomain}
            </strong>
          </p>
        )}
        {!cluster.paused &&
          targets.status === 'success' &&
          !targets.resource?.some(
            (target) => target.hasPublicIngress && target.publicBaseDomain,
          ) && (
            <Notice>
              No target has public ingress available. Ask the platform administrator to configure a
              public base domain, ingress class and issuer.
            </Notice>
          )}
        {targets.error && <Notice tone="error">{targets.error}</Notice>}
        {mutation.error instanceof Error && <Notice tone="error">{mutation.error.message}</Notice>}
        <div className="row-actions">
          <Button
            type="submit"
            variant="primary"
            disabled={
              mutation.busy || cluster.paused || !target || !validLabel || !validTechnicalName
            }
          >
            Reserve zone
          </Button>
          <Button onClick={() => void targets.refresh()}>Refresh targets</Button>
        </div>
      </form>
    </section>
  )
}

function ZoneDetails({
  id,
  active,
  section,
  onSection,
  actions,
}: {
  id: string
  active: boolean
  section: Section
  onSection: (section: Section) => void
  actions: Actions
}) {
  const { api, tenant } = useAppServices()
  const origin = useDomainScope()
  const scope = `${origin.writeIdentity}:${id}`
  const zone = useDomainQuery(
    ['domains', 'zone', id],
    (token, signal) => fetchDomainZone(api.baseUrl, id, token, api.tenantId, signal),
    { active },
  )
  const [page, setPage] = useState(1)
  const usage = useDomainQuery(
    ['domains', 'owners', id, page],
    (token, signal) => fetchDomainZoneBindings(api.baseUrl, id, page, token, api.tenantId, signal),
    { active, interval: 2500 },
  )
  const targets = useDomainQuery(
    eligibilityKeys.targets('pole/web-service', undefined, true),
    (token, signal) =>
      fetchAvailableDeploymentTargets(api.baseUrl, undefined, token, api.tenantId, signal),
    { active },
  )
  const mutation = useScopedMutation(scope)
  const [removing, setRemoving] = useState<{ scope: string; zone: TenantDomainZone } | null>(null)
  const loaded = actions.loaded
  const domain = zone.resource?.domain
  useEffect(() => {
    if (domain) loaded(id, domain)
  }, [domain, id, loaded])
  if (!zone.resource)
    return (
      <EmptyState
        title={zone.status === 'error' ? 'Zone unavailable in this tenant.' : 'Loading zone…'}
        error={zone.status === 'error'}
      >
        <Button onClick={() => void zone.refresh()}>Retry zone</Button>
      </EmptyState>
    )
  const current = zone.resource
  const panelId = `domain-zone-${id}`
  const removable =
    tenant.can(domainPermissions.delete) &&
    hasHealthyCurrentQueryData(zone) &&
    hasHealthyCurrentQueryData(usage) &&
    current.id === id &&
    current.kind === 'managed-reservation' &&
    !current.gitOps &&
    usage.resource.totalCount === 0
  const eligibleRemoval =
    removable &&
    removing?.scope === scope &&
    removing.zone.id === current.id &&
    removing.zone.revision === current.revision &&
    removing.zone.domain === current.domain &&
    removing.zone.deploymentTargetId === current.deploymentTargetId
  return (
    <section className="panel ui-stack">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">Tenant domain zone</p>
          <h1>{current.domain}</h1>
        </div>
        <div className="row-actions">
          <Button
            onClick={() => {
              void zone.refresh()
              void usage.refresh()
              void targets.refresh()
            }}
          >
            Refresh ownership
          </Button>
          {tenant.can(domainPermissions.delete) && current.kind === 'managed-reservation' && (
            <Button
              variant="danger"
              disabled={mutation.busy || !removable}
              onClick={() => {
                if (removable && !mutation.busy) setRemoving({ scope, zone: current })
              }}
            >
              Remove reservation
            </Button>
          )}
        </div>
      </header>
      {[zone.error, usage.error, mutation.error instanceof Error ? mutation.error.message : '']
        .filter(Boolean)
        .map((error, index) => (
          <Notice key={index} tone="error">
            {error}
          </Notice>
        ))}
      <Tabs
        id={panelId}
        label={`${current.domain} sections`}
        activeId={section}
        variant="section"
        onSelect={(value) => onSection(value as Section)}
        tabs={[
          { id: 'overview', label: 'Overview' },
          { id: 'activity', label: 'Activity' },
        ]}
      />
      <TabPanel id={panelId} tabId="overview" activeId={section}>
        <dl className="web-service-facts">
          <div>
            <dt>Ownership</dt>
            <dd>
              {current.gitOps
                ? 'Managed by GitOps'
                : current.kind === 'generated'
                  ? 'Generated by deployments'
                  : 'Tenant reservation'}
            </dd>
          </div>
          <div>
            <dt>Target</dt>
            <dd>
              {targets.resource?.find((target) => target.id === current.deploymentTargetId)
                ?.displayName ?? 'Target unavailable'}
            </dd>
          </div>
          <div>
            <dt>Created</dt>
            <dd>{date(current.createdAtUtc)}</dd>
          </div>
          <div>
            <dt>Updated</dt>
            <dd>
              {date(current.updatedAtUtc)} · revision {current.revision}
            </dd>
          </div>
        </dl>
        {current.kind === 'generated' ? (
          <Notice>Generated zones and hostnames are maintained by their owning deployments.</Notice>
        ) : (
          <Notice>
            Detach every custom hostname from its owning resource before removing this reservation.
            The backend rechecks ownership on removal.
          </Notice>
        )}
        <h2 className="panel__title">Hostname owners</h2>
        {!usage.resource?.items.length ? (
          <EmptyState
            title={
              usage.status === 'loading'
                ? 'Loading hostname owners…'
                : usage.status === 'error'
                  ? 'Ownership could not be loaded.'
                  : 'No hostname bindings on this page.'
            }
          >
            <Button onClick={() => void usage.refresh()}>Refresh hostname owners</Button>
          </EmptyState>
        ) : (
          <div className="list">
            {usage.resource.items.map((item) => (
              <HostnameOwner key={item.binding.id} item={item} active={active} />
            ))}
          </div>
        )}
        <div className="row-actions">
          <Button
            disabled={page === 1 || usage.status === 'loading'}
            onClick={() => setPage(page - 1)}
          >
            Previous owners
          </Button>
          <span>Page {page}</span>
          <Button
            disabled={
              !usage.resource ||
              page * 25 >= usage.resource.totalCount ||
              usage.status !== 'success'
            }
            onClick={() => setPage(page + 1)}
          >
            Next owners
          </Button>
        </div>
        <p className="field__hint">
          Deployed means that the ingress configuration was applied. DNS, certificate readiness and
          application reachability require separate checks.
        </p>
      </TabPanel>
      <TabPanel id={panelId} tabId="activity" activeId={section}>
        {active && section === 'activity' && (
          <ResourceActivity resourceType={domainZoneType} resourceId={id} />
        )}
      </TabPanel>
      {removing && (
        <ConfirmationDialog
          title={`Remove ${removing.zone.domain}?`}
          confirmLabel="Remove reservation"
          confirmDisabled={!eligibleRemoval}
          busy={mutation.busy}
          onCancel={() => setRemoving(null)}
          onConfirm={() => {
            if (!eligibleRemoval || mutation.busy || !origin.isCurrent()) return
            void mutation
              .run(
                (signal) =>
                  deleteDomainZone(
                    api.baseUrl,
                    removing.zone.id,
                    origin.credential(),
                    api.tenantId,
                    signal,
                  ),
                async () => {
                  await Promise.all(
                    [['domains'], ['audit-records']].map((key) =>
                      origin.session.client.invalidateQueries({
                        queryKey: origin.key(key),
                        refetchType: 'active',
                      }),
                    ),
                  )
                  if (origin.isCurrent()) {
                    actions.closed(id)
                  }
                },
              )
              .catch(() => {
                if (origin.isCurrent()) setRemoving(null)
              })
          }}
        >
          <p>This releases this tenant’s zone reservation on its target.</p>
          {!eligibleRemoval && (
            <Notice>
              Reservation ownership changed or is unavailable. Refresh ownership and reopen this
              confirmation.
            </Notice>
          )}
        </ConfirmationDialog>
      )}
    </section>
  )
}

function HostnameOwner({ item, active }: { item: DomainZoneBindingUsage; active: boolean }) {
  const { api, navigation, resourceTypes } = useAppServices()
  const group = useDomainQuery(
    ['resource-groups', 'detail', item.resourceGroupId],
    (token, signal) =>
      item.resourceGroupId
        ? fetchResourceGroup(api.baseUrl, item.resourceGroupId, token, api.tenantId, signal)
        : Promise.resolve(null),
    { enabled: Boolean(item.resourceGroupId), active },
  )
  const known = resourceTypes.some((type) => type.id === item.binding.resourceType)
  return (
    <article className="list-row">
      <div className="list-row__primary">
        <h3>{item.binding.hostname}</h3>
        {item.gitOps && <p>Managed by GitOps</p>}
        <p>
          {item.binding.kind === 'generated' ? 'Generated hostname' : 'Custom alias'} · reserved{' '}
          {date(item.binding.createdAtUtc)}
        </p>
        <p>
          Resource:{' '}
          {item.resourceDisplayName && known ? (
            <a
              href={navigation.resourceHref({
                resourceTypeId: item.binding.resourceType,
                resourceId: item.binding.resourceId,
                section: item.binding.resourceType === 'pole/web-service' ? 'domains' : undefined,
              })}
            >
              {item.resourceDisplayName}
            </a>
          ) : (
            (item.resourceDisplayName ?? 'Owner unavailable')
          )}
        </p>
        {item.resourceGroupId && (
          <p>
            Group:{' '}
            <a
              href={navigation.resourceHref({
                resourceTypeId: 'pole/resource-group',
                resourceId: item.resourceGroupId,
              })}
            >
              {group.resource?.name ?? 'Open resource group'}
            </a>
          </p>
        )}
      </div>
      <div className="list-row__secondary">
        {item.placement ? (
          <PlacementStatus placement={item.placement} />
        ) : (
          <StatusBadge>Deployment unavailable</StatusBadge>
        )}
        {item.placement && (
          <span>
            Generation {item.placement.observedGeneration}/{item.placement.desiredGeneration}
          </span>
        )}
        {item.placement?.failureCode && <span>{item.placement.failureCode}</span>}
      </div>
    </article>
  )
}
