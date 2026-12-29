// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useLayoutEffect, useRef, useState } from 'react'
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
  active,
  onDirtyChange,
  onChanged,
}: {
  instance: SeaweedFSInstance
  mayWrite: boolean
  /** Whether the form is shown. With a typed name it stays mounted behind another section. */
  active: boolean
  onDirtyChange: (dirty: boolean) => void
  onChanged: () => Promise<unknown>
}) {
  const { api, navigation, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${origin.identity}:${instance.id}:create-bucket`)
  const [name, setName] = useState('')
  const writable = mayWrite && instance.lifecycle === 'Active'
  // Without the form nobody could drop the name, so it does not count as a change any more.
  const dirty = writable && Boolean(name)
  useUnsavedChanges(dirty, 'New bucket')
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const shown = useRef(active)
  useLayoutEffect(() => {
    shown.current = active
  }, [active])
  const list = navigation.href('seaweedfs', instance.id, 'buckets')
  const back = <a href={list}>All buckets</a>
  if (!writable)
    return (
      <div className="ui-stack">
        {back}
        <EmptyState
          title={
            mayWrite
              ? 'A bucket needs an active instance.'
              : 'Your tenant access cannot create a bucket here.'
          }
        />
      </div>
    )
  const taken =
    mutation.error instanceof ApiError && mutation.error.code === 'seaweedfs.bucket-name-conflict'
      ? 'This instance has a bucket with this name. A deleted bucket keeps its name until its data is removed.'
      : ''
  const refused = taken || validationMessage(mutation.error, 'Name')
  return (
    <div className="ui-stack">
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
                setName('')
                // The reader may have gone to another section meanwhile, and stays there.
                if (!shown.current) {
                  notifications.publish(`Bucket ${bucket.name} was created.`)
                  return
                }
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
          <a className="button" href={list} onClick={() => setName('')}>
            Cancel
          </a>
        </div>
      </form>
    </div>
  )
}
