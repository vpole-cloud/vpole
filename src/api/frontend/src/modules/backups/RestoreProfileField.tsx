// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Field, Notice } from '../../ui/components'
import type { RestoreProfileChoice } from './restoreProfileModel'

export function RestoreProfileField({
  label,
  choice,
  disabled,
  onSelect,
}: {
  label: string
  choice: RestoreProfileChoice
  disabled: boolean
  onSelect: (id: string) => void
}) {
  return (
    <>
      {choice.error && <Notice tone="error">{choice.error}</Notice>}
      {choice.originalUnavailable && (
        <Notice tone="info">
          The original {label.toLowerCase()}, {choice.original}, is no longer available. Choose
          another one.
        </Notice>
      )}
      <Field label={label} hint={`Original: ${choice.original}`}>
        <select
          className="field__control"
          required
          disabled={disabled || !choice.options}
          value={choice.selectedId}
          onChange={(event) => onSelect(event.target.value)}
        >
          {!choice.selectedId && (
            <option value="">
              {choice.options ? 'Select a profile' : choice.error ? 'Original profile' : 'Loading…'}
            </option>
          )}
          {choice.options?.map((item) => (
            <option key={item.id} value={item.id}>
              {item.label}
              {item.id === choice.originalId ? ' · Original' : ''}
            </option>
          ))}
        </select>
      </Field>
    </>
  )
}
