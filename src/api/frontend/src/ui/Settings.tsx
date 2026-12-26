// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'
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

/** Stays at the bottom of the window while a settings page has unsaved changes. */
export function SaveBar({
  changes,
  form,
  busy,
  blocked,
  saveLabel,
  onDiscard,
}: {
  changes: string[]
  /** The ID of the form that the button sends. */
  form: string
  busy: boolean
  /** Why the changes cannot be saved yet. */
  blocked?: string
  saveLabel: string
  onDiscard: () => void
}) {
  return (
    <div className="save-bar">
      <p role="status">
        <strong>{changes.length === 1 ? '1 change' : `${changes.length} changes`}</strong>{' '}
        {blocked ?? changes.join(', ')}
      </p>
      <Button disabled={busy} onClick={onDiscard}>
        Discard
      </Button>
      <button className="save-bar__save" type="submit" form={form} disabled={busy}>
        {busy ? 'Saving…' : saveLabel}
      </button>
    </div>
  )
}
