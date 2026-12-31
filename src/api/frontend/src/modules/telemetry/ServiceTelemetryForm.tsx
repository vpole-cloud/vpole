// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { versionOf } from './api'
import { both, chosen, deliveryOf, listOf, nameOf, signalsText, type Choice } from './choice'
import { DestinationField, SignalFields } from './ChoiceFields'
import { ChoiceForm, KeptForm, NoForm, type FormHome } from './ChoiceForm'
import { kindOf } from './kinds'
import { telemetryPermissions } from './permissions'
import type { TelemetryServiceOnPage } from './ServiceTelemetry'
import type { ResourceTelemetry, TelemetryGroupDefault } from './types'
import { useChoiceDraft } from './useChoiceDraft'
import { useGroupDefault, useServiceTelemetry, useUsableDestinations } from './useChoices'
import { useTelemetryClient } from './useDestinations'
import { useGroupNames } from './useGroupNames'
import { useTelemetryWrites } from './useTelemetryWrites'

interface Props {
  service: TelemetryServiceOnPage
  /** Whether the reader looks at the form. It stays mounted only while it holds a draft or saves. */
  shown: boolean
  /** Follows the source of the metrics, such as a link to the settings of their port. */
  metricsHint?: ReactNode
  onDirtyChange: (dirty: boolean) => void
}

/** Where one service sends its telemetry: to the default of its group, to its own destination or nowhere. */
export const ServiceTelemetryForm = (props: Props) => (
  <KeptForm shown={props.shown} onDirtyChange={props.onDirtyChange}>
    {(report) =>
      props.service.deleting ? (
        <NoForm home={homeOf(props.service)} title="This service is being deleted." />
      ) : (
        <LoadedForm {...props} onDirtyChange={report} />
      )
    }
  </KeptForm>
)

const homeOf = ({ resourceType, resourceId }: TelemetryServiceOnPage): FormHome => ({
  label: 'Overview',
  page: { resourceTypeId: resourceType, resourceId },
})

function LoadedForm(props: Props) {
  const { service } = props
  const home = homeOf(service)
  const { tenant } = useAppServices()
  const telemetry = useServiceTelemetry(service, service.resourceGroupId)
  const groupDefault = useGroupDefault(service.resourceGroupId)
  const inGroup = { resourceGroupId: service.resourceGroupId }
  if (!tenant.can(telemetryPermissions.writeChoice, inGroup))
    return (
      <NoForm
        home={home}
        title={
          tenant.accessUnknown
            ? 'Checking your access…'
            : 'Your access does not allow changing this.'
        }
      />
    )
  if (telemetry.resource?.binding?.gitOps)
    return <NoForm home={home} title="Edit this configuration in Git." />
  if (!telemetry.resource || !groupDefault.resource) {
    const failure = telemetry.error || groupDefault.error
    return (
      <NoForm
        home={home}
        title={failure ? 'The telemetry choice could not be loaded' : 'Loading telemetry…'}
        failure={failure}
        onRetry={() => void Promise.all([telemetry.refresh(), groupDefault.refresh()])}
      />
    )
  }
  return (
    <Form {...props} telemetry={telemetry.resource} groupDefault={groupDefault.resource.current} />
  )
}

function savedChoice({ binding, canSend }: ResourceTelemetry): Choice {
  if (!binding) return { target: 'group', destinationId: '', signals: canSend }
  const { delivery } = binding
  return delivery.kind === 'OptedOut'
    ? { target: 'nowhere', destinationId: '', signals: canSend }
    : {
        target: 'destination',
        destinationId: delivery.destination.id ?? '',
        // A choice made in Git or through the API can name a signal that this type never sends.
        signals: both(delivery.signals, canSend),
      }
}

function Form({
  service,
  shown,
  metricsHint,
  onDirtyChange,
  telemetry,
  groupDefault,
}: Props & { telemetry: ResourceTelemetry; groupDefault: TelemetryGroupDefault | null }) {
  const { client } = useTelemetryClient()
  const { binding, canSend, effective } = telemetry
  const groupNames = useGroupNames()
  const group = groupNames(service.resourceGroupId)
  const destinations = useUsableDestinations()
  const writes = useTelemetryWrites(service.resourceGroupId)
  const saved = savedChoice(telemetry)
  const version = versionOf(binding, service.resourceId)
  const draft = useChoiceDraft({
    name: `Telemetry of ${service.name}`,
    version,
    saved,
    // Without any destination there is one reason to open this form.
    start: effective.kind === 'NotConfigured' ? { ...saved, target: 'destination' } : saved,
    writes,
    onDirtyChange,
  })
  const { target, destinationId, signals } = draft.value
  const kind = kindOf(service.resourceType)
  const own = binding?.delivery.kind === 'Destination' ? binding.delivery.destination : null

  const before = effective.kind === 'Delivered' ? nameOf(effective.destination) : null
  const after =
    target === 'group'
      ? groupDefault && nameOf(groupDefault.destination)
      : target === 'destination'
        ? (destinations.items.find(({ id }) => id === destinationId)?.name ??
          (own && own.id === (destinationId || null) ? nameOf(own) : undefined))
        : null
  const sent = target === 'group' ? groupDefault?.signals : signals
  // Two hidden destinations have the same words, but the data can go to another place.
  const unknownChange = target === 'group' && own?.visible === false && after === before

  return (
    <ChoiceForm
      label="Telemetry"
      home={homeOf(service)}
      shown={shown}
      draft={draft}
      destinations={destinations}
      writes={writes}
      summaryTitle="What will change"
      saveLabel="Save"
      onSave={(accept) => {
        if (target === 'group')
          writes.run((signal) => client.followGroup(service, version, signal), {
            message: groupDefault
              ? `${service.name} follows the default of ${group ?? 'its group'} now.`
              : `${service.name} follows ${group ?? 'its group'} now, which has no default.`,
            accepted: accept,
          })
        else
          writes.run(
            (signal) =>
              client.choose(
                service,
                version,
                target === 'destination' ? deliveryOf(draft.value) : null,
                signal,
              ),
            {
              message:
                target === 'destination'
                  ? `${service.name} sends its telemetry to ${after} now.`
                  : `${service.name} sends no telemetry now.`,
              accepted: accept,
            },
          )
      }}
      summary={
        <>
          <div>
            <dt>Destination</dt>
            <dd>
              {after === undefined
                ? 'Not selected yet'
                : !draft.changed
                  ? `${sentence(after ?? 'None')}, as before`
                  : after === null
                    ? before
                      ? `None instead of ${before}`
                      : 'None, nothing was sent before'
                    : before === null
                      ? `${sentence(after)}, nothing was sent before`
                      : unknownChange
                        ? `${sentence(after)}, the default of ${group ?? 'its group'}`
                        : before === after
                          ? `${sentence(after)}, as before`
                          : `${sentence(after)} instead of ${before}`}
            </dd>
          </div>
          {after && sent && (
            <div>
              <dt>Signals</dt>
              <dd>{signalsText(sent, canSend)}</dd>
            </div>
          )}
          <div>
            <dt>Restart</dt>
            <dd>None</dd>
          </div>
        </>
      }
    >
      {(problems) => (
        <>
          <section className="panel" aria-label="Where to send telemetry">
            <h2 className="panel__title">Where to send telemetry</h2>
            <ChoiceCards
              label="Where to send telemetry"
              value={target}
              onChange={(value) => draft.change({ target: value })}
              choices={[
                {
                  value: 'group',
                  title: 'Default of the group',
                  description: `${
                    groupDefault
                      ? `${sentence(nameOf(groupDefault.destination))}: ${listOf(chosen(both(groupDefault.signals, canSend))) || `nothing that ${kind.name} sends`}.`
                      : `${group ?? 'The group'} has no default now, so nothing is sent.`
                  } Follows later changes of the group.`,
                },
                {
                  value: 'destination',
                  title: 'Own destination',
                  description: 'Only for this service.',
                },
                {
                  value: 'nowhere',
                  title: 'Nowhere',
                  description: 'This service sends nothing, whatever the group uses.',
                },
              ]}
            />
          </section>
          {target === 'destination' && (
            <section className="panel" aria-label="Own destination">
              <h2 className="panel__title">Own destination</h2>
              <DestinationField
                value={destinationId}
                saved={own}
                destinations={destinations}
                groupName={groupNames}
                error={problems.destination}
                onChange={(id) => draft.change({ destinationId: id })}
              />
              <SignalFields
                value={signals}
                canSend={canSend}
                sources={kind.sources}
                metricsHint={metricsHint}
                error={problems.signals}
                onChange={(next) => draft.change({ signals: next })}
              />
            </section>
          )}
        </>
      )}
    </ChoiceForm>
  )
}

/** A name keeps its letters; only the words for a hidden destination get a capital. */
const sentence = (text: string) => text.replace(/^a destination in/, 'A destination in')
