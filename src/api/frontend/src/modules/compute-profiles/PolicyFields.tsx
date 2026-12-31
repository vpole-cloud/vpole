// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId } from 'react'
import { describeAccess, profileResourceTypes } from './model'
import type { ComputeProfilePolicy } from './types'

/** The types of resources that offer the profile. One that the console does not know stays as it is. */
export function ResourceTypeFields({
  value,
  onChange,
}: {
  value: readonly string[]
  onChange: (types: string[]) => void
}) {
  const id = useId()
  return (
    <div role="group" aria-labelledby={id}>
      <strong id={id}>For</strong>
      <div className="check-list">
        {profileResourceTypes.map((type) => (
          <label className="settings-check" key={type.id}>
            <input
              type="checkbox"
              checked={value.includes(type.id)}
              onChange={(event) =>
                onChange(
                  event.target.checked
                    ? [...value, type.id]
                    : value.filter((item) => item !== type.id),
                )
              }
            />
            {type.label}
          </label>
        ))}
      </div>
      {!value.length && <p className="field-error">Choose at least one.</p>}
    </div>
  )
}

export const TenantAccessText = ({
  access,
  sameAs,
}: {
  access: ComputeProfilePolicy['tenantAccess']
  /** The profile that a copy takes the selection from. */
  sameAs?: string
}) => (
  <div>
    <strong>Who may use it</strong>
    <p>
      {describeAccess(access)}
      {sameAs && access.tenantIds.length > 0 && `, as in “${sameAs}”`}
    </p>
  </div>
)

export function PolicyCheck({
  label,
  hint,
  checked,
  disabled = false,
  onChange,
}: {
  label: string
  hint: string
  checked: boolean
  disabled?: boolean
  onChange: (checked: boolean) => void
}) {
  const hintId = useId()
  return (
    <div>
      <label className="settings-check">
        <input
          type="checkbox"
          checked={checked}
          disabled={disabled}
          aria-describedby={hintId}
          onChange={(event) => onChange(event.target.checked)}
        />
        {label}
      </label>
      <p className="field__hint" id={hintId}>
        {hint}
      </p>
    </div>
  )
}
