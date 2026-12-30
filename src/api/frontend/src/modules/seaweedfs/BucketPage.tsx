// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { rotateSeaweedFSBucketKey, updateSeaweedFSBucketLifecycle } from '../../api'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useNow } from '../../hooks/useNow'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, EmptyState, Notice, StatusBadge } from '../../ui/components'
import { CopyFact } from '../../ui/CopyButton'
import { EraseQuestion } from '../../ui/deletion/KeptResource'
import { lifecycleLabel } from '../../ui/deletion/retention'
import { KeyButton, KeyFacts, KeyNote } from './KeyValues'
import { isOutdated } from './outdated'
import { s3Address } from './s3Address'
import type { SeaweedFSBucket, SeaweedFSInstance } from './types'
import { useBuckets } from './useBuckets'
import { useRevealedKey } from './useRevealedKey'
import { WaitingForDeletion } from '../../ui/deletion/WaitingForDeletion'

export interface BucketAccess {
  write: boolean
  delete: boolean
  credentialsRead: boolean
  credentialsRotate: boolean
}

type Operation = 'rotate' | 'delete' | 'restore' | 'erase'

/** A restore destroys nothing, so it needs no question. `EraseQuestion` asks about an erasure. */
const questions: Record<'rotate' | 'delete', { title: string; confirm: string; text: string }> = {
  rotate: {
    title: 'Rotate the key of',
    confirm: 'Rotate key',
    text: 'The present key stops working. Applications need the new one, and those that got the key as a variable need a restart.',
  },
  delete: {
    title: 'Delete',
    confirm: 'Delete bucket',
    text: 'Nobody can reach the files after that. Their data is kept until the scheduled time, and the bucket can be restored until then.',
  },
}

interface Question {
  operation: 'rotate' | 'delete' | 'erase'
  revision: number
  /** The date that the question about an erasure names. */
  keptUntilUtc: string | null
}

/** One bucket of an instance. A deleted one keeps its page for as long as it can be restored. */
export function BucketPage({
  instance,
  bucketId,
  can,
  onChanged,
}: {
  instance: SeaweedFSInstance
  bucketId: string
  /** What the access of the reader allows here, whatever the state of the bucket. */
  can: BucketAccess
  onChanged: () => Promise<unknown>
}) {
  const { navigation } = useAppServices()
  const buckets = useBuckets(instance)
  const bucket = buckets.resource?.find(({ id }) => id === bucketId)
  const back = <a href={navigation.href('seaweedfs', instance.id, 'buckets')}>All buckets</a>
  if (!bucket) {
    // Only an answer proves that the bucket is not there.
    const missing = buckets.resource !== null && buckets.isCurrent && !buckets.isUnconfirmed
    const failed = !missing && Boolean(buckets.failure)
    return (
      <>
        {back}
        <EmptyState
          title={
            missing
              ? 'This bucket was not found.'
              : failed
                ? 'Unable to open this bucket.'
                : 'Loading bucket…'
          }
          error={failed}
        >
          {missing && <p>It may have been removed for good after its deletion.</p>}
          {failed && (
            <>
              <p>{buckets.failure}</p>
              <Button onClick={() => void buckets.refresh()}>Try again</Button>
            </>
          )}
        </EmptyState>
      </>
    )
  }
  return (
    <>
      {back}
      {buckets.failure && (
        <Notice tone="error">
          {buckets.failure} The last known state is shown.{' '}
          <Button onClick={() => void buckets.refresh()}>Try again</Button>
        </Notice>
      )}
      <Bucket
        // A lost permission forgets the shown key and fences pending writes.
        key={JSON.stringify([bucket.id, can])}
        instance={instance}
        bucket={bucket}
        can={can}
        onRefresh={buckets.refresh}
        onChanged={async () => {
          await Promise.all([buckets.refreshAfterWrite(), onChanged()])
        }}
      />
    </>
  )
}

function Bucket({
  instance,
  bucket,
  can,
  onRefresh,
  onChanged,
}: {
  instance: SeaweedFSInstance
  bucket: SeaweedFSBucket
  can: BucketAccess
  onRefresh: () => Promise<unknown>
  onChanged: () => Promise<unknown>
}) {
  const { api, navigation } = useAppServices()
  const origin = useProviderInvalidation(api)
  const revealed = useRevealedKey(instance.id, bucket)
  const mutation = useScopedMutation(`${origin.identity}:${bucket.id}`)
  /** The version that the question is about, so that a newer one is never changed by mistake. */
  const [asked, setAsked] = useState<Question | null>(null)
  const active = bucket.lifecycle === 'Active'
  const now = useNow(!active, bucket.revision)
  const operable = instance.lifecycle === 'Active'
  const ask = (operation: Question['operation']) => {
    mutation.clearError()
    setAsked({ operation, revision: bucket.revision, keptUntilUtc: bucket.deletionDeadlineUtc })
  }
  const outdated = isOutdated(mutation.error)
  const failure = mutation.error instanceof Error ? mutation.error.message : null
  const run = ({ operation, revision }: { operation: Operation; revision: number }) => {
    const context = { ...api, token: origin.credential() }
    revealed.hide()
    void mutation
      .run(
        (signal) =>
          operation === 'rotate'
            ? rotateSeaweedFSBucketKey(context, instance.id, bucket.id, revision, signal)
            : updateSeaweedFSBucketLifecycle(
                context,
                instance.id,
                bucket.id,
                operation,
                revision,
                signal,
              ),
        async () => {
          setAsked(null)
          await onChanged()
        },
      )
      .catch(async (error: unknown) => {
        // Somebody was faster: show their version, so the reader decides against it.
        if (!isOutdated(error)) return
        setAsked(null)
        await onRefresh()
      })
  }
  const answers = (question: Question) => ({
    busy: mutation.busy,
    failure,
    onCancel: () => {
      mutation.clearError()
      setAsked(null)
    },
    onConfirm: () => run(question),
  })
  const address = instance.placement && s3Address(instance.placement)
  const reveals = active && operable && can.credentialsRead
  return (
    <article className="ui-stack" aria-label={`Bucket ${bucket.name}`}>
      <div className="page-header__main">
        <div className="page-header__title">
          <h2 className="panel__title">{bucket.name}</h2>
          <StatusBadge>{lifecycleLabel(bucket, now)}</StatusBadge>
        </div>
        {active && operable && (can.credentialsRotate || can.delete) && (
          <div className="row-actions">
            {can.credentialsRotate && <Button onClick={() => ask('rotate')}>Rotate key</Button>}
            {can.delete && <Button onClick={() => ask('delete')}>Delete bucket</Button>}
          </div>
        )}
      </div>
      {/* After the deletion of the instance its own message says the same about everything in it. */}
      {operable && (
        <WaitingForDeletion
          what="bucket"
          item={bucket}
          busy={mutation.busy}
          comesBack="the same files and keys"
          onRestore={
            can.write ? () => run({ operation: 'restore', revision: bucket.revision }) : undefined
          }
          onErase={can.delete ? () => ask('erase') : undefined}
        />
      )}
      {failure && !asked && (
        <Notice tone="error">
          {outdated
            ? 'The bucket changed after this page loaded it, so nothing was done. Check it and try again.'
            : failure}
        </Notice>
      )}
      {active && operable && (
        <section className="panel" aria-label="Connect">
          <div className="panel__header">
            <h3 className="panel__title">Connect</h3>
            {reveals && <KeyButton revealed={revealed} />}
          </div>
          <dl className="web-service-facts copy-facts">
            {address && <CopyFact name="S3 address" value={address} wide />}
            <CopyFact name="Bucket" value={bucket.name} />
            <div>
              <dt>Secret for services</dt>
              <dd>
                <a
                  href={navigation.resourceHref({
                    resourceTypeId: 'pole/secret',
                    resourceId: bucket.secretId,
                  })}
                >
                  Open workload secret
                </a>
              </dd>
            </div>
            {reveals && <KeyFacts revealed={revealed} />}
          </dl>
          <p className="field__hint">
            The key opens this bucket only. A web service gets it from the workload secret, so
            nobody has to copy it.
          </p>
          {reveals ? (
            <KeyNote revealed={revealed} />
          ) : (
            <p className="field__hint">Your access does not include the key of this bucket.</p>
          )}
        </section>
      )}
      {asked?.operation === 'erase' && asked.keptUntilUtc && (
        <EraseQuestion name={bucket.name} keptUntilUtc={asked.keptUntilUtc} {...answers(asked)} />
      )}
      {asked && asked.operation !== 'erase' && (
        <ConfirmationDialog
          title={`${questions[asked.operation].title} ${bucket.name}?`}
          confirmLabel={questions[asked.operation].confirm}
          {...answers(asked)}
        >
          {questions[asked.operation].text}
        </ConfirmationDialog>
      )}
    </article>
  )
}
