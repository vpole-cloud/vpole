// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { createId } from '../../shell/resourceIds'
import { inAnyGroup } from '../../shell/permissions'
import { Button, Field, Notice } from '../../ui/components'
import { hiddenDestination } from './choice'
import { telemetryType } from './pages'
import { telemetryPermissions } from './permissions'
import './telemetry.css'
import { signalNames } from './texts'
import type { TelemetryReference, TelemetrySignal, TelemetrySignals } from './types'
import type { UsableDestinations } from './useChoices'

/** The choice of one destination of those that the reader may use. */
export function DestinationField({
  value,
  saved,
  destinations: { read, items, others },
  groupName,
  error,
  onChange,
}: {
  value: string
  /** The destination of the saved choice, which the reader may not be allowed to choose again. */
  saved: TelemetryReference | null
  destinations: UsableDestinations
  groupName: (id: string) => string | undefined
  error?: string
  onChange: (id: string) => void
}) {
  const { navigation, tenant } = useAppServices()
  if (!read.resource)
    return read.error ? (
      <Notice tone="error">
        {read.error} <Button onClick={() => void read.refresh()}>Try again</Button>
      </Notice>
    ) : (
      <p role="status">Loading destinations…</p>
    )
  const unusable = saved?.visible && !items.some(({ id }) => id === saved.id) ? saved : null
  return (
    <>
      <Field
        label="Destination"
        required
        hint={
          others
            ? `${others} more ${others === 1 ? 'is in a group' : 'are in groups'} where you cannot use ${others === 1 ? 'it' : 'them'}.`
            : undefined
        }
      >
        <select
          className="field__control"
          value={value}
          aria-invalid={Boolean(error)}
          onChange={(event) => onChange(event.target.value)}
        >
          <option value="" disabled>
            {saved && !saved.visible
              ? hiddenDestination[0].toUpperCase() + hiddenDestination.slice(1)
              : 'Select a destination'}
          </option>
          {unusable && (
            <option value={unusable.id} disabled>
              {unusable.name}
            </option>
          )}
          {items.map(({ id, name, resourceGroupId }) => (
            <option key={id} value={id}>
              {[name, groupName(resourceGroupId)].filter(Boolean).join(', ')}
            </option>
          ))}
        </select>
        {error && <span className="field-error">{error}</span>}
      </Field>
      {!items.length && (
        <p className="field__hint">
          There is no destination that you can use.{' '}
          {tenant.can(telemetryPermissions.write, inAnyGroup) && (
            <a
              href={navigation.resourceHref({
                resourceTypeId: telemetryType,
                resourceId: createId,
              })}
            >
              New destination
            </a>
          )}
        </p>
      )}
    </>
  )
}

/** Which signals to send, each with where it comes from. */
export function SignalFields({
  value,
  canSend,
  sources,
  metricsHint,
  error,
  onChange,
}: {
  value: TelemetrySignals
  canSend: TelemetrySignals
  sources: Record<TelemetrySignal, string>
  /** Follows the source of the metrics. */
  metricsHint?: ReactNode
  error?: string
  onChange: (signals: TelemetrySignals) => void
}) {
  const id = useId()
  return (
    <fieldset className={`telemetry-choice${error ? ' has-error' : ''}`}>
      <legend>What to send</legend>
      {(Object.keys(signalNames) as TelemetrySignal[]).map((signal) => (
        <label key={signal}>
          <input
            type="checkbox"
            checked={value[signal]}
            disabled={!canSend[signal]}
            aria-labelledby={`${id}-${signal}`}
            aria-describedby={`${id}-${signal}-source`}
            onChange={(event) => onChange({ ...value, [signal]: event.target.checked })}
          />
          <span>
            <strong id={`${id}-${signal}`}>{signalNames[signal]}</strong>
            <span className="field__hint" id={`${id}-${signal}-source`}>
              {sources[signal]}
              {signal === 'metrics' && metricsHint}
            </span>
          </span>
        </label>
      ))}
      {error && (
        <span className="field-error" role="alert">
          {error}
        </span>
      )}
    </fieldset>
  )
}
