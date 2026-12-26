// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { SourceBuildLogViewer } from '../../components/SourceBuildLogViewer'
import { useApiScope } from '../../data/useApiScope'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useVisibleRefresh } from '../../hooks/useVisibleRefresh'
import { useAppServices } from '../../shell/AppContext'
import { Button, EmptyState, Notice } from '../../ui/components'
import { CopyFact } from '../../ui/CopyButton'
import { fieldLabel, fromTo } from '../audit/fields'
import { inInstanceOrder } from '../operations/instanceOrder'
import type { ObservedPods } from '../operations/useObservedPods'
import { fetchWebServiceChange } from './changesApi'
import {
  isPending,
  ownInstances,
  rollbackRefusals,
  webAddress,
  type RolloutNow,
} from './changeModel'
import type { WebServiceChangeDetails } from './changeTypes'
import { ChangeSummary } from './ChangeSummary'
import { RollbackAction } from './ReleaseActions'
import type { WebService } from './types'
import { useChangeActors } from './useChangeActors'
import { rolloutNow, useSameRelease } from './useSameRelease'
import './webServices.css'

/** One change with what only its page shows: its values, its identifiers and the log of its build. */
export function ChangePage({
  service,
  changeId,
  pods,
  onRefresh,
  onChanged,
}: {
  service: WebService
  changeId: string
  pods: ObservedPods | null
  /** Reads the service again. */
  onRefresh: () => Promise<unknown>
  onChanged: () => Promise<unknown>
}) {
  const { api, navigation } = useAppServices()
  const { credential } = useApiScope(api)
  const realtime = (['web-services', 'operations', 'source-builds'] as const).map((topic) => ({
    topic,
    tenantId: api.tenantId,
    resourceId: service.id,
  }))
  const read = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['web-services', 'change', service.id, changeId],
    resourceGroupId: service.resourceGroupId,
    realtime,
    interval: 20000,
    load: (signal) =>
      fetchWebServiceChange(api.baseUrl, service.id, changeId, credential(), api.tenantId, signal),
  })
  const details = read.isCurrent ? read.resource : null
  useVisibleRefresh(Boolean(details && isPending(details.change)), read.refresh, 2500, realtime)
  const release = details?.change.release
  useSameRelease(
    service,
    release?.isCurrent ? release.revision : undefined,
    read.refresh,
    onRefresh,
  )
  const actorOf = useChangeActors(details ? [details.change] : [])
  const back = (
    <a href={navigation.href('web-services', service.id, 'deployments')}>All deployments</a>
  )
  if (!details)
    return (
      <>
        {back}
        <EmptyState
          title={
            read.errorStatus === 404
              ? 'This deployment was not found.'
              : read.failure
                ? 'Unable to open this deployment.'
                : 'Loading deployment…'
          }
          error={Boolean(read.failure) && read.errorStatus !== 404}
        >
          {read.errorStatus === 404 ? (
            <p>It may belong to another service, or your access may not include builds here.</p>
          ) : (
            read.failure && (
              <>
                <p>{read.failure}</p>
                <Button onClick={() => void read.refresh()}>Try again</Button>
              </>
            )
          )}
        </EmptyState>
      </>
    )
  const { change, buildsIncluded } = details
  const now = rolloutNow(service, pods)
  const refusal = change.release && rollbackRefusals[change.release.rollback]
  return (
    <>
      {back}
      {read.failure && (
        <Notice tone="error">
          {read.failure} The last known state is shown.{' '}
          <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      <article className="panel" data-testid={`change-${change.id}`}>
        <ChangeSummary
          service={service}
          change={change}
          buildsIncluded={buildsIncluded}
          now={now}
          known={[change]}
          actor={actorOf(change.actor)}
          actions={<RollbackAction service={service} change={change} onAccepted={onChanged} />}
        />
        {refusal && !change.release?.isCurrent && (
          <p className="field__hint">No rollback: {refusal}</p>
        )}
        <Facts details={details} now={now} />
      </article>
      {change.build && <SourceBuildLogViewer jobId={change.build.id} webServiceId={service.id} />}
    </>
  )
}

function Facts({ details, now }: { details: WebServiceChangeDetails; now: RolloutNow }) {
  const { change } = details
  const { build, commit, release } = change
  const image = release?.image
  const externalBuild = webAddress(details.externalBuildUrl)
  const facts: [label: string, value: ReactNode][] = [
    ['Branch', build?.branch],
    ['Commit', commit && <code>{commit.sha}</code>],
    ['Image', image && <code>{`${image.server}/${image.name}:${image.tag}`}</code>],
    ['Digest', image?.digest && <code>{image.digest}</code>],
    ['Set by', details.externalSource],
    [
      'External build',
      externalBuild && (
        <a href={externalBuild} target="_blank" rel="noopener noreferrer">
          Open the build
        </a>
      ),
    ],
    ['Variables', details.variableCount],
    ['Ports', details.portCount],
    ...(release?.changes ?? []).map((item): [string, ReactNode] => [
      fieldLabel(item.field),
      fromTo(item) ?? 'changed',
    ]),
  ]
  const identifiers: [label: string, value: ReactNode][] = [
    ['Build', build?.id],
    ['Release', release?.id],
    ['Failure code', change.failure?.code],
    ['Generation', details.deploymentGeneration],
    ['Trace', details.traceId],
    ['Correlation', details.correlationId],
  ]
  return (
    <>
      <FactList facts={facts} />
      <details>
        <summary>Deployment details</summary>
        <FactList
          facts={identifiers.map(([label, value]) => [label, value && <code>{value}</code>])}
        />
        <PodNames observed={ownInstances(change, now)} />
      </details>
    </>
  )
}

/** What Kubernetes calls the instances of this release, with the numbers that every page uses. */
function PodNames({ observed }: { observed: RolloutNow['observed'] }) {
  const pods = inInstanceOrder(observed?.pods ?? [])
  if (!pods.some(({ currentGeneration }) => currentGeneration)) return null
  return (
    <dl className="web-service-facts">
      {pods.map(
        ({ name, currentGeneration }, index) =>
          currentGeneration && (
            <CopyFact key={name} name={`Pod of instance ${index + 1}`} value={name} />
          ),
      )}
    </dl>
  )
}

/** Leaves out what the change does not have; zero is a value. */
function FactList({ facts }: { facts: readonly (readonly [label: string, value: ReactNode])[] }) {
  return (
    <dl className="web-service-facts">
      {facts
        .filter(([, value]) => value !== null && value !== undefined && value !== '')
        .map(([label, value], index) => (
          <div key={`${label}:${index}`}>
            <dt>{label}</dt>
            <dd>{value}</dd>
          </div>
        ))}
    </dl>
  )
}
