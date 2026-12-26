// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { SourceBuildPanel } from '../../components/SourceBuildPanel'
import { WebServiceDeploymentPanel } from '../../components/WebServiceDeploymentPanel'
import { WebServiceForm } from '../../components/WebServiceForm'
import { useApiScope } from '../../data/useApiScope'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import { ConfirmationDialog, EmptyState, Notice } from '../../ui/components'
import { gitProviderPermissions } from '../platform/permissions'
import type { WebService } from './types'
import { useSourceBuildsManager } from './useSourceBuilds'
import { useWebServiceEligibility } from './useWebServiceEligibility'
import { useWebServicesManager } from './useWebServiceManager'
import { WebServiceDomains } from './WebServiceDomains'

/**
 * The settings of a service as they were before its pages: the form, the size, the domains and the source.
 * They move to their own design together, and everything that only they need stays in this file.
 */
export function WebServiceSettings({
  service,
  active,
  canConfigure,
  canBuild,
  onDirtyChange,
  onRefresh,
  onChanged,
}: {
  service: WebService
  /** Whether the section is open; it stays mounted, so a draft survives a look at another one. */
  active: boolean
  canConfigure: boolean
  canBuild: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => Promise<WebService | null>
  onChanged: () => Promise<unknown>
}) {
  const { api, tenant, notifications } = useAppServices()
  const { isCurrent, identity } = useApiScope(api)
  const { id } = service
  const connection = { apiBaseUrl: api.baseUrl, token: api.token, tenantId: api.tenantId }
  const groups = useResourceGroupChoices({ ...connection, enabled: active })
  const manager = useWebServicesManager({
    ...connection,
    enabled: false,
    refreshAfterMutation: false,
    resourceGroupId: service.resourceGroupId,
  })
  const computeProfiles = useWebServiceEligibility(
    api,
    active && canConfigure,
    service.resourceGroupId,
  )
  const builds = useSourceBuildsManager({
    ...connection,
    webServiceId: id,
    canWrite: canBuild,
    readSources: !accessDenied(tenant, gitProviderPermissions.read),
    enabled: active,
  })
  const [form, setForm] = useState(false)
  const [size, setSize] = useState(false)
  const [domains, setDomains] = useState(false)
  const [source, setSource] = useState(false)
  const dirty = form || size || domains || source
  useEffect(() => onDirtyChange(dirty), [dirty, onDirtyChange])

  const [formVersion, setFormVersion] = useState(0)
  const [discarding, setDiscarding] = useState(false)
  const [save, setSave] = useState<
    { kind: 'idle' } | { kind: 'saving' } | { kind: 'accepted'; revision: number }
  >({ kind: 'idle' })
  if (save.kind === 'accepted' && service.activeRevision >= save.revision) {
    setSave({ kind: 'idle' })
    setFormVersion((current) => current + 1)
  }

  return (
    <div className="web-service-settings">
      {save.kind === 'accepted' && (
        <Notice>
          Configuration was accepted. The last fetched configuration is shown until the new one
          arrives.
        </Notice>
      )}
      {canConfigure ? (
        <WebServiceForm
          key={formVersion}
          mode="edit"
          initialValue={service}
          resourceGroups={groups.items}
          submitStatus={save.kind === 'saving' ? 'loading' : manager.submitStatus}
          submitError={manager.submitError}
          submitDisabled={save.kind === 'accepted'}
          onDirtyChange={setForm}
          onCancelEdit={() => setDiscarding(true)}
          onSubmit={async (input) => {
            if (save.kind !== 'idle') return
            setSave({ kind: 'saving' })
            try {
              const accepted = await manager.update(service, input)
              setSave({ kind: 'accepted', revision: accepted.resourceRevision })
              await onChanged()
              if (isCurrent()) notifications.publish(`Configuration accepted for ${service.name}.`)
            } catch (error) {
              setSave({ kind: 'idle' })
              throw error
            }
          }}
        />
      ) : (
        <EmptyState
          title={
            service.gitOps
              ? 'Edit this configuration in Git.'
              : service.spec.image === null
                ? 'Configuration changes become available after the first build.'
                : 'Your access does not allow changing this.'
          }
        />
      )}
      <WebServiceDeploymentPanel
        webService={service}
        computeProfiles={computeProfiles}
        canWrite={canConfigure}
        busy={manager.submitStatus === 'loading'}
        onSave={async (scale) => {
          await manager.updateScale(service, scale)
          await onChanged()
          if (!isCurrent()) throw new DOMException('Aborted', 'AbortError')
          notifications.publish(`Deployment change accepted for ${service.name}.`)
        }}
        onDirtyChange={setSize}
      />
      <WebServiceDomains
        key={`${identity}:${id}`}
        service={service}
        active={active}
        onDirtyChange={setDomains}
        onChanged={async () => {
          await onChanged()
        }}
      />
      <SourceBuildPanel
        webService={service}
        manager={builds}
        canWrite={canBuild}
        onDirtyChange={setSource}
        active={active}
      />
      {discarding && (
        <ConfirmationDialog
          title="Discard configuration changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setFormVersion((current) => current + 1)
            setDiscarding(false)
            void onRefresh()
          }}
        >
          Your unsaved configuration changes will be lost.
        </ConfirmationDialog>
      )}
    </div>
  )
}
