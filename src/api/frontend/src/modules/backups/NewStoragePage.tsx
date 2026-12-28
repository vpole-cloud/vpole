// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useScopedQuery } from '../../data/useScopedQuery'
import {
  resourceNameMaximumLength,
  resourceNamePattern,
  resourceNameRule,
} from '../../data/resourceName'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { CreatePage } from '../../ui/ResourcePage'
import { secretPermissions } from '../secrets/permissions'
import { fetchBackupCredentialChoices, fetchSecretPlacement } from './api'
import { storageType } from './pages'
import { backupPermissions } from './permissions'
import { useBackupWrites } from './useBackupWrites'
import { useBackupClient } from './useProtection'

export function NewStoragePage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: 'Backup storage', href: navigation.href('backup-storage') }}
      title="Connect storage"
      description="An existing S3 bucket outside the cluster. vPole does not create it."
      permission={backupPermissions.write}
    >
      <NewStorageForm />
    </CreatePage>
  )
}

function NewStorageForm() {
  const { tenant, navigation } = useAppServices()
  const { api, origin, scope, client } = useBackupClient()
  const writes = useBackupWrites()
  const [saved, setSaved] = useState(false)
  const [name, setName] = useState('')
  const [endpoint, setEndpoint] = useState('')
  const [bucket, setBucket] = useState('')
  const [prefix, setPrefix] = useState('')
  const [secretId, setSecretId] = useState('')
  const [accessKey, setAccessKey] = useState('')
  const [secretKey, setSecretKey] = useState('')
  useUnsavedChanges(
    !saved && Boolean(name || endpoint || bucket || prefix || secretId),
    'Connect storage',
  )
  const secrets = useScopedQuery({
    scope,
    key: ['backups', 'credential-choices'],
    load: (signal) =>
      fetchBackupCredentialChoices(api.baseUrl, origin.credential, api.tenantId, signal),
  })
  const choices = (secrets.resource ?? []).filter(
    (item) =>
      !item.managedBy &&
      tenant.can(backupPermissions.write, { resourceGroupId: item.resourceGroupId }) &&
      // vPole binds the secret to the storage, which changes the secret.
      tenant.can(secretPermissions.write, { resourceGroupId: item.resourceGroupId }),
  )
  const secret = choices.find((item) => item.id === secretId)
  const keys = secret?.keyNames ?? []
  const text = (
    label: string,
    value: string,
    set: (value: string) => void,
    {
      hint,
      type = 'text',
      required = true,
      ...rule
    }: {
      hint: string
      type?: string
      required?: boolean
      maxLength?: number
      pattern?: string
    },
  ) => (
    <Field label={label} hint={hint}>
      <input
        className="field__control"
        type={type}
        required={required}
        {...rule}
        value={value}
        onChange={(event) => set(event.target.value)}
      />
    </Field>
  )
  const keyChoice = (label: string, value: string, set: (value: string) => void) => (
    <Field label={label}>
      <select
        className="field__control"
        required
        disabled={!secretId}
        value={value}
        onChange={(event) => set(event.target.value)}
      >
        <option value="">{secretId ? 'Select a key' : 'Select a secret first'}</option>
        {keys.map((key) => (
          <option key={key}>{key}</option>
        ))}
      </select>
    </Field>
  )
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        if (writes.busy || !secret) return
        writes.run(
          async (signal) =>
            client.createDestination(
              {
                name: name.trim(),
                ...(await fetchSecretPlacement(
                  api.baseUrl,
                  origin.credential,
                  api.tenantId,
                  secret,
                  signal,
                )),
                endpoint: endpoint.trim(),
                bucket: bucket.trim(),
                prefix: prefix.trim(),
                credentials: {
                  secret: secret.name,
                  accessKeyIdKey: accessKey,
                  secretAccessKeyKey: secretKey,
                },
              },
              signal,
            ),
          {
            message: `${name.trim()} is connected.`,
            accepted: (created) => {
              setSaved(true)
              navigation.openResource(
                { resourceTypeId: storageType, resourceId: created.id },
                { replace: true },
              )
            },
          },
        )
      }}
    >
      <fieldset className="create-layout__fields" disabled={writes.busy}>
        <section className="panel" aria-label="Bucket">
          <h2 className="panel__title">Bucket</h2>
          <RequiredFieldsNote />
          <div className="field-pair">
            {text('Name', name, setName, {
              hint: `${resourceNameRule} It cannot change later.`,
              maxLength: resourceNameMaximumLength,
              pattern: resourceNamePattern,
            })}
            {text('S3 endpoint', endpoint, setEndpoint, {
              hint: 'For example https://s3.example.com',
              type: 'url',
            })}
            {text('Bucket', bucket, setBucket, { hint: 'The bucket must exist.' })}
            {text('Folder', prefix, setPrefix, {
              hint: 'Optional. Keeps the copies apart from other files in the bucket.',
              required: false,
            })}
          </div>
        </section>
        <section className="panel" aria-label="Credentials">
          <h2 className="panel__title">Credentials</h2>
          {secrets.failure && (
            <Notice tone="error">
              {secrets.failure} <Button onClick={() => void secrets.refresh()}>Try again</Button>
            </Notice>
          )}
          <Field
            label="Secret"
            hint="The storage gets the resource group and the isolation scope of this secret, and serves the databases there."
            note={
              secrets.resource &&
              !choices.length && (
                <span className="field-missing">
                  There is no secret that you can use here.{' '}
                  <a href={navigation.href('secrets', 'create')}>New secret</a>
                </span>
              )
            }
          >
            <select
              className="field__control"
              required
              value={secretId}
              onChange={(event) => {
                const names = choices.find((item) => item.id === event.target.value)?.keyNames ?? []
                const usual = (key: string) => (names.includes(key) ? key : '')
                setSecretId(event.target.value)
                setAccessKey(usual('ACCESS_KEY_ID'))
                setSecretKey(usual('ACCESS_SECRET_KEY'))
              }}
            >
              <option value="">
                {secrets.resource || secrets.failure ? 'Select a secret' : 'Loading…'}
              </option>
              {choices.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
            </select>
          </Field>
          <div className="field-pair">
            {keyChoice('Key with the access key ID', accessKey, setAccessKey)}
            {keyChoice('Key with the secret access key', secretKey, setSecretKey)}
          </div>
        </section>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be connected">
        <h2 className="panel__title">What will be connected</h2>
        <dl className="create-summary">
          <div>
            <dt>Storage</dt>
            <dd>{name.trim() || 'No name yet'}</dd>
          </div>
          <div>
            <dt>Location</dt>
            <dd>{bucket ? `${endpoint}/${bucket}/${prefix}` : 'No bucket yet'}</dd>
          </div>
        </dl>
        {writes.error && <Notice tone="error">{writes.error}</Notice>}
        <div className="create-layout__actions">
          <Button variant="primary" type="submit" disabled={writes.busy}>
            {writes.busy ? 'Connecting…' : 'Connect storage'}
          </Button>
          <a className="button" href={navigation.href('backup-storage')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
