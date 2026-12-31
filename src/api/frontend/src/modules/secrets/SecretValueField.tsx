// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import type { SyntheticEvent } from 'react'
import { Button, Field } from '../../ui/components'
import { savedValue, type ValueRow } from './useWriteOnlyValues'

/** What a hidden value with several lines looks like. It says nothing about the value. */
const dots = '•'.repeat(12)

/**
 * A value that the user enters now. It is hidden until the user shows it. A password field drops line breaks, so
 * a hidden value with several lines is not in it: the field stands for the value and takes only another whole one.
 */
export function SecretValueField({
  row,
  label,
  name,
  hint,
  oneLine,
  neverShown = false,
  onChange,
}: {
  row: ValueRow
  label: string
  /** The value in the names of its buttons, such as "value 1". */
  name: string
  hint?: string
  /** The value cannot have several lines. */
  oneLine: boolean
  /** The value can be replaced and cleared, but not read. Credentials of the installation are entered this way. */
  neverShown?: boolean
  onChange: (changes: Partial<ValueRow>) => void
}) {
  const enter = (value: string) => onChange({ value, confirmed: true })
  const value = savedValue(row.value)
  const lines = value.replace(/\n$/, '').split('\n').length
  const covered = !row.shown && value.includes('\n')
  /** Puts in a text with several lines, which the browser would join. It does the same with one line itself. */
  const insert = (event: SyntheticEvent<HTMLInputElement>, data: DataTransfer) => {
    const text = data.getData('text/plain').replace(/\r\n?/g, '\n')
    if (oneLine || !text || (!covered && !savedValue(text).includes('\n'))) return
    event.preventDefault()
    const { selectionStart, selectionEnd } = event.currentTarget
    enter(
      covered
        ? text
        : value.slice(0, selectionStart ?? value.length) +
            text +
            value.slice(selectionEnd ?? value.length),
    )
  }
  return (
    <>
      <Field
        label={label}
        hint={hint}
        note={
          covered &&
          `${lines} lines. Paste another value to replace this one${neverShown ? '' : ', or show it to edit'}.`
        }
        required
      >
        {row.shown && !oneLine ? (
          <textarea
            className="field__control secret-value__text"
            autoComplete="off"
            autoCapitalize="none"
            spellCheck={false}
            rows={Math.min(Math.max(row.value.split('\n').length, 3), 12)}
            value={row.value}
            onChange={(event) => enter(event.target.value)}
          />
        ) : (
          <input
            className={`field__control${row.shown ? ' secret-value__text' : ''}`}
            type={row.shown ? 'text' : 'password'}
            autoComplete={row.shown ? 'off' : 'new-password'}
            autoCapitalize="none"
            spellCheck={false}
            readOnly={covered}
            value={covered ? dots : value}
            onChange={(event) => enter(event.target.value)}
            onPaste={(event) => insert(event, event.clipboardData)}
            onDrop={(event) => insert(event, event.dataTransfer)}
          />
        )}
        {neverShown ? (
          <Button
            className="secret-value__show"
            aria-label={`Clear ${name}`}
            disabled={!row.value}
            onClick={() => onChange({ value: '', confirmed: false })}
          >
            Clear
          </Button>
        ) : (
          <Button
            className="secret-value__show"
            aria-label={`${row.shown ? 'Hide' : 'Show'} ${name}`}
            onClick={() => onChange({ shown: !row.shown })}
          >
            {row.shown ? 'Hide' : 'Show'}
          </Button>
        )}
        {!oneLine && !neverShown && (
          <Button variant="link" onClick={() => enter('')}>
            {row.confirmed && !row.value ? 'Empty value selected' : 'Use empty value'}
          </Button>
        )}
      </Field>
      <span className="visually-hidden" role="status">
        {row.shown !== undefined && `The ${name} is ${row.shown ? 'shown' : 'hidden'}.`}
      </span>
    </>
  )
}
