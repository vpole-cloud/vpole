// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useScopedQuery } from '../../data/useScopedQuery'
import { useApiScope } from '../../data/useApiScope'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { Facts } from '../../ui/Facts'
import { RelativeTime } from '../../ui/RelativeTime'
import { UsedResources } from '../../ui/UsedResources'
import { RecentChanges } from '../audit/RecentChanges'
import { resourceConnectionPermissions } from '../operations/permissions'
import { fetchFunctionUsage } from './api'
import { AttemptsChart } from './AttemptsChart'
import { Handlers } from './Handlers'
import { firstHour, servingRelease, usageByHandler, usageByHour } from './model'
import { functionType } from './pages'
import type { FunctionDetails, FunctionRelease } from './types'
import { useRefreshOn } from './useRefreshOn'
import './functions.css'

/** What the function answers to, how it did in the last day and what runs. Each part reads and fails alone. */
export function FunctionOverview({
  details,
  releases,
}: {
  details: FunctionDetails
  releases: ReturnType<typeof useScopedQuery<FunctionRelease[]>>
}) {
  const { api, tenant, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const { functionApp, activeRevision, pendingRevision, publicUrl } = details
  const { id, resourceGroupId } = functionApp
  const from = firstHour(useNow())
  const usage = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'usage', id],
    interval: 60000,
    resourceGroupId,
    load: (signal) =>
      fetchFunctionUsage(
        api.baseUrl,
        id,
        new Date(from).toISOString(),
        credential(),
        api.tenantId,
        signal,
      ),
  })
  useRefreshOn(from, usage.refreshAfterWrite)
  const buckets = usage.resource?.buckets
  const live = servingRelease(details)
  const shown = activeRevision ?? pendingRevision ?? releases.resource?.[0]
  // Without any release there are no secrets; without an answer nobody knows.
  const secrets =
    shown || releases.resource
      ? Object.values(shown?.spec.configuration.secretReferences ?? {})
      : undefined
  return (
    <>
      <section className="panel" aria-label="Handlers">
        <div className="panel__header">
          <h2 className="panel__title">Handlers</h2>
          {buckets && <span className="field__hint function-note">Last 24 hours</span>}
        </div>
        {!shown && (
          <p className="field__hint">
            {releases.resource
              ? 'This function has no release yet.'
              : releases.failure
                ? 'The handlers are not known, because the releases could not be read.'
                : 'Loading handlers…'}
          </p>
        )}
        {shown && (
          <Handlers
            release={shown}
            live={shown === live}
            functionRoute={functionApp.functionRoute}
            publicUrl={publicUrl}
            usage={buckets && usageByHandler(buckets, from)}
          />
        )}
      </section>
      <section className="panel" aria-label="Attempts by hour">
        {usage.failure && (
          <Notice tone="error">
            The counts could not be read. {usage.failure}{' '}
            {buckets && 'The counts shown may be out of date. '}
            <Button onClick={() => void usage.refresh()}>Try again</Button>
          </Notice>
        )}
        {buckets ? (
          <AttemptsChart hours={usageByHour(buckets, from)} />
        ) : (
          <>
            <h2 className="panel__title">Attempts by hour</h2>
            {!usage.failure && <p className="field__hint">Loading counts…</p>}
          </>
        )}
      </section>
      <div className="page-columns page-columns--even">
        <LiveRelease release={live} />
        {tenant.can(resourceConnectionPermissions.read, { resourceGroupId }) && (
          <UsedResources
            resourceType={functionType}
            resourceId={id}
            resourceGroupId={resourceGroupId}
            secretIds={secrets?.map(({ secretId }) => secretId)}
            nothing="This function uses no other resource."
          />
        )}
      </div>
      <RecentChanges
        resourceType={functionType}
        resourceId={id}
        resourceGroupId={resourceGroupId}
        allHref={navigation.href('functions', id, 'activity')}
      />
    </>
  )
}

function LiveRelease({ release }: { release: FunctionRelease | null }) {
  if (!release)
    return (
      <section className="panel" aria-label="Live release">
        <h2 className="panel__title">Live release</h2>
        <p className="field__hint">No release is live, so nothing starts the handlers.</p>
      </section>
    )
  const { image, scaling, resources } = release.spec
  const { minInstances: min, maxInstances: max } = scaling
  return (
    <section className="panel" aria-label="Live release">
      <h2 className="panel__title">Live release</h2>
      <Facts
        facts={[
          [
            'Release',
            <>
              {release.revisionNumber}, created <RelativeTime at={release.createdAtUtc} />
            </>,
          ],
          [
            'Image',
            <code className="function-text">
              {image.server}/{image.name}:{image.tag}
            </code>,
          ],
          [
            'Instances',
            <>
              {min === max ? min : `${min} to ${max}`}
              {min === 0 && (
                <p className="field__hint function-note">
                  Scale to zero: without work it stops, and the next call or timer starts it again.
                </p>
              )}
            </>,
          ],
          [
            'Each instance',
            <>
              {resources.requests.cpuMillis} mCPU, {resources.requests.memoryMi} MiB
              <p className="field__hint function-note">
                At most {resources.limits.cpuMillis} mCPU, {resources.limits.memoryMi} MiB
              </p>
            </>,
          ],
        ]}
      />
    </section>
  )
}
