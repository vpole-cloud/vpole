// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import {
  changeSetting,
  conflictsOf,
  draftForNewVersion,
  resolveConflict,
  savedValue,
  withoutSettled,
  type SavedSettings,
  type SettingsDraft,
} from '../data/settingsDraft'
import { useUnsavedChanges } from '../shell/useUnsavedChanges'

const empty = {}

/** The unsaved settings of one resource, across new versions of it that this reader or somebody else saves. */
export function useSettingsDraft<Name extends string>({
  resource: { name, revision },
  saved,
  editable,
  onDirtyChange,
}: {
  resource: { name: string; revision: number }
  saved: SavedSettings<Name>
  /** Without the permission nobody could save or discard a draft, so it is dropped. */
  editable: boolean
  /** For a page that shows elsewhere that the form has changes. */
  onDirtyChange?: (dirty: boolean) => void
}) {
  const [draft, setDraft] = useState<SettingsDraft<Name>>(empty)
  /** The version that the draft was last compared with. */
  const [seen, setSeen] = useState({ revision, saved })
  /** The revision that an accepted save replaced. The page then waits for the next one. */
  const [replaced, setReplaced] = useState<number | null>(null)
  if (replaced !== null && revision > replaced) {
    // The page can read the new version before or after the answer to the save arrives.
    setReplaced(null)
    setSeen({ revision, saved })
    setDraft(empty)
  } else if (revision !== seen.revision) {
    setSeen({ revision, saved })
    setDraft(draftForNewVersion(saved, draft, seen.saved))
  }
  if (!editable && draft !== empty) setDraft(empty)

  const changed = withoutSettled(saved, draft)
  const accepted = replaced !== null
  const dirty = Object.keys(changed).length > 0 && !accepted
  useUnsavedChanges(dirty, name)
  useEffect(() => {
    onDirtyChange?.(dirty)
    return () => onDirtyChange?.(false)
  }, [dirty, onDirtyChange])

  return {
    /** What a field shows: the text of the reader, or the value of the server. */
    valueOf: (setting: Name) => draft[setting]?.to ?? savedValue(saved, setting),
    changed,
    conflicts: conflictsOf(saved, draft),
    dirty,
    /** A save was accepted, and the page has not read its version yet. */
    accepted,
    change: (setting: Name, to: string) =>
      setDraft((before) => changeSetting(saved, before, setting, to)),
    resolve: (setting: Name, keep: 'mine' | 'server') =>
      setDraft((before) => resolveConflict(saved, before, setting, keep)),
    discard: () => setDraft(empty),
    /** Call it when the server accepted the changes of this revision. */
    accept: setReplaced,
  }
}
