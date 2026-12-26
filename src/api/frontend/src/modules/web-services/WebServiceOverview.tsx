// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { CopyButton, CopyFact } from '../../ui/CopyButton'
import { RelativeTime } from '../../ui/RelativeTime'
import { ResourceEndpoints } from '../../ui/ResourceEndpoints'
import { RunningInstances } from '../../ui/RunningInstances'
import { RecentChanges } from '../audit/RecentChanges'
import type { ObservedPods } from '../operations/useObservedPods'
import { changeTitle, isPending } from './changeModel'
import { fetchWebServiceChange, fetchWebServiceChanges } from './changesApi'
import { ChangeExplanation } from './ChangeSummary'
import type { WebServiceChange } from './changeTypes'
import { imageDescription } from './imageModel'
import { webServiceType } from './pages'
import { resourceConnectionPermissions } from './permissions'
import type { WebService } from './types'
import { UsedResources } from './UsedResources'
import { rolloutNow, useSameRelease } from './useSameRelease'
import { WithPods } from './WithPods'

/** What runs now, where it answers and what it uses. */
export function WebServiceOverview({
  service,
  canConfigure,
  onRefresh,
}: {
  service: WebService
  canConfigure: boolean
  /** Reads the service again. */
  onRefresh: () => Promise<unknown>
}) {
  const { navigation, tenant } = useAppServices()
  const { id, placement, resourceGroupId } = service
  return (
    <>
      <Address service={service} canConfigure={canConfigure} />
      <div className="page-columns page-columns--even">
        <WithPods placement={placement}>
          {(pods) => <RunningNow service={service} pods={pods} onRefresh={onRefresh} />}
        </WithPods>
        {tenant.can(resourceConnectionPermissions.read, { resourceGroupId }) && (
          <UsedResources service={service} canConfigure={canConfigure} />
        )}
      </div>
      <RecentChanges
        resourceType={webServiceType}
        resourceId={id}
        resourceGroupId={resourceGroupId}
        allHref={navigation.href('web-services', id, 'activity')}
      />
      <ResourceEndpoints live resourceType={webServiceType} resourceId={id} />
    </>
  )
}

function Address({ service, canConfigure }: { service: WebService; canConfigure: boolean }) {
  const { navigation } = useAppServices()
  const { exposure, placement, spec } = service
  const isPublic = exposure.mode === 'Public'
  const hostnames = isPublic ? (placement?.ingress?.hostnames ?? []) : []
  const port = spec.config.portMappings.at(0)?.targetPort
  return (
    <section className="panel" aria-label="Address">
      <div className="panel__header">
        <h2 className="panel__title">Address</h2>
        {canConfigure && (
          <a href={navigation.href('web-services', service.id, 'configuration')}>
            {isPublic ? 'Manage hostnames' : 'Change access'}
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
        {!isPublic
          ? 'Not open to the internet.'
          : hostnames.length
            ? `Open to the internet.${port ? ` Traffic goes to port ${port} of the application.` : ''}`
            : 'The service is public, but it has no public address yet.'}
      </p>
    </section>
  )
}

function RunningNow({
  service,
  pods,
  onRefresh,
}: {
  service: WebService
  pods: ObservedPods | null
  onRefresh: () => Promise<unknown>
}) {
  const { api, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { id, placement, spec } = service
  const shared = {
    scope: [api.baseUrl, api.tenantId],
    resourceGroupId: service.resourceGroupId,
    realtime: (['web-services', 'operations', 'source-builds'] as const).map((topic) => ({
      topic,
      tenantId: api.tenantId,
      resourceId: id,
    })),
    interval: 20000,
  }
  const current = useScopedQuery({
    ...shared,
    key: ['web-services', 'change', id, 'current'],
    // Before the first image there is no release to read.
    enabled: spec.image !== null,
    load: (signal) =>
      fetchWebServiceChange(api.baseUrl, id, 'current', credential(), api.tenantId, signal),
  })
  // The first page of Deployments: what is newer than the release that runs stands at its top.
  const changes = useScopedQuery({
    ...shared,
    key: ['web-services', 'changes', id, null],
    load: (signal) =>
      fetchWebServiceChanges(api.baseUrl, id, undefined, credential(), api.tenantId, signal),
  })
  const change = current.resource?.change
  const release = change?.release
  const [newest] = changes.resource?.items ?? []
  const newer = newest && !newest.release ? newest : null
  useVisibleRefresh(Boolean(change && isPending(change)), current.refresh, 2500, shared.realtime)
  useVisibleRefresh(Boolean(newest && isPending(newest)), changes.refresh, 2500, shared.realtime)
  useSameRelease(service, release?.revision, current.refresh, onRefresh)
  const pageOf = (item: WebServiceChange) =>
    navigation.href('web-services', id, 'deployments', item.id)
  const observed = pods?.current
  // Before the first image nothing can run, whatever an observation finds.
  const started = pods !== null && spec.image !== null
  const newerBuild = release ? 'A newer build' : 'The last build'
  return (
    <section className="panel" aria-label="Running now">
      <h2 className="panel__title">Running now</h2>
      {started ? <RunningInstances pods={pods} /> : <p>This service does not run yet.</p>}
      {/* The list names an earlier release, so it is not read on its own. */}
      {change && (changes.resource || changes.failure) && (
        <ChangeExplanation
          service={service}
          change={change}
          now={rolloutNow(service, pods)}
          known={changes.resource?.items ?? []}
        />
      )}
      {newer && (
        <p className="change__reason" data-testid="newer-change">
          {newer.stoppedAt === 'Build'
            ? `${newerBuild} failed: `
            : newer.stoppedAt
              ? `${newerBuild} made no release: `
              : release
                ? 'A newer build is running: '
                : 'A build is running: '}
          <a href={pageOf(newer)}>{changeTitle(newer)}</a>,{' '}
          <RelativeTime at={newer.occurredAtUtc} />
        </p>
      )}
      {current.failure && current.errorStatus !== 404 && (
        <Notice tone="error">
          {current.failure} It is not known which release is the newest.{' '}
          <Button onClick={() => void current.refresh()}>Try again</Button>
        </Notice>
      )}
      <dl className="web-service-facts">
        {change && release && (
          <div>
            <dt>Release</dt>
            <dd>
              <a href={pageOf(change)}>{release.revision}</a>
            </dd>
          </div>
        )}
        {started && (
          <div>
            <dt>Restarts</dt>
            <dd>
              {observed
                ? observed.pods.reduce((total, pod) => total + pod.restartCount, 0)
                : 'Unknown'}
            </dd>
          </div>
        )}
        {change?.commit && (
          <div>
            <dt>Commit</dt>
            <dd>
              <code>{change.commit.sha.slice(0, 7)}</code>
              {change.build && ` on ${change.build.branch}`}
            </dd>
          </div>
        )}
        <div>
          <dt>Internet access</dt>
          <dd>{spec.internetAccess ? 'Allowed' : 'Blocked'}</dd>
        </div>
        {placement && (
          <div>
            <dt>Compute</dt>
            <dd>{placement.compute.displayName}</dd>
          </div>
        )}
        {spec.image && <CopyFact wide name="Image" value={imageDescription(spec)} />}
      </dl>
    </section>
  )
}
