// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Button, Field, FieldAction, Notice } from '../../ui/components'
import type { ClearReason, ValueRow } from './useWriteOnlyValues'

/** The keys and values of a Secret, to be entered completely. */
export function SecretValueFields({
  rows,
  onChange,
  cleared,
  fixedKeys = false,
  single = false,
  valueHint,
}: {
  rows: ValueRow[]
  onChange: (rows: ValueRow[]) => void
  cleared: ClearReason | null
  /** The keys are declared elsewhere; only their values can be entered. */
  fixedKeys?: boolean
  /** The form is for exactly one key, and an empty value makes no sense there. */
  single?: boolean
  valueHint?: string
}) {
  const change = (index: number, value: Partial<ValueRow>) =>
    onChange(rows.map((row, i) => (i === index ? { ...row, ...value } : row)))
  return (
    <div className="secret-values">
      {cleared && (
        <Notice>
          The {single ? 'value was' : 'values were'} cleared because{' '}
          {cleared === 'away'
            ? 'you were away from this window for 5 minutes.'
            : 'you left the form.'}{' '}
          Enter {single ? 'it' : 'all of them'} again.
        </Notice>
      )}
      {rows.map((row, index) => (
        <div className="secret-value-row" key={index}>
          {!fixedKeys && (
            <Field label={single ? 'Key' : `Key ${index + 1}`}>
              <input
                className="field__control"
                required
                maxLength={128}
                autoComplete="off"
                spellCheck={false}
                value={row.key}
                onChange={(event) => change(index, { key: event.target.value })}
              />
            </Field>
          )}
          <Field
            label={fixedKeys ? row.key : single ? 'Value' : `Value ${index + 1}`}
            hint={valueHint}
            required
          >
            <input
              className="field__control"
              type="password"
              autoComplete="new-password"
              value={row.value}
              onChange={(event) => change(index, { value: event.target.value, confirmed: true })}
            />
            {!single && (
              <Button variant="link" onClick={() => change(index, { value: '', confirmed: true })}>
                {row.confirmed && !row.value ? 'Empty value selected' : 'Use empty value'}
              </Button>
            )}
          </Field>
          {!fixedKeys && !single && (
            <FieldAction>
              <Button
                aria-label={`Remove key ${index + 1}`}
                disabled={rows.length === 1}
                onClick={() => onChange(rows.filter((_, i) => i !== index))}
              >
                Remove
              </Button>
            </FieldAction>
          )}
        </div>
      ))}
      {!fixedKeys && !single && (
        <Button
          className="secret-values__add"
          disabled={rows.length >= 64}
          onClick={() => onChange([...rows, { key: '', value: '' }])}
        >
          Add key
        </Button>
      )}
    </div>
  )
}
