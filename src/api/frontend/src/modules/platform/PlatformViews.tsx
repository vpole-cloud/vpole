// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ResourceOperations } from '../../ui/ResourceOperations'
import { TenantAccessGate } from '../../ui/TenantAccessGate'
import { OverviewPage } from '../../components/OverviewPage'
import { IntegrationsPage } from '../../components/IntegrationsPage'
import { StorageSettingsPage } from '../../components/StorageSettingsPage'
import { useOverviewData } from './useOverviewData'
import { useGitIntegrationsManager } from './useGitIntegrationsManager'
import { useStorageSettingsManager } from './useStorageSettingsManager'
import { useAppServices } from '../../shell/AppContext'
import { gitProviderPermissions } from './permissions'

function useTenantApiOptions() {
  const { api, tenant } = useAppServices()
  return {
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: Boolean(tenant.active),
  }
}

export function OverviewView() {
  const { tenant, resourceTypes, navigation } = useAppServices()
  const overview = useOverviewData(useTenantApiOptions())
  return (
    <div className="ui-stack">
      <OverviewPage overview={overview} />
      {tenant.active && <ResourceOperations />}
      {tenant.active && (
        <section className="panel" aria-label="Resource catalogs">
          <h2 className="panel__title">Resource catalogs</h2>
          <p className="field__hint">Open a resource catalog in the active tenant.</p>
          <div className="row-actions">
            {resourceTypes.map((type) => (
              <a
                key={type.id}
                className="button"
                href={navigation.resourceHref({ resourceTypeId: type.id, resourceId: 'catalog' })}
              >
                {type.label}
              </a>
            ))}
          </div>
        </section>
      )}
    </div>
  )
}

export function IntegrationsView() {
  return (
    <TenantAccessGate title="Integrations" permission={gitProviderPermissions.read}>
      <TenantIntegrations />
    </TenantAccessGate>
  )
}

function TenantIntegrations() {
  const { tenant, navigation } = useAppServices()
  const manager = useGitIntegrationsManager({
    ...useTenantApiOptions(),
    canManageProviders: tenant.can(gitProviderPermissions.manage),
    canAnalyze: tenant.can(gitProviderPermissions.read),
  })
  return (
    <IntegrationsPage
      manager={manager}
      connectHref={navigation.href('connect-github')}
      canManageProviders={tenant.can(gitProviderPermissions.manage)}
      canAnalyze={tenant.can(gitProviderPermissions.read)}
    />
  )
}

export function StorageView() {
  const { api, auth } = useAppServices()
  const storage = useStorageSettingsManager({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    enabled: auth.isPlatformAdmin,
  })
  return (
    <StorageSettingsPage
      key={auth.isPlatformAdmin ? 'admin' : 'viewer'}
      {...storage}
      onRefresh={storage.refresh}
      onCreate={storage.create}
      onUpdate={storage.update}
      onDelete={storage.remove}
      onDeleteDismissed={storage.clearRemoveError}
      onSelectTarget={storage.selectTarget}
      canManage={auth.isPlatformAdmin}
    />
  )
}
