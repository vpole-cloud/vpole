// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { guideViewId } from '../../shell/articles'
import { Button, Notice, StatusBadge } from '../../ui/components'
import { telemetryArticle } from './article'
import { both, chosen, listOf } from './choice'
import { deliveryMeaning } from './DeliveryState'
import { kindOf } from './kinds'
import { telemetrySection } from './pages'
import { telemetryPermissions } from './permissions'
import { DestinationName, SentTo } from './SentTo'
import './telemetry.css'
import { clockTime } from './times'
import type { ResourceTelemetry, TelemetrySignal } from './types'
import { useServiceTelemetry } from './useChoices'
import { useGroupName } from './useGroupNames'

/** A service as its page knows it. */
export interface TelemetryServiceOnPage {
  resourceType: string
  resourceId: string
  resourceGroupId: string
  name: string
  /** Its telemetry ends with it, so there is nothing to show or choose. */
  deleting: boolean
}

const units: Record<TelemetrySignal, [one: string, many: string]> = {
  logs: ['log record', 'log records'],
  metrics: ['metric point', 'metric points'],
  traces: ['span', 'spans'],
}
const signalOrder = ['traces', 'logs', 'metrics'] as const
const number = new Intl.NumberFormat('en')
const list = new Intl.ListFormat('en-GB')

/** Where the telemetry of a service goes and whether it arrives, for the overview of the service. */
export function ServiceTelemetry({ service }: { service: TelemetryServiceOnPage }) {
  return service.deleting ? null : <Block service={service} />
}

function Block({ service }: { service: TelemetryServiceOnPage }) {
  const { navigation, tenant } = useAppServices()
  const { resourceType, resourceId } = service
  const read = useServiceTelemetry(service, service.resourceGroupId)
  const inGroup = { resourceGroupId: service.resourceGroupId }
  if (!tenant.can(telemetryPermissions.readChoice, inGroup)) return null
  const telemetry = read.resource
  const mayChange =
    tenant.can(telemetryPermissions.writeChoice, inGroup) && !telemetry?.binding?.gitOps
  return (
    <section className="panel telemetry-service" aria-label="Telemetry">
      <div className="panel__header">
        <h2 className="panel__title">Telemetry</h2>
        {telemetry && mayChange && (
          <a
            className="button"
            href={navigation.resourceHref({
              resourceTypeId: resourceType,
              resourceId,
              section: telemetrySection,
            })}
          >
            {telemetry.effective.kind === 'NotConfigured' ? 'Choose a destination' : 'Change'}
          </a>
        )}
      </div>
      {read.error && (
        <Notice tone="error">
          {read.error}
          {telemetry && ' The last known state is shown.'}{' '}
          <Button onClick={() => void read.refresh()}>Try again</Button>
        </Notice>
      )}
      {telemetry ? (
        <Effective service={service} telemetry={telemetry} />
      ) : (
        !read.error && <p role="status">Loading telemetry…</p>
      )}
    </section>
  )
}

function Effective({
  service,
  telemetry: { resourceType, canSend, binding, effective, droppedWithoutHeader },
}: {
  service: TelemetryServiceOnPage
  telemetry: ResourceTelemetry
}) {
  const { navigation } = useAppServices()
  const groupName = useGroupName(service.resourceGroupId)
  const group = (
    <a
      href={navigation.resourceHref({
        resourceTypeId: 'pole/resource-group',
        resourceId: service.resourceGroupId,
      })}
    >
      {groupName ?? 'its group'}
    </a>
  )
  const git = binding?.gitOps && (
    <p>
      Managed by{' '}
      <a
        href={navigation.resourceHref({
          resourceTypeId: 'pole/gitops-source',
          resourceId: binding.gitOps.sourceId,
        })}
      >
        {binding.gitOps.sourceUrl}
      </a>
      , change it in Git.
    </p>
  )
  if (effective.kind !== 'Delivered')
    return (
      <>
        {effective.kind === 'OptedOut' ? (
          <Quiet state="Turned off">This service does not follow the default of {group}.</Quiet>
        ) : (
          <Quiet state="Not sent">
            This service has no choice of its own, and {group} has no default.
          </Quiet>
        )}
        {git}
      </>
    )
  const { destination, signals, source, delivery } = effective
  const sent = both(signals, canSend)
  if (!chosen(sent).length)
    return (
      <>
        <Quiet state="Nothing to send">
          Only {listOf(chosen(signals))} are chosen for{' '}
          <DestinationName destination={destination} />, and {kindOf(resourceType).name} does not
          send {listOf(chosen(signals))}.
        </Quiet>
        {git}
      </>
    )
  return (
    <>
      <SentTo
        destination={destination}
        delivery={delivery}
        signals={sent}
        origin={source === 'ResourceGroup' && <>, the default of {group}</>}
      />
      {git}
      {droppedWithoutHeader && <DroppedData dropped={droppedWithoutHeader} chosen={sent} />}
      <p className="field__hint">{deliveryMeaning}</p>
    </>
  )
}

const Quiet = ({ state, children }: { state: string; children: ReactNode }) => (
  <div className="telemetry-state">
    <StatusBadge>{state}</StatusBadge>
    <p>{children}</p>
  </div>
)

/** Data of signals that nobody chose would not go anywhere, so its loss is not worth a message. */
function DroppedData({
  dropped,
  chosen: signals,
}: {
  dropped: NonNullable<ResourceTelemetry['droppedWithoutHeader']>
  chosen: Record<TelemetrySignal, boolean>
}) {
  const { navigation } = useAppServices()
  const now = useNow()
  const parts = signalOrder.flatMap((signal) => {
    const drop = signals[signal] && dropped[signal]
    return drop ? [{ signal, ...drop }] : []
  })
  if (!parts.length) return null
  const since = parts
    .map(({ sinceUtc }) => sinceUtc)
    .sort((a, b) => Date.parse(a) - Date.parse(b))[0]
  return (
    <Notice tone="error" announce={false}>
      <strong>vPole drops data of this application.</strong> About{' '}
      {list.format(
        parts.map(
          ({ signal, count }) => `${number.format(count)} ${units[signal][count === 1 ? 0 : 1]}`,
        ),
      )}{' '}
      since {clockTime(since, now)} came without the header <code>x-vpole-deployment</code>. If the
      application sets its own OTLP headers, add this one from{' '}
      <code>OTEL_EXPORTER_OTLP_HEADERS</code>. If the service has its own{' '}
      <code>OTEL_EXPORTER_OTLP_ENDPOINT</code> with the address of the collector of vPole, vPole
      does not set that variable. Remove your variable, and vPole sets both. Or keep it and give the
      header the value of <code>vpole.resource_deployment.id</code> in{' '}
      <code>OTEL_RESOURCE_ATTRIBUTES</code>.{' '}
      <a href={`${navigation.href(guideViewId, telemetryArticle.id)}#the-header-of-vpole`}>
        Read more
      </a>
    </Notice>
  )
}
