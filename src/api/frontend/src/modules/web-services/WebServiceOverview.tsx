// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useAppServices } from '../../shell/AppContext'
import { CopyButton } from '../../ui/CopyButton'
import { ResourceEndpoints } from '../../ui/ResourceEndpoints'
import { UsedResources } from '../../ui/UsedResources'
import { RecentChanges } from '../audit/RecentChanges'
import { resourceConnectionPermissions } from '../operations/permissions'
import { ServiceTelemetry, type TelemetryServiceOnPage } from '../telemetry/ServiceTelemetry'
import { webServiceType } from './pages'
import { RunningNow } from './RunningNow'
import type { WebService } from './types'
import { WithPods } from './WithPods'

/** What runs now, where it answers and what it uses. */
export function WebServiceOverview({
  service,
  telemetry,
  canConfigure,
  onRefresh,
}: {
  service: WebService
  telemetry: TelemetryServiceOnPage
  canConfigure: boolean
  /** Reads the service again. */
  onRefresh: () => Promise<unknown>
}) {
  const { navigation, tenant } = useAppServices()
  const { id, placement, resourceGroupId, spec } = service
  return (
    <>
      <Address service={service} canConfigure={canConfigure} />
      <div className="page-columns page-columns--even">
        <WithPods placement={placement}>
          {(pods) => <RunningNow service={service} pods={pods} onRefresh={onRefresh} />}
        </WithPods>
        {tenant.can(resourceConnectionPermissions.read, { resourceGroupId }) && (
          <UsedResources
            resourceType={webServiceType}
            resourceId={id}
            resourceGroupId={resourceGroupId}
            secretIds={Object.values(spec.config.secretEnvironmentReferences ?? {}).map(
              ({ secretId }) => secretId,
            )}
            nothing="This service uses no other resource."
            action={
              <a href={navigation.href('web-services', id, 'connections')}>
                {canConfigure ? 'Connect a resource' : 'All connections'}
              </a>
            }
          />
        )}
      </div>
      <ServiceTelemetry service={telemetry} />
      <RecentChanges
        resourceType={webServiceType}
        resourceId={id}
        resourceGroupId={resourceGroupId}
        allHref={navigation.href('web-services', id, 'activity')}
      />
      <ResourceEndpoints live onlyWithContent resourceType={webServiceType} resourceId={id} />
    </>
  )
}

function Address({ service, canConfigure }: { service: WebService; canConfigure: boolean }) {
  const { navigation } = useAppServices()
  const { exposure, placement, spec } = service
  const isPublic = exposure.mode === 'Public'
  const hostnames = isPublic ? (placement?.ingress?.hostnames ?? []) : []
  const port = spec.config.portMappings.at(0)?.targetPort
  const { metrics } = spec
  return (
    <section className="panel" aria-label="Address">
      <div className="panel__header">
        <h2 className="panel__title">Address</h2>
        {canConfigure && (
          <a href={navigation.href('web-services', service.id, 'configuration')}>
            {isPublic ? 'Manage domains' : 'Change access'}
          </a>
        )}
      </div>
      {hostnames.length > 0 && (
        <ul className="service-addresses">
          {hostnames.map((hostname) => (
            <li key={hostname}>
              <a href={`https://${hostname}`} target="_blank" rel="noopener noreferrer">
                https://{hostname}
              </a>
              <CopyButton name="Address" value={`https://${hostname}`} />
            </li>
          ))}
        </ul>
      )}
      <p className="field__hint">
        {port === undefined
          ? `No address. This service has no ports, so nothing can connect to it.${metrics ? ` vPole reads its metrics on port ${metrics.port}.` : ''}`
          : !isPublic
            ? 'Not open to the internet.'
            : hostnames.length
              ? `Open to the internet.${port ? ` Traffic goes to port ${port} of the application.` : ''}`
              : 'The service is public, but it has no public address yet.'}
      </p>
    </section>
  )
}
