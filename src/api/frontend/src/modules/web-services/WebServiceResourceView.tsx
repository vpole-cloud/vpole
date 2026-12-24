// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { imageDescription } from './imageModel'
import { GitOwnershipNotice } from '../../ui/GitOwnershipNotice'
import { useApiScope } from '../../data/useApiScope'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useEffect, useState } from 'react'
import { SourceBuildPanel } from '../../components/SourceBuildPanel'
import { WebServiceDeploymentsPanel } from '../../components/WebServiceDeploymentsPanel'
import { WebServiceForm } from '../../components/WebServiceForm'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { TabPanel, Tabs } from '../../ui/Tabs'
import { ResourceEndpoints } from '../../ui/ResourceEndpoints'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { useSourceBuildsManager } from './useSourceBuilds'
import { useWebServicesManager } from './useWebServiceManager'
import type { ResourceGroup, WebService } from '../../types'
import { useWebService } from './useWebService'
import { serviceSections, type ServiceSection } from './workspaceState'
import { WebServiceDependencies, type DependencyPermissions } from './WebServiceDependencies'
import { WebServiceDomains } from './WebServiceDomains'
import { WebServiceOperations } from './WebServiceOperations'
import { ResourceHealth } from '../../ui/ResourceHealth'
import { WebServiceReleases } from './WebServiceReleases'
import { ResourceActivity } from '../audit/ResourceActivity'
import { accessDenied } from '../../shell/permissions'
import { gitProviderPermissions } from '../platform/permissions'
import { secretPermissions } from '../secrets/permissions'
import {
  resourceConnectionPermissions,
  sourceBuildPermissions,
  webServicePermissions,
} from './permissions'

const sectionLabels: Record<ServiceSection, string> = {
  overview: 'Overview',
  configuration: 'Configuration',
  dependencies: 'Dependencies',
  deployments: 'Deployments',
  domains: 'Domains',
  builds: 'Builds',
  releases: 'Releases',
  operations: 'Operations',
  activity: 'Activity',
}

export function WebServiceResourceView({
  id,
  section,
  active,
  groups,
  onSection,
  onLoaded,
  onDirtyChange,
  onChanged,
}: {
  id: string
  section: ServiceSection
  active: boolean
  groups: ResourceGroup[]
  onSection: (id: string, section: ServiceSection) => void
  onLoaded: (service: WebService) => void
  onDirtyChange: (id: string, dirty: boolean) => void
  onChanged: () => void
}) {
  const { api, tenant, notifications } = useAppServices()
  const { isCurrent } = useApiScope(api)
  const details = useWebService(id, api, active)
  const manager = useWebServicesManager({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: false,
    refreshAfterMutation: false,
    active: active && ['configuration', 'deployments'].includes(section),
    resourceGroupId: details.service?.resourceGroupId,
  })
  const inGroup = { resourceGroupId: details.service?.resourceGroupId }
  // Desired configuration is editable only without a Git owner and after the first artifact.
  const editable = !details.service?.gitOps && details.service?.spec.image !== null
  const canConfigure = tenant.can(webServicePermissions.write, inGroup) && editable
  const dependencies: DependencyPermissions = {
    configure: canConfigure,
    connect: tenant.can(resourceConnectionPermissions.write, inGroup) && editable,
    disconnect: tenant.can(resourceConnectionPermissions.delete, inGroup) && editable,
    bindSecrets: tenant.can(secretPermissions.write, inGroup) && editable,
    bindManagedSecrets: tenant.can(secretPermissions.managedBindingsWrite, inGroup) && editable,
  }
  const canBuild = tenant.can(sourceBuildPermissions.write, inGroup)
  const canReadSources = !accessDenied(tenant, gitProviderPermissions.read)
  const builds = useSourceBuildsManager({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    webServiceId: id,
    canWrite: canBuild,
    readSources: canReadSources,
    enabled: active && section === 'builds',
  })
  const [configurationDirty, setConfigurationDirty] = useState(false)
  const [deploymentDirty, setDeploymentDirty] = useState(false)
  const [buildDirty, setBuildDirty] = useState(false)
  const [dependencyDirty, setDependencyDirty] = useState(false)
  const [domainDirty, setDomainDirty] = useState(false)
  const dirty =
    configurationDirty || deploymentDirty || buildDirty || dependencyDirty || domainDirty
  const [formVersion, setFormVersion] = useState(0)
  const [configurationSave, setConfigurationSave] = useState<
    { kind: 'idle' } | { kind: 'saving' } | { kind: 'accepted'; revision: number }
  >({ kind: 'idle' })
  const saving = configurationSave.kind === 'saving'
  const [discarding, setDiscarding] = useState(false)
  const [visited, setVisited] = useState<ServiceSection[]>([section])
  // Keep a section mounted after its first visit, including externally selected sections.
  if (!visited.includes(section)) setVisited([...visited, section])
  const service = details.service
  if (
    configurationSave.kind === 'accepted' &&
    service &&
    service.activeRevision >= configurationSave.revision
  ) {
    setConfigurationSave({ kind: 'idle' })
    setFormVersion((current) => current + 1)
  }
  const refreshDetails = details.refresh
  const completedBuild = builds.jobs
    .filter((job) => ['succeeded', 'failed'].includes(job.state.status))
    .map((job) => `${job.id}:${job.state.status}`)
    .join(',')
  useEffect(() => {
    if (completedBuild) void refreshDetails()
  }, [completedBuild, refreshDetails])
  const reconciling =
    service?.deployments.some((deployment) =>
      ['Prepared', 'WaitingForRuntimeCell', 'Pending', 'Reconciling'].includes(deployment.status),
    ) ?? false
  useVisibleRefresh(active && reconciling, refreshDetails, 2500, [
    { topic: 'web-services', tenantId: api.tenantId, resourceId: id },
    { topic: 'operations', tenantId: api.tenantId, resourceId: id },
    { topic: 'source-builds', tenantId: api.tenantId, resourceId: id },
  ])
  useUnsavedChanges(dirty, service?.name ?? 'Web service')
  useEffect(() => {
    onDirtyChange(id, dirty)
    return () => onDirtyChange(id, false)
  }, [dirty, id, onDirtyChange])
  useEffect(() => {
    if (service) onLoaded(service)
  }, [onLoaded, service])
  const isolationScopeId = service?.isolationScopeId ?? undefined
  const publicIngress = service?.exposure.mode === 'Public'
  const hasService = Boolean(service)
  const deploymentsVisited = visited.includes('deployments')
  const loadAvailableTargets = manager.loadAvailableTargets
  useEffect(() => {
    if (!hasService || !deploymentsVisited) return
    const controller = new AbortController()
    void loadAvailableTargets(isolationScopeId, publicIngress, controller.signal)
    return () => controller.abort()
  }, [isolationScopeId, publicIngress, loadAvailableTargets, hasService, deploymentsVisited])

  const mutate = async <T,>(action: () => Promise<T>) => {
    const result = await action()
    await details.refreshAfterWrite()
    if (!isCurrent()) throw new DOMException('Aborted', 'AbortError')
    onChanged()
    return result
  }
  if (!service)
    return (
      <EmptyState
        title={details.status === 'error' ? 'Unable to open this service.' : 'Loading service…'}
        error={details.status === 'error'}
      >
        {details.error && (
          <>
            <p>{details.error}</p>
            <Button onClick={() => void details.refresh()}>Retry</Button>
          </>
        )}
      </EmptyState>
    )

  const panelId = `web-service-${id}`
  return (
    <div className="web-service-resource">
      <header className="ui-page-header">
        <div>
          <p className="ui-page-eyebrow">
            Web service ·{' '}
            {groups.find((group) => group.id === service.resourceGroupId)?.name ?? 'Resource group'}
          </p>
          <h1>{service.name}</h1>
          <p>{imageDescription(service.spec)}</p>
        </div>
        <Button
          aria-label="Refresh service details"
          onClick={() => void details.refresh()}
          disabled={details.status === 'loading'}
        >
          Refresh
        </Button>
      </header>
      <GitOwnershipNotice status={service?.gitOps} />
      {service.lifecycle === 'AwaitingFirstArtifact' && (
        <Notice>
          The configuration is accepted. Workload and routes await the first successful build.
        </Notice>
      )}
      {service.lifecycle === 'Prepared' && (
        <Notice>
          The service is prepared and does not run yet. Complete its build configuration.
        </Notice>
      )}
      {details.error && (
        <Notice tone="error">{details.error} Last fetched configuration is shown.</Notice>
      )}
      {manager.submitError && section !== 'configuration' && (
        <Notice tone="error">{manager.submitError}</Notice>
      )}
      <Tabs
        id={panelId}
        label={`${service.name} sections`}
        tabs={serviceSections.map((value) => ({ id: value, label: sectionLabels[value] }))}
        activeId={section}
        onSelect={(value) => onSection(id, value as ServiceSection)}
        variant="section"
      />
      <TabPanel id={panelId} tabId="overview" activeId={section}>
        <section className="panel web-service-overview">
          <div className="panel__header">
            <h2 className="panel__title">Service overview</h2>
            <StatusBadge>{service.exposure.mode}</StatusBadge>
          </div>
          <dl className="web-service-facts">
            <div>
              <dt>Image</dt>
              <dd>
                <code>{imageDescription(service.spec)}</code>
              </dd>
            </div>
            <div>
              <dt>Resource group</dt>
              <dd>
                {groups.find((group) => group.id === service.resourceGroupId)?.name ??
                  service.resourceGroupId}
              </dd>
            </div>
            <div>
              <dt>Internet access</dt>
              <dd>{service.spec.internetAccess ? 'Allowed' : 'Blocked'}</dd>
            </div>
            <div>
              <dt>Active revision</dt>
              <dd>{service.activeRevision}</dd>
            </div>
            <div>
              <dt>Deployments</dt>
              <dd>{service.deployments.length}</dd>
            </div>
          </dl>
          <div className="web-service-target-summary">
            {service.deployments.map((deployment) => (
              <div key={deployment.deploymentId}>
                <span>
                  {deployment.compute.displayName} · {deployment.fixedReplicas} replica
                  {deployment.fixedReplicas === 1 ? '' : 's'}
                </span>
                <StatusBadge
                  tone={
                    deployment.status === 'Applied'
                      ? 'success'
                      : deployment.status.includes('Fail')
                        ? 'danger'
                        : 'info'
                  }
                >
                  {deployment.status}
                </StatusBadge>
              </div>
            ))}
          </div>
          <p className="field__hint">
            Deployment status reports reconciliation. Inspect targets, generations and hostnames in
            Deployments.
          </p>
        </section>
        <ResourceHealth
          placements={service.deployments}
          active={active && section === 'overview'}
          resourceType="pole/web-service"
        />
        {active && section === 'overview' && (
          <ResourceEndpoints resourceType="pole/web-service" resourceId={id} />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="operations" activeId={section}>
        {active && section === 'operations' && (
          <WebServiceOperations id={id} active canRetry={canConfigure} />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="activity" activeId={section}>
        {active && section === 'activity' && (
          <ResourceActivity
            resourceType="pole/web-service"
            resourceId={id}
            resourceGroupId={inGroup.resourceGroupId}
          />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="releases" activeId={section}>
        {active && section === 'releases' && (
          <WebServiceReleases
            service={service}
            onChanged={async () => {
              const updated = await details.refreshAfterWrite()
              if (isCurrent()) onChanged()
              return updated
            }}
          />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="configuration" activeId={section}>
        {configurationSave.kind === 'accepted' && (
          <Notice>
            Configuration was accepted. Refresh service details before editing again; the last
            fetched configuration is shown.
          </Notice>
        )}
        {visited.includes('configuration') &&
          (canConfigure ? (
            <div className="web-service-editor">
              <WebServiceForm
                key={formVersion}
                mode="edit"
                initialValue={service}
                resourceGroups={groups}
                availableTargets={manager.availableTargets}
                targetsStatus={manager.targetsStatus}
                computeProfilesByTarget={manager.computeProfilesByTarget}
                onLoadTargets={manager.loadAvailableTargets}
                onLoadComputeProfiles={manager.loadComputeProfiles}
                submitStatus={saving ? 'loading' : manager.submitStatus}
                submitError={manager.submitError}
                submitDisabled={configurationSave.kind === 'accepted'}
                onDirtyChange={setConfigurationDirty}
                onCancelEdit={() => setDiscarding(true)}
                onSubmit={async (input) => {
                  if (configurationSave.kind !== 'idle') return
                  setConfigurationSave({ kind: 'saving' })
                  try {
                    const accepted = await manager.update(id, input)
                    setConfigurationSave({ kind: 'accepted', revision: accepted.resourceRevision })
                    const updated = await details.refreshAfterWrite()
                    if (!isCurrent()) return
                    if (updated && updated.activeRevision >= accepted.resourceRevision) {
                      setFormVersion((current) => current + 1)
                      setConfigurationSave({ kind: 'idle' })
                    }
                    onChanged()
                    notifications.publish(`Configuration accepted for ${service.name}.`)
                  } catch (error) {
                    setConfigurationSave({ kind: 'idle' })
                    throw error
                  }
                }}
              />
            </div>
          ) : (
            <EmptyState
              title={
                service.gitOps
                  ? 'Edit this configuration in Git.'
                  : service.spec.image === null
                    ? 'Configuration changes become available after the first artifact.'
                    : 'Your access does not allow changing this.'
              }
            />
          ))}
      </TabPanel>
      <TabPanel id={panelId} tabId="deployments" activeId={section}>
        {visited.includes('deployments') && (
          <WebServiceDeploymentsPanel
            webService={service}
            availableTargets={manager.availableTargets}
            computeProfilesByTarget={manager.computeProfilesByTarget}
            canWrite={canConfigure}
            onDirtyChange={setDeploymentDirty}
            onLoadComputeProfiles={manager.loadComputeProfiles}
            onAddDeployment={(...args) => mutate(() => manager.addDeployment(...args))}
            onUpdateDeployment={(...args) => mutate(() => manager.updateDeployment(...args))}
            onRemoveDeployment={(...args) => mutate(() => manager.removeDeployment(...args))}
            onRetryDeployment={(...args) => mutate(() => manager.retryDeployment(...args))}
          />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="domains" activeId={section}>
        {visited.includes('domains') && (
          <WebServiceDomains
            key={`${api.baseUrl}:${api.tenantId}:${id}`}
            service={service}
            active={active && section === 'domains'}
            onDirtyChange={setDomainDirty}
            onChanged={async () => {
              await details.refreshAfterWrite()
              if (isCurrent()) onChanged()
            }}
          />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="dependencies" activeId={section}>
        {visited.includes('dependencies') && (
          <WebServiceDependencies
            active={active && section === 'dependencies'}
            key={`${api.baseUrl}:${api.tenantId}:${id}`}
            service={service}
            can={dependencies}
            onDirtyChange={setDependencyDirty}
            onChanged={async () => {
              await details.refreshAfterWrite()
              if (isCurrent()) onChanged()
            }}
          />
        )}
      </TabPanel>
      <TabPanel id={panelId} tabId="builds" activeId={section}>
        {visited.includes('builds') && (
          <SourceBuildPanel
            webService={service}
            manager={builds}
            canWrite={canBuild}
            onDirtyChange={setBuildDirty}
            active={active && section === 'builds'}
          />
        )}
      </TabPanel>
      {discarding && (
        <ConfirmationDialog
          title="Discard configuration changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setFormVersion((current) => current + 1)
            setDiscarding(false)
            requestAnimationFrame(() =>
              document.getElementById(`${panelId}-tab-configuration`)?.focus(),
            )
          }}
        >
          Your unsaved configuration changes will be lost.
        </ConfirmationDialog>
      )}
    </div>
  )
}
