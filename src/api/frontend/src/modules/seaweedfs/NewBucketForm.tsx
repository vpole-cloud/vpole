// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { ApiError, createSeaweedFSBucket, validationMessage } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, EmptyState, Field, Notice } from '../../ui/components'
import type { SeaweedFSInstance } from './types'

export function NewBucketForm({
  instance,
  mayWrite,
  onChanged,
}: {
  instance: SeaweedFSInstance
  mayWrite: boolean
  onChanged: () => Promise<unknown>
}) {
  const { api, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${origin.identity}:${instance.id}:create-bucket`)
  const [name, setName] = useState('')
  const [created, setCreated] = useState(false)
  useUnsavedChanges(Boolean(name) && !created, 'New bucket')
  const list = navigation.href('seaweedfs', instance.id, 'buckets')
  const back = <a href={list}>All buckets</a>
  if (!mayWrite || instance.lifecycle !== 'Active')
    return (
      <>
        {back}
        <EmptyState
          title={
            mayWrite
              ? 'A bucket needs an active instance.'
              : 'Your tenant access cannot create a bucket here.'
          }
        />
      </>
    )
  const taken =
    mutation.error instanceof ApiError && mutation.error.code === 'seaweedfs.bucket-name-conflict'
      ? 'This instance has a bucket with this name. A deleted bucket keeps its name until its data is removed.'
      : ''
  const refused = taken || validationMessage(mutation.error, 'Name')
  return (
    <>
      {back}
      <form
        className="panel"
        aria-label="New bucket"
        onSubmit={(event) => {
          event.preventDefault()
          if (mutation.busy) return
          void mutation
            .run(
              (signal) =>
                createSeaweedFSBucket(
                  { ...api, token: origin.credential() },
                  instance.id,
                  name.trim(),
                  signal,
                ),
              async (bucket) => {
                await Promise.all([origin.invalidate([['seaweedfs', 'buckets']]), onChanged()])
                if (!origin.isCurrent()) return
                setCreated(true)
                navigation.openResource(
                  {
                    resourceTypeId: 'pole/seaweedfs',
                    resourceId: instance.id,
                    section: 'buckets',
                    item: bucket.id,
                  },
                  { replace: true },
                )
              },
            )
            .catch(() => {})
        }}
      >
        <h2 className="panel__title">New bucket</h2>
        <Field
          label="Bucket name"
          hint="3 to 63 lowercase letters, digits, dots and hyphens. It cannot change later."
        >
          <input
            className="field__control"
            required
            autoComplete="off"
            minLength={3}
            maxLength={63}
            pattern="[a-z0-9][a-z0-9.\-]*[a-z0-9]"
            value={name}
            onChange={(event) => setName(event.target.value)}
            aria-invalid={Boolean(refused)}
          />
          {refused && <span className="field-error">{refused}</span>}
        </Field>
        <p className="field__hint">
          vPole creates a key for this bucket and keeps it in a secret, ready for your services.
        </p>
        {mutation.error instanceof Error && !refused && (
          <Notice tone="error">{mutation.error.message}</Notice>
        )}
        <div className="row-actions">
          <Button variant="primary" type="submit" disabled={mutation.busy}>
            {mutation.busy ? 'Creating…' : 'Create bucket'}
          </Button>
          <a className="button" href={list}>
            Cancel
          </a>
        </div>
      </form>
    </>
  )
}
