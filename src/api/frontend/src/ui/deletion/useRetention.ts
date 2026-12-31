// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { ApiError } from '../../api'
import type { LostConnections } from '../../data/resourceDeletion'
import type { useScopedMutation } from '../../hooks/useScopedMutation'
import { useLostConnections } from '../useLostConnections'
import type { Deletable } from './retention'

/** Restores or erases a deleted resource from its page, at the version that the page showed. */
export function useRetention<Item extends Deletable & { name: string; revision: number }>({
  what,
  item,
  mutation,
  canRestore,
  canErase,
  restore,
  erase,
  onDone,
  onOutdated,
}: {
  /** The resource in a sentence, such as "service". */
  what: string
  item: Item
  /** The one of the page, so that its other actions wait. */
  mutation: ReturnType<typeof useScopedMutation>
  canRestore: boolean
  canErase: boolean
  restore: (item: Item, signal: AbortSignal) => Promise<{ lostConnections: LostConnections }>
  erase: (item: Item, signal: AbortSignal) => Promise<unknown>
  onDone: () => Promise<unknown>
  onOutdated: () => Promise<unknown>
}) {
  /** The version that the question about an erasure is about. */
  const [erasing, setErasing] = useState<Item | null>(null)
  const { lost, remember, forget } = useLostConnections(item)
  if (erasing && !canErase) setErasing(null)
  const end = (
    version: Item,
    command: (signal: AbortSignal) => Promise<LostConnections | null>,
  ) => {
    mutation.clearError()
    void mutation
      .run(command, async (notRestored) => {
        setErasing(null)
        remember(notRestored, version.revision)
        await onDone()
      })
      .catch(async (failure: unknown) => {
        // Somebody was faster: show their version, so the reader decides against it.
        if (!isOutdated(failure)) return
        setErasing(null)
        await onOutdated()
      })
  }
  const failure = mutation.error instanceof Error ? mutation.error.message : null
  return {
    lost,
    hideLost: forget,
    onRestore: canRestore
      ? () => end(item, async (signal) => (await restore(item, signal)).lostConnections)
      : undefined,
    /** Opens the question. */
    onErase: canErase
      ? () => {
          mutation.clearError()
          setErasing(item)
        }
      : undefined,
    /** What `EraseQuestion` needs while it is open. */
    question: erasing?.deletionDeadlineUtc
      ? {
          name: erasing.name,
          keptUntilUtc: erasing.deletionDeadlineUtc,
          busy: mutation.busy,
          failure,
          onCancel: () => {
            setErasing(null)
            mutation.clearError()
          },
          onConfirm: () =>
            end(erasing, async (signal) => {
              await erase(erasing, signal)
              return null
            }),
        }
      : null,
    /** Why the last action of the page failed; the open question shows its own failure. */
    failure: erasing
      ? null
      : isOutdated(mutation.error)
        ? `The ${what} changed after this page loaded it, so nothing was done. Check it and try again.`
        : failure,
  }
}

const isOutdated = (error: unknown) => error instanceof ApiError && error.status === 412
