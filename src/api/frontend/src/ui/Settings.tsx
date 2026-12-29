// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useLayoutEffect, useRef, type ReactNode } from 'react'
import { Button } from './components'

/** One subject of a settings page: its name and meaning at the left, its fields at the right. */
export function SettingsSection({
  title,
  description,
  children,
}: {
  title: string
  description?: ReactNode
  children: ReactNode
}) {
  const titleId = useId()
  return (
    <section className="settings-section" aria-labelledby={titleId}>
      <div>
        <h2 id={titleId}>{title}</h2>
        {description && <p className="settings-section__description">{description}</p>}
      </div>
      <div className="settings-section__fields">{children}</div>
    </section>
  )
}

/** A setting that the reader cannot change here. */
export function ReadOnlySetting({ label, children }: { label: string; children: ReactNode }) {
  return (
    <dl className="read-only-setting">
      <dt>{label}</dt>
      <dd>{children}</dd>
    </dl>
  )
}

/** Marks a field that differs from the server, and holds what belongs to it but cannot be in its label. */
export function EditedSetting({
  changed,
  wide = false,
  children,
}: {
  changed: boolean
  wide?: boolean
  children: ReactNode
}) {
  return (
    <div
      className={`edited-setting${changed ? ' is-changed' : ''}${wide ? ' edited-setting--wide' : ''}`}
    >
      {children}
    </div>
  )
}

/** Asks which value to keep, at a field that somebody else changed while the reader edited it. */
export function ConflictQuestion({
  text,
  server,
  mine,
  onResolve,
}: {
  text: ReactNode
  server: string
  mine: string
  onResolve: (keep: 'mine' | 'server') => void
}) {
  return (
    <div className="setting-conflict" role="alert">
      <p>{text}</p>
      <div className="row-actions">
        <Button onClick={() => onResolve('server')}>{server}</Button>
        <Button onClick={() => onResolve('mine')}>{mine}</Button>
      </div>
    </div>
  )
}

/** Stays at the bottom of the window while a settings page has unsaved changes. */
export function SaveBar({
  changes,
  form,
  busy,
  waiting,
  blocked,
  note,
  failure,
  saveLabel,
  onDiscard,
}: {
  changes: string[]
  /** The ID of the form that the button sends. */
  form: string
  busy: boolean
  /** What has to end before a save, without the reader; the button is off until then. */
  waiting?: string
  /** Why the changes cannot be saved yet. The button shows the reader where to decide. */
  blocked?: string
  /** What a save does, after the names of the changes. */
  note?: string
  /** Why the last save did not work. */
  failure?: ReactNode
  saveLabel: string
  onDiscard: () => void
}) {
  const bar = useRef<HTMLDivElement>(null)
  const text = waiting ?? blocked ?? `${changes.join(', ')}${note ? `. ${note}` : ''}`
  useLayoutEffect(() => {
    // The bar covers the end of the window, so a field with the focus has to stop above it. The first
    // change shows the bar, and its text can grow, while the reader types in such a field.
    const root = document.documentElement
    root.style.scrollPaddingBottom = `${(bar.current?.offsetHeight ?? 0) + 24}px`
    const field = document.activeElement
    if (field instanceof HTMLElement && field.closest('form')?.id === form)
      field.scrollIntoView?.({ block: 'nearest' })
    return () => {
      root.style.scrollPaddingBottom = ''
    }
  }, [form, text, failure])
  return (
    <div className="save-bar" ref={bar}>
      {failure && !blocked && (
        <p className="save-bar__failure" role="alert">
          {failure}
        </p>
      )}
      <p role="status">
        <strong>{changes.length === 1 ? '1 change' : `${changes.length} changes`}</strong> {text}
      </p>
      <Button disabled={busy} onClick={onDiscard}>
        Discard
      </Button>
      <button
        className="save-bar__save"
        type="submit"
        form={form}
        disabled={busy || Boolean(waiting)}
      >
        {busy ? 'Saving…' : saveLabel}
      </button>
    </div>
  )
}
