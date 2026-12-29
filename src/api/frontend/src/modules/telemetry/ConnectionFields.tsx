// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useRef } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, Field, FieldAction, Notice } from '../../ui/components'
import { maximumHeaders, newHeader, noSecretKey, protocolNames, type HeaderRow } from './connection'
import './telemetry.css'
import type { OtlpProtocol, TelemetrySecretKey } from './types'
import type { SecretChoices } from './useSecretChoices'

export function EndpointField({
  value,
  onChange,
  error,
  note,
}: {
  value: string
  onChange: (value: string) => void
  error?: string
  note?: string
}) {
  return (
    <Field
      label="OTLP endpoint"
      note={note}
      hint="The address that accepts OpenTelemetry data. A gRPC address has no path."
    >
      <input
        className="field__control"
        // Not `type="url"`: its message would not say what is wrong with the address.
        inputMode="url"
        required
        autoComplete="off"
        spellCheck={false}
        maxLength={2048}
        aria-invalid={Boolean(error)}
        value={value}
        onChange={(event) => onChange(event.target.value)}
      />
      {error && <span className="field-error">{error}</span>}
    </Field>
  )
}

export function ProtocolChoice({
  value,
  onChange,
}: {
  value: OtlpProtocol
  onChange: (value: OtlpProtocol) => void
}) {
  const id = useId()
  return (
    <div role="radiogroup" aria-labelledby={id}>
      <span className="field__label" id={id}>
        Protocol
      </span>
      <div className="telemetry-protocols">
        {(Object.keys(protocolNames) as OtlpProtocol[]).map((protocol) => (
          <label
            key={protocol}
            className={`choice-card${protocol === value ? ' is-selected' : ''}`}
          >
            <input
              type="radio"
              name={id}
              checked={protocol === value}
              onChange={() => onChange(protocol)}
            />
            {protocolNames[protocol]}
          </label>
        ))}
      </div>
    </div>
  )
}

export function PlainAddressNotice() {
  return (
    <Notice tone="warning">
      <strong>The data is not encrypted.</strong> Anyone on the way can read it. Use https if the
      destination supports it.
    </Notice>
  )
}
export const plainAddressHeaders =
  'Headers need an https address, so that secret values never travel in clear text.'

/** The choice of one key of a secret; a part of a row or a pair of fields. */
function SecretKeyFields({
  value,
  onChange,
  secrets,
}: {
  value: TelemetrySecretKey
  onChange: (value: TelemetrySecretKey) => void
  secrets: SecretChoices
}) {
  const selected = secrets.choices.find((item) => item.id === value.secretId)
  const keys = selected?.keyNames ?? []
  return (
    <>
      <Field label="Secret" required>
        <select
          className="field__control"
          value={value.secretId}
          onChange={(event) => {
            const secretId = event.target.value
            const names = secrets.choices.find((item) => item.id === secretId)?.keyNames ?? []
            onChange({ secretId, key: names.length === 1 ? names[0] : '' })
          }}
        >
          <option value="">
            {secrets.loading
              ? 'Loading…'
              : secrets.choices.length || secrets.read.failure
                ? 'Select a secret'
                : 'No secret here yet'}
          </option>
          {value.secretId && !selected && (
            <option value={value.secretId}>
              {secrets.nameOf(value.secretId) ?? 'A secret that you cannot see'}
            </option>
          )}
          {secrets.choices.map((item) => (
            <option key={item.id} value={item.id}>
              {item.name}
            </option>
          ))}
        </select>
      </Field>
      <Field label="Key" required>
        <select
          className="field__control"
          disabled={!value.secretId}
          value={value.key}
          onChange={(event) => onChange({ ...value, key: event.target.value })}
        >
          <option value="">{value.secretId ? 'Select a key' : 'Select a secret first'}</option>
          {value.key && !keys.includes(value.key) && <option>{value.key}</option>}
          {keys.map((key) => (
            <option key={key}>{key}</option>
          ))}
        </select>
      </Field>
    </>
  )
}

/** Says at the fields that choose a secret why there is nothing to choose. */
export function SecretChoicesNotice({ secrets }: { secrets: SecretChoices }) {
  return (
    secrets.read.failure && (
      <Notice tone="error">
        The secrets could not be loaded.{' '}
        <Button onClick={() => void secrets.read.refresh()}>Try again</Button>
      </Notice>
    )
  )
}

export function HeaderFields({
  rows,
  onChange,
  secrets,
  error,
  created,
  onCreatedShown,
  onNewSecret,
}: {
  rows: HeaderRow[]
  onChange: (rows: HeaderRow[]) => void
  secrets: SecretChoices
  error?: string
  /** The row that just got a new secret; it takes the focus back from the dialog. */
  created: { index: number } | null
  /** Called when it has the focus, which must not come back when these fields are shown again. */
  onCreatedShown: () => void
  /** Missing while the name of the group is not known. */
  onNewSecret?: () => void
}) {
  const list = useRef<HTMLDivElement>(null)
  const errorId = useId()
  useEffect(() => {
    if (!created) return
    list.current?.children[created.index]?.querySelector<HTMLElement>('select')?.focus()
    onCreatedShown()
  }, [created, onCreatedShown])
  const change = (index: number, value: Partial<HeaderRow>) =>
    onChange(rows.map((row, i) => (i === index ? { ...row, ...value } : row)))
  return (
    <div
      className={`telemetry-headers${error ? ' has-error' : ''}`}
      role="group"
      aria-label="Headers"
      aria-describedby={error ? errorId : undefined}
    >
      <SecretChoicesNotice secrets={secrets} />
      <div ref={list} hidden={!rows.length}>
        {rows.map((row, index) => (
          <div
            className="telemetry-header"
            role="group"
            aria-label={`Header ${index + 1}`}
            key={index}
          >
            <Field label="Header" required>
              <input
                className="field__control"
                autoComplete="off"
                spellCheck={false}
                maxLength={128}
                value={row.name}
                onChange={(event) => change(index, { name: event.target.value })}
              />
            </Field>
            <SecretKeyFields
              value={row}
              onChange={(value) => change(index, value)}
              secrets={secrets}
            />
            <FieldAction>
              <Button
                aria-label={`Remove header ${row.name || index + 1}`}
                onClick={() => onChange(rows.filter((_, i) => i !== index))}
              >
                Remove
              </Button>
            </FieldAction>
          </div>
        ))}
      </div>
      {error && (
        <span className="field-error" id={errorId} role="alert">
          {error}
        </span>
      )}
      <div className="row-actions">
        <Button
          disabled={rows.length >= maximumHeaders}
          onClick={() => onChange([...rows, newHeader(rows)])}
        >
          Add header
        </Button>
        {onNewSecret && (
          <Button disabled={rows.length >= maximumHeaders} onClick={onNewSecret}>
            New secret
          </Button>
        )}
      </div>
    </div>
  )
}

export const systemAuthority = 'Trusted by the system'

export function AuthorityFields({
  value,
  onChange,
  secrets,
  mayUseSecrets,
  error,
}: {
  value: TelemetrySecretKey | null
  onChange: (value: TelemetrySecretKey | null) => void
  secrets: SecretChoices
  mayUseSecrets: boolean
  error?: string
}) {
  return (
    <div className={`telemetry-headers${error ? ' has-error' : ''}`}>
      <ChoiceCards
        label="Certificates"
        value={value ? 'own' : 'system'}
        onChange={(choice) => onChange(choice === 'own' ? noSecretKey : null)}
        choices={[
          { value: 'system', title: systemAuthority, description: 'For public providers.' },
          ...(mayUseSecrets
            ? [
                {
                  value: 'own' as const,
                  title: 'Own certificate authority',
                  description: 'A certificate from a secret, for a server of your company.',
                },
              ]
            : []),
        ]}
      />
      {value && (
        <>
          <SecretChoicesNotice secrets={secrets} />
          <div className="field-pair">
            <SecretKeyFields value={value} onChange={onChange} secrets={secrets} />
          </div>
        </>
      )}
      {error && (
        <span className="field-error" role="alert">
          {error}
        </span>
      )}
    </div>
  )
}

/** Instead of the header fields, for a reader who may not use the secrets of the group. */
export function SecretsNotAllowed() {
  const { tenant } = useAppServices()
  return (
    <p className="field__hint">
      {tenant.accessUnknown
        ? 'Checking your access…'
        : 'Headers take their values from secrets, and your access does not allow using the secrets of this group.'}
    </p>
  )
}
