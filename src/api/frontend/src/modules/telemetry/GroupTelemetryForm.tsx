// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice } from '../../ui/components'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { versionOf } from './api'
import {
  deliveryOf,
  effectOnServices,
  everySignal,
  nameOf,
  type Choice,
  type Default,
} from './choice'
import { DestinationField, SignalFields } from './ChoiceFields'
import { ChoiceForm, KeptForm, NoForm, type FormHome } from './ChoiceForm'
import { groupSources } from './kinds'
import { requestedDestination } from './pages'
import { telemetryPermissions } from './permissions'
import type { TelemetryGroupDefault } from './types'
import { useChoiceDraft } from './useChoiceDraft'
import { useGroupDefault, useGroupServices, useUsableDestinations } from './useChoices'
import { useTelemetryClient } from './useDestinations'
import { useGroupNames } from './useGroupNames'
import { useTelemetryWrites } from './useTelemetryWrites'

interface Props {
  group: { id: string; name: string }
  /** Whether the reader looks at the form. It stays mounted only while it holds a draft or saves. */
  shown: boolean
  onDirtyChange: (dirty: boolean) => void
}

/** Where the services of a group send their telemetry when they have no choice of their own. */
export const GroupTelemetryForm = (props: Props) => (
  <KeptForm shown={props.shown} onDirtyChange={props.onDirtyChange}>
    {(report) => <LoadedForm {...props} onDirtyChange={report} />}
  </KeptForm>
)

const homeOf = (resourceId: string): FormHome => ({
  label: 'Configuration',
  page: { resourceTypeId: 'pole/resource-group', resourceId, section: 'configuration' },
})

function LoadedForm(props: Props) {
  const { group } = props
  const home = homeOf(group.id)
  const { tenant } = useAppServices()
  const { resource, error, refresh } = useGroupDefault(group.id)
  if (!tenant.can(telemetryPermissions.writeChoice, { resourceGroupId: group.id }))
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
  return resource ? (
    <Form {...props} current={resource.current} />
  ) : (
    <NoForm
      home={home}
      title={error ? 'The default could not be loaded' : 'Loading telemetry…'}
      failure={error}
      onRetry={() => void refresh()}
    />
  )
}

function Form({
  group,
  shown,
  onDirtyChange,
  current,
}: Props & { current: TelemetryGroupDefault | null }) {
  const { navigation } = useAppServices()
  const { client } = useTelemetryClient()
  const groupNames = useGroupNames()
  const destinations = useUsableDestinations()
  const services = useGroupServices(group.id)
  const writes = useTelemetryWrites(group.id)
  const saved: Choice = current
    ? {
        target: 'destination',
        destinationId: current.destination.id ?? '',
        signals: current.signals,
      }
    : { target: 'nowhere', destinationId: '', signals: everySignal }
  const version = versionOf(current, group.id)
  /** The destination that a link asks for. It is read once, so a changed address does not change a form in use. */
  const [asked, setAsked] = useState(() =>
    new URLSearchParams(navigation.search).get(requestedDestination),
  )
  // One that the reader may not use is left out without a word about it.
  const requested = destinations.items.find(({ id }) => id === asked)
  const draft = useChoiceDraft({
    name: `Default telemetry of ${group.name}`,
    version,
    saved,
    // Without a default there is one reason to open this form.
    start: {
      ...saved,
      target: 'destination',
      destinationId: requested?.id ?? saved.destinationId,
    },
    writes,
    onDirtyChange,
  })
  const { target, destinationId, signals } = draft.value
  const selected = destinations.items.find(({ id }) => id === destinationId)
  const before: Default | null = current && {
    id: current.destination.id,
    destination: nameOf(current.destination),
    signals: current.signals,
  }
  const after: Default | null | undefined =
    target === 'nowhere'
      ? null
      : selected
        ? { id: selected.id, destination: selected.name, signals }
        : undefined
  return (
    <ChoiceForm
      label="Default telemetry of the group"
      home={homeOf(group.id)}
      shown={shown}
      draft={{
        ...draft,
        resolve: (keep) => {
          if (keep === 'server') setAsked(null)
          draft.resolve(keep)
        },
      }}
      destinations={destinations}
      writes={writes}
      summaryTitle="Who it affects"
      saveLabel="Save default"
      onSave={(accept) => {
        if (target === 'nowhere')
          writes.run((signal) => client.removeGroupDefault(group.id, version, signal), {
            message: `${group.name} has no default for telemetry now.`,
            accepted: accept,
          })
        else
          writes.run(
            (signal) => client.setGroupDefault(group.id, version, deliveryOf(draft.value), signal),
            {
              message: `Services of ${group.name} send their telemetry to ${selected?.name} by default now.`,
              accepted: accept,
            },
          )
      }}
      summary={
        <>
          {before && requested && before.id !== requested.id && (
            <div>
              <dt>Default now</dt>
              <dd>{before.destination}</dd>
            </div>
          )}
          {services.resource ? (
            effectOnServices(services.resource, before, after).map(({ title, names }) => (
              <div key={title}>
                <dt>{title}</dt>
                {names && <dd>{names}</dd>}
              </div>
            ))
          ) : services.error ? (
            <Notice tone="error">
              {services.error} <Button onClick={() => void services.refresh()}>Try again</Button>
            </Notice>
          ) : (
            <p role="status">Loading the services of the group…</p>
          )}
          <div>
            <dt>New services</dt>
            <dd>{target === 'nowhere' ? 'Send nothing at first' : 'Also use this default'}</dd>
          </div>
          <div>
            <dt>Restart</dt>
            <dd>None</dd>
          </div>
        </>
      }
    >
      {(problems) => (
        <section className="panel" aria-label="Default telemetry of the group">
          <h2 className="panel__title">Default telemetry of the group</h2>
          <ChoiceCards
            label="Default telemetry of the group"
            value={target}
            onChange={(value) => draft.change({ target: value })}
            choices={[
              {
                value: 'destination',
                title: 'A destination',
                description: 'For every service without its own choice.',
              },
              {
                value: 'nowhere',
                title: 'Nowhere',
                description: 'Only services with their own destination send data.',
              },
            ]}
          />
          {target === 'destination' && (
            <>
              <DestinationField
                value={destinationId}
                saved={current?.destination ?? null}
                destinations={destinations}
                groupName={groupNames}
                error={problems.destination}
                onChange={(id) => draft.change({ destinationId: id })}
              />
              <SignalFields
                value={signals}
                canSend={everySignal}
                sources={groupSources}
                error={problems.signals}
                onChange={(next) => draft.change({ signals: next })}
              />
            </>
          )}
        </section>
      )}
    </ChoiceForm>
  )
}
