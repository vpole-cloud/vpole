// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useRef, useState } from 'react'
import { useSettingsDraft } from '../../hooks/useSettingsDraft'
import { ConfirmationDialog, Notice } from '../../ui/components'
import {
  ConflictQuestion,
  EditedSetting,
  ReadOnlySetting,
  SaveBar,
  SettingsSection,
} from '../../ui/Settings'
import { useResourceGroupChoices } from '../../hooks/useResourceGroupChoices'
import { useAppServices } from '../../shell/AppContext'
import {
  AuthorityFields,
  EndpointField,
  HeaderFields,
  PlainAddressNotice,
  plainAddressHeaders,
  ProtocolChoice,
  SecretsNotAllowed,
  systemAuthority,
} from './ConnectionFields'
import {
  connectionOf,
  effective,
  isPlain,
  problemsOf,
  protocolNames,
  settingsOf,
  withSecret,
  type Connection,
} from './connection'
import { NewSecretDialog } from './NewSecretDialog'
import { focusProblem } from './focusProblem'
import { isOutdated, refusedConnection } from './refusals'
import { SecretName } from './SecretName'
import type { OtlpProtocol, TelemetryDestination } from './types'
import { useTelemetryClient } from './useDestinations'
import type { SecretChoices } from './useSecretChoices'
import { useTelemetryWrites } from './useTelemetryWrites'

const labels: Record<keyof Connection, string> = {
  endpoint: 'Endpoint',
  protocol: 'Protocol',
  headers: 'Headers',
  authority: 'Certificates',
}
type SettingName = keyof Connection
const names = Object.keys(labels) as SettingName[]

/** A draft holds texts, so the parts that are not texts are kept as JSON. */
const textsFor = ({ endpoint, protocol, headers, authority }: Connection) => ({
  endpoint,
  protocol,
  headers: JSON.stringify(headers),
  authority: JSON.stringify(authority),
})

export function DestinationConfiguration({
  destination,
  shown,
  secrets,
  mayWrite,
  mayUseSecrets,
  canConfigure,
  onDirtyChange,
}: {
  destination: TelemetryDestination
  /** Whether the reader is at this section; its draft stays while they look at another one. */
  shown: boolean
  secrets: SecretChoices
  /** Whether the access of the reader allows changing destinations of the group. */
  mayWrite: boolean
  /** Whether it also allows using the secrets of the group. */
  mayUseSecrets: boolean
  canConfigure: boolean
  onDirtyChange: (dirty: boolean) => void
}) {
  const { api } = useAppServices()
  const { client } = useTelemetryClient()
  const writes = useTelemetryWrites(destination.resourceGroupId)
  const groups = useResourceGroupChoices({
    apiBaseUrl: api.baseUrl,
    token: api.token,
    tenantId: api.tenantId,
    enabled: canConfigure && Boolean(api.tenantId),
  })
  const group = groups.items.find((item) => item.id === destination.resourceGroupId)
  const formId = useId()
  const form = useRef<HTMLFormElement>(null)
  const before = connectionOf(destination.settings)
  const draft = useSettingsDraft<SettingName>({
    resource: destination,
    saved: textsFor(before),
    editable: canConfigure,
    onDirtyChange,
  })
  const { conflicts, accepted, dirty } = draft
  const connection: Connection = {
    endpoint: draft.valueOf('endpoint'),
    protocol: draft.valueOf('protocol') as OtlpProtocol,
    // Without the fields for secrets nobody could complete or remove what was entered in them.
    headers: mayUseSecrets ? JSON.parse(draft.valueOf('headers')) : [],
    authority: mayUseSecrets ? JSON.parse(draft.valueOf('authority')) : null,
  }
  const [checked, setChecked] = useState(false)
  const [discarding, setDiscarding] = useState(false)
  const [creatingSecret, setCreatingSecret] = useState(false)
  const [created, setCreated] = useState<{ index: number } | null>(null)
  // The Back button changes the section behind an open dialog. A modal dialog that is hidden with its
  // section still blocks the page, and it would keep the typed value of a secret.
  if (!shown && (discarding || creatingSecret)) {
    setDiscarding(false)
    setCreatingSecret(false)
  }

  const change = (name: SettingName, value: Connection[SettingName]) => {
    // A refusal is about the values that were sent.
    writes.clearError()
    draft.change(name, typeof value === 'string' ? value : JSON.stringify(value))
  }
  const problems = problemsOf(connection)
  const refused = refusedConnection(writes.error, connection)
  const errorOf = (name: SettingName) => (checked && problems[name]) || refused[name] || undefined
  const plain = isPlain(connection.endpoint)
  // What changes on the server: a plain address also drops the headers and the certificate authority.
  const after = textsFor(effective(connection))
  const saved = textsFor(before)
  const changes = names.filter((name) => after[name] !== saved[name]).map((name) => labels[name])

  const textOf = (name: SettingName, { endpoint, protocol, headers, authority }: Connection) => {
    const secret = (id: string) => secrets.nameOf(id) ?? 'a secret'
    switch (name) {
      case 'endpoint':
        return endpoint
      case 'protocol':
        return protocolNames[protocol]
      case 'headers':
        return (
          headers
            .map((row) => `${row.name} from ${secret(row.secretId)}, key ${row.key}`)
            .join('; ') || 'no headers'
        )
      case 'authority':
        return authority
          ? `an authority from ${secret(authority.secretId)}, key ${authority.key}`
          : systemAuthority
    }
  }
  const was = (name: SettingName) =>
    draft.changed[name] ? `was ${textOf(name, before)}` : undefined
  const wasLine = (name: SettingName) =>
    was(name) && <p className="field__hint telemetry-was">{was(name)}</p>
  const conflict = (name: SettingName) =>
    conflicts.includes(name) && (
      <ConflictQuestion
        text={`Somebody changed this to “${textOf(name, before)}” while you edited it.`}
        server="Use the new value"
        mine="Keep mine"
        onResolve={(keep) => draft.resolve(name, keep)}
      />
    )

  /** The server writes an address and header names in one way, so a change can turn out to be none. */
  const isNewer = ({ revision }: TelemetryDestination) => revision > destination.revision
  const save = () => {
    if (!dirty || writes.busy) return
    setChecked(true)
    if (conflicts.length || Object.values(problems).some(Boolean)) {
      focusProblem(form.current)
      return
    }
    writes.run((signal) => client.update(destination, settingsOf(connection), signal), {
      message: (saved) =>
        isNewer(saved)
          ? `The changes of ${destination.name} are saved.`
          : `Nothing changed. ${destination.name} already has these settings.`,
      accepted: (saved) => {
        setChecked(false)
        // Without a new version there is nothing to wait for.
        if (isNewer(saved)) draft.accept(destination.revision)
        else draft.discard()
      },
    })
  }

  if (!canConfigure)
    return (
      <div className="ui-stack">
        <ReadOnlyReason
          destination={destination}
          mayWrite={mayWrite}
          mayUseSecrets={mayUseSecrets}
          secrets={secrets}
        />
        <ReadOnlyConnection connection={before} secrets={secrets} />
      </div>
    )
  const unclear = checked && Object.values(problems).some(Boolean)
  return (
    <div className="ui-stack">
      {accepted && <Notice>The changes are saved. This page is loading the new version.</Notice>}
      <div className="panel settings">
        <form
          id={formId}
          ref={form}
          className="settings__form"
          noValidate
          onSubmit={(event) => {
            event.preventDefault()
            save()
          }}
        >
          <fieldset className="settings__fields" disabled={writes.busy || accepted}>
            <SettingsSection title="Connection" description="Where the data goes.">
              <div className="settings-section__wide telemetry-stack">
                <EditedSetting changed={Boolean(draft.changed.endpoint)}>
                  <EndpointField
                    value={connection.endpoint}
                    onChange={(value) => change('endpoint', value)}
                    error={errorOf('endpoint')}
                    note={was('endpoint')}
                  />
                  {conflict('endpoint')}
                </EditedSetting>
                <div>
                  <ProtocolChoice
                    value={connection.protocol}
                    onChange={(value) => change('protocol', value)}
                  />
                  {wasLine('protocol')}
                  {conflict('protocol')}
                </div>
                {plain && <PlainAddressNotice />}
              </div>
            </SettingsSection>
            <SettingsSection
              title="Headers"
              description="The values come from secrets, so vPole never shows them."
            >
              <div className="settings-section__wide">
                {plain ? (
                  <p className="field__hint telemetry-plain">
                    {plainAddressHeaders}
                    {before.headers.length > 0 &&
                      ` Saving removes ${before.headers.map((row) => row.name).join(', ')}.`}
                  </p>
                ) : mayUseSecrets ? (
                  <HeaderFields
                    rows={connection.headers}
                    onChange={(rows) => change('headers', rows)}
                    secrets={secrets}
                    error={errorOf('headers')}
                    created={created}
                    onCreatedShown={() => setCreated(null)}
                    onNewSecret={group && (() => setCreatingSecret(true))}
                  />
                ) : (
                  <SecretsNotAllowed />
                )}
                {!plain && wasLine('headers')}
                {conflict('headers')}
              </div>
            </SettingsSection>
            <SettingsSection title="Certificates" description="How vPole checks the destination.">
              <div className="settings-section__wide">
                {plain ? (
                  <p className="field__hint telemetry-plain">An http address has no certificate.</p>
                ) : (
                  <AuthorityFields
                    value={connection.authority}
                    onChange={(value) => change('authority', value)}
                    secrets={secrets}
                    mayUseSecrets={mayUseSecrets}
                    error={errorOf('authority')}
                  />
                )}
                {!plain && wasLine('authority')}
                {conflict('authority')}
              </div>
            </SettingsSection>
          </fieldset>
        </form>
      </div>
      {dirty && (
        <SaveBar
          form={formId}
          changes={
            changes.includes(labels.endpoint) && effective(connection).headers.length
              ? [
                  ...changes.slice(0, -1),
                  `${changes.at(-1)}. The secret values also go to the new address.`,
                ]
              : changes
          }
          busy={writes.busy}
          blocked={
            conflicts.length
              ? 'Somebody changed the same settings. Choose a value at each of them.'
              : unclear
                ? 'Some settings are not complete. The messages beside them say what is missing.'
                : undefined
          }
          failure={
            isOutdated(writes.error)
              ? 'Somebody else changed the destination, so nothing was saved. Your changes are kept. Look at the page and save again.'
              : writes.error instanceof Error
                ? writes.error.message
                : undefined
          }
          saveLabel="Save"
          onDiscard={() => setDiscarding(true)}
        />
      )}
      {discarding && (
        <ConfirmationDialog
          title="Discard the changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            draft.discard()
            writes.clearError()
            setChecked(false)
            setDiscarding(false)
          }}
        >
          <ul>
            {changes.map((item) => (
              <li key={item}>{item}</li>
            ))}
          </ul>
        </ConfirmationDialog>
      )}
      {creatingSecret && mayUseSecrets && group && (
        <NewSecretDialog
          group={group}
          isolationScopeId={destination.isolationScopeId}
          onClose={() => setCreatingSecret(false)}
          onCreated={(secret) => {
            const { rows, index } = withSecret(connection.headers, {
              secretId: secret.id,
              key: secret.keyNames[0],
            })
            secrets.add(secret)
            change('headers', rows)
            setCreated({ index })
            setCreatingSecret(false)
          }}
        />
      )}
    </div>
  )
}

function ReadOnlyReason({
  destination: { gitOps, settings },
  mayWrite,
  mayUseSecrets,
  secrets,
}: {
  destination: TelemetryDestination
  mayWrite: boolean
  mayUseSecrets: boolean
  secrets: SecretChoices
}) {
  // The notice above the sections already says that Git manages the destination.
  if (gitOps) return null
  if (!mayWrite) return <p>Your access does not allow changing these settings.</p>
  if (mayUseSecrets) return null
  const id = settings.headers[0]?.value.secretId
  const authority = settings.tls.mode === 'CustomCa' ? settings.tls.certificate.secretId : undefined
  const one = new Set([...settings.headers.map(({ value }) => value.secretId), authority ?? id])
  const name = one.size === 1 ? secrets.nameOf([...one][0]!) : undefined
  return (
    <Notice announce={false}>
      <strong>You cannot change this destination.</strong> It uses{' '}
      {name ? `the secret ${name}` : 'secrets of its group'}, and your access does not allow
      changing {name ? 'that secret' : 'them'}.
    </Notice>
  )
}

function ReadOnlyConnection({
  connection: { endpoint, protocol, headers, authority },
  secrets,
}: {
  connection: Connection
  secrets: SecretChoices
}) {
  return (
    <div className="panel settings">
      <div className="settings__form">
        <SettingsSection title="Connection" description="Where the data goes.">
          <ReadOnlySetting label="OTLP endpoint">
            <code>{endpoint}</code>
          </ReadOnlySetting>
          <ReadOnlySetting label="Protocol">{protocolNames[protocol]}</ReadOnlySetting>
        </SettingsSection>
        <SettingsSection
          title="Headers"
          description="The values come from secrets, so vPole never shows them."
        >
          {headers.map((row) => (
            <ReadOnlySetting key={row.name} label={row.name}>
              <SecretName id={row.secretId} secrets={secrets} />, key {row.key}
            </ReadOnlySetting>
          ))}
          {!headers.length && <p className="telemetry-plain">None</p>}
        </SettingsSection>
        <SettingsSection title="Certificates" description="How vPole checks the destination.">
          {isPlain(endpoint) ? (
            <p className="telemetry-plain">None, the data is not encrypted</p>
          ) : authority ? (
            <ReadOnlySetting label="Own certificate authority">
              <SecretName id={authority.secretId} secrets={secrets} />, key {authority.key}
            </ReadOnlySetting>
          ) : (
            <p className="telemetry-plain">{systemAuthority}</p>
          )}
        </SettingsSection>
      </div>
    </div>
  )
}
