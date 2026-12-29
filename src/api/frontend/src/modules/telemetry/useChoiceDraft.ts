// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { Choice } from './choice'

const textOf = ({ target, destinationId, signals }: Choice) =>
  JSON.stringify(target === 'destination' ? [target, destinationId, signals] : [target])
const differs = (one: Choice, other: Choice) => textOf(one) !== textOf(other)

/**
 * The unsaved choice of one service or group. It is one value, so a change by somebody else is one question.
 * `version` is what a save sends to the server, so the draft and the server ask about the same change.
 */
export function useChoiceDraft({
  name,
  version,
  saved,
  start = saved,
  onDirtyChange,
}: {
  name: string
  version: string
  saved: Choice
  /** What the form shows first, when that is more useful than the saved choice. */
  start?: Choice
  onDirtyChange: (dirty: boolean) => void
}) {
  const [draft, setDraft] = useState<Choice | null>(null)
  /** What the reader saw when they last changed the draft without a conflict. */
  const [base, setBase] = useState({ version, saved, start })
  const value = draft ?? start
  const differsFrom = (seen: { saved: Choice; start: Choice }) =>
    differs(value, seen.saved) && differs(value, seen.start)
  // A draft without a change of the reader does not become one because the saved choice changed.
  const dirty = draft !== null && differsFrom(base) && differsFrom({ saved, start })
  // Without a change of their own the reader follows the server.
  if (!dirty && base.version !== version) {
    setBase({ version, saved, start })
    setDraft(null)
  }
  useUnsavedChanges(dirty, name)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  return {
    value,
    /** The choice differs from the saved one. */
    changed: differs(value, saved),
    /** Somebody else changed the choice while the reader did. */
    conflict: dirty && base.version !== version,
    change: (changes: Partial<Choice>) => {
      setDraft({ ...value, ...changes })
      if (base.version === version) setBase({ version, saved, start })
    },
    resolve: (keep: 'mine' | 'server') => {
      if (keep === 'server') setDraft(null)
      setBase({ version, saved, start })
    },
    /** Forgets the draft, after a save or a cancel. */
    close: () => {
      setDraft(null)
      onDirtyChange(false)
    },
  }
}
export type ChoiceDraft = ReturnType<typeof useChoiceDraft>
