// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Children, cloneElement, isValidElement, useEffect, useId, useRef } from 'react'
import type { ComponentProps, HTMLAttributes, ReactElement, ReactNode } from 'react'
import { AttentionIcon, CheckIcon, UpdatingIcon } from './icons'
import { useModalDialog } from './useModalDialog'

export function Button({
  variant = 'default',
  className = '',
  type = 'button',
  ...props
}: ComponentProps<'button'> & { variant?: 'default' | 'primary' | 'danger' | 'link' }) {
  return (
    <button
      {...props}
      type={type}
      className={`button${variant === 'default' ? '' : ` button--${variant}`} ${className}`}
    />
  )
}

export function Notice({
  children,
  tone = 'info',
  id,
  announce = true,
}: {
  children: ReactNode
  tone?: 'info' | 'error' | 'success' | 'warning'
  id?: string
  /** False for a stored fact, which a screen reader must not announce each time its page opens. */
  announce?: boolean
}) {
  return (
    <div
      id={id}
      className={`ui-notice ui-notice--${tone}`}
      role={announce ? (tone === 'error' ? 'alert' : 'status') : undefined}
    >
      {tone === 'success' ? <CheckIcon /> : tone !== 'info' && <AttentionIcon />}
      <div className="ui-notice__content">{children}</div>
    </div>
  )
}

export function EmptyState({
  title,
  children,
  error = false,
}: {
  title: string
  children?: ReactNode
  error?: boolean
}) {
  return (
    <div
      className={`empty-state${error ? ' empty-state--error' : ''}`}
      role={error ? 'alert' : 'status'}
    >
      {error && <AttentionIcon />}
      <strong>{title}</strong>
      {children && <div>{children}</div>}
    </div>
  )
}

const statusIcons = {
  neutral: null,
  done: CheckIcon,
  info: UpdatingIcon,
  success: CheckIcon,
  warning: AttentionIcon,
  danger: AttentionIcon,
}
export type StatusTone = keyof typeof statusIcons

/**
 * A word about the state of something; the icon repeats it, so color is never the only sign. `success` is
 * only for what was observed to work and `done` for a finished step, `info` for work in progress, `warning`
 * for a problem that vPole still works on and `danger` for one that it does not. `neutral` is a plain label.
 */
export function StatusBadge({
  children,
  tone = 'neutral',
  className = '',
  ...props
}: HTMLAttributes<HTMLSpanElement> & { children: ReactNode; tone?: StatusTone }) {
  const Icon = statusIcons[tone]
  return (
    <span {...props} className={`status status--${tone} ${className}`}>
      {Icon && <Icon />}
      {children}
    </span>
  )
}

/** Explains the mark that `Field` adds; one per form with a required field. */
export function RequiredFieldsNote() {
  // Assistive technology announces each required control itself.
  return (
    <p className="field__hint" aria-hidden="true">
      Fields marked <span className="field__required">*</span> are required.
    </p>
  )
}

type ControlProps = Pick<
  ComponentProps<'input'>,
  'aria-label' | 'aria-labelledby' | 'aria-describedby' | 'aria-required' | 'required'
>
const isControl = (child: ReactNode): child is ReactElement<ControlProps> =>
  isValidElement(child) &&
  typeof child.type === 'string' &&
  ['input', 'select', 'textarea'].includes(child.type)

/**
 * Names a control and links its hint. The label carries a mark when the control is `required`, or when
 * `required` is set here: that announces the control as required but leaves validation to the form,
 * which suits a form with its own messages. Mark a control that the user can leave empty and the form
 * or the API then rejects.
 */
export function Field({
  label,
  hint,
  note,
  suffix,
  required = false,
  children,
}: {
  label: string
  hint?: string
  /** What follows the typed text, such as the domain after a name. It stands beside the control. */
  suffix?: string
  /**
   * Phrasing content that describes the current state of the field, such as `RequirementNote`. It may
   * hold a link but no button, which the surrounding label would claim as its control.
   */
  note?: ReactNode
  required?: boolean
  children: ReactNode
}) {
  const labelId = useId()
  const hintId = `${labelId}-hint`
  const noteId = `${labelId}-note`
  const suffixId = `${labelId}-suffix`
  const marked =
    required || Children.toArray(children).some((child) => isControl(child) && child.props.required)
  // The same parent with and without a suffix. In another one React would make a new control, without
  // the focus and the typed text of a user who was faster than the request that brings the suffix.
  const beside = (control: ReactElement) => (
    <span className={suffix ? 'field__with-suffix' : 'field__without-suffix'}>
      {control}
      {suffix && (
        <span className="field__suffix" id={suffixId}>
          {suffix}
        </span>
      )}
    </span>
  )
  const control = Children.map(children, (child) =>
    isControl(child)
      ? beside(
          cloneElement(child, {
            ...(!child.props['aria-label'] && !child.props['aria-labelledby']
              ? { 'aria-labelledby': labelId }
              : {}),
            ...(hint || note || suffix
              ? {
                  'aria-describedby': [
                    child.props['aria-describedby'],
                    suffix && suffixId,
                    hint && hintId,
                    note && noteId,
                  ]
                    .filter(Boolean)
                    .join(' '),
                }
              : {}),
            ...(required && !child.props.required ? { 'aria-required': true } : {}),
          }),
        )
      : child,
  )
  return (
    <label className="field">
      <span className="field__heading">
        <span className="field__label" id={labelId}>
          {label}
        </span>
        {marked && (
          <span className="field__required" aria-hidden="true">
            *
          </span>
        )}
      </span>
      {control}
      {note && (
        <span className="field__note" id={noteId}>
          {note}
        </span>
      )}
      {hint && (
        <span className="field__hint" id={hintId}>
          {hint}
        </span>
      )}
    </label>
  )
}

/** Places a button beside fields, on the line of their controls. */
export function FieldAction({ children }: { children: ReactNode }) {
  return (
    <div className="field">
      <span className="field__heading" aria-hidden="true">
        <span className="field__label">&nbsp;</span>
      </span>
      {children}
    </div>
  )
}

export interface TableColumn<T> {
  id: string
  label: string
  /** Leaves the column out on a phone. Another cell then says the same, in an element `narrow-only`. */
  wideOnly?: boolean
  render: (item: T) => ReactNode
}

export function DataTable<T>({
  label,
  items,
  columns,
  itemKey,
  selectedKey,
  rowTestId,
}: {
  label: string
  items: readonly T[]
  columns: readonly TableColumn<T>[]
  itemKey: (item: T) => string
  selectedKey?: string | null
  rowTestId?: (item: T) => string
}) {
  return (
    <div className="ui-table-scroll" tabIndex={0} role="region" aria-label={label}>
      <table className="ui-table">
        <caption className="visually-hidden">{label}</caption>
        <thead>
          <tr>
            {columns.map((column) => (
              <th scope="col" key={column.id} className={column.wideOnly ? 'wide-only' : undefined}>
                {column.label}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {items.map((item) => (
            <tr
              key={itemKey(item)}
              data-testid={rowTestId?.(item)}
              className={itemKey(item) === selectedKey ? 'is-selected' : ''}
            >
              {columns.map((column) => (
                <td key={column.id} className={column.wideOnly ? 'wide-only' : undefined}>
                  {column.render(item)}
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

export function ConfirmationDialog({
  title,
  children,
  confirmLabel,
  confirmVariant = 'danger',
  cancelLabel = 'Cancel',
  busy = false,
  confirmDisabled = false,
  failure,
  onCancel,
  onConfirm,
}: {
  title: string
  children: ReactNode
  confirmLabel: string
  /** `primary` for an action that destroys nothing. */
  confirmVariant?: 'primary' | 'danger'
  /** What leaves the dialog when there is nothing to cancel, such as "Close". */
  cancelLabel?: string
  busy?: boolean
  confirmDisabled?: boolean
  /** Why the action was refused. Nothing behind an open question can be read, so do not show it there. */
  failure?: string | null
  onCancel: () => void
  onConfirm: () => void
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  const cancel = useRef<HTMLButtonElement>(null)
  const titleId = useId()
  // Hidden with its section while nothing runs, the question is canceled. While a request runs it only closes: its owner
  // stays, and the question is shown again with the section, also with a refusal that came meanwhile.
  const onHidden = () => {
    if (!busy) onCancel()
  }
  useModalDialog(dialog, onHidden, cancel)
  useEffect(() => {
    // A button that is disabled while the action runs loses the focus, and the next Tab would leave the page.
    if (!busy && !dialog.current!.contains(document.activeElement)) cancel.current?.focus()
  }, [busy])
  return (
    <dialog
      className="ui-dialog"
      ref={dialog}
      aria-labelledby={titleId}
      onCancel={(event) => {
        event.preventDefault()
        if (!busy) onCancel()
      }}
    >
      <h2 id={titleId}>{title}</h2>
      <div>
        {children}
        {failure && <Notice tone="error">{failure}</Notice>}
      </div>
      <div className="ui-dialog__actions">
        <button className="button" ref={cancel} disabled={busy} onClick={onCancel} type="button">
          {cancelLabel}
        </button>
        <Button variant={confirmVariant} disabled={busy || confirmDisabled} onClick={onConfirm}>
          {busy ? 'Working…' : confirmLabel}
        </Button>
      </div>
    </dialog>
  )
}
