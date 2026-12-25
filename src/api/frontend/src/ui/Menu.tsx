// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { CheckIcon } from './icons'

export interface MenuItem {
  id: string
  label: string
  detail?: string
  /** Set on every item of a choice; exactly one of them is true. */
  checked?: boolean
  /** The action cannot be undone. */
  danger?: boolean
  onSelect: () => void
}
export interface MenuGroup {
  label?: string
  items: readonly MenuItem[]
}

/** A button that opens a menu of choices and actions. Links belong in navigation, not here. */
export function Menu({
  label,
  className = '',
  trigger,
  heading,
  groups,
  disabled = false,
}: {
  /** The accessible name of the button and the menu. */
  label: string
  className?: string
  trigger: ReactNode
  heading?: ReactNode
  groups: readonly MenuGroup[]
  disabled?: boolean
}) {
  const [open, setOpen] = useState(false)
  const root = useRef<HTMLDivElement>(null)
  const button = useRef<HTMLButtonElement>(null)
  const menuId = useId()
  const items = () => [
    ...root.current!.querySelectorAll<HTMLButtonElement>('[role^="menuitem"]:not(:disabled)'),
  ]
  const close = () => {
    setOpen(false)
    button.current?.focus()
  }
  useEffect(() => {
    if (!open) return
    const options = root.current!.querySelectorAll<HTMLButtonElement>('[role^="menuitem"]')
    const checked = root.current!.querySelector<HTMLButtonElement>('[aria-checked="true"]')
    ;(checked ?? options[0])?.focus()
    const outside = (event: Event) => {
      if (!root.current?.contains(event.target as Node)) setOpen(false)
    }
    document.addEventListener('pointerdown', outside)
    document.addEventListener('focusin', outside)
    return () => {
      document.removeEventListener('pointerdown', outside)
      document.removeEventListener('focusin', outside)
    }
  }, [open])
  const onKeyDown = (event: KeyboardEvent) => {
    if (!open) return
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      close()
      return
    }
    const all = items()
    const index = all.indexOf(document.activeElement as HTMLButtonElement)
    const next =
      event.key === 'ArrowDown'
        ? (index + 1) % all.length
        : event.key === 'ArrowUp'
          ? (index + all.length - 1) % all.length
          : event.key === 'Home'
            ? 0
            : event.key === 'End'
              ? all.length - 1
              : undefined
    if (next === undefined) return
    event.preventDefault()
    all[next]?.focus()
  }
  return (
    <div className={`ui-menu ${className}`} ref={root} onKeyDown={onKeyDown}>
      <button
        ref={button}
        type="button"
        className="ui-menu__button"
        aria-label={label}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        disabled={disabled}
        onClick={() => setOpen((current) => !current)}
      >
        {trigger}
      </button>
      {open && (
        <div className="ui-menu__popup">
          {heading && <div className="ui-menu__heading">{heading}</div>}
          <div id={menuId} role="menu" aria-label={label}>
            {groups.map((group, index) => (
              <div
                key={group.label ?? index}
                role="group"
                aria-label={group.label}
                className="ui-menu__group"
              >
                {group.label && (
                  <p className="ui-menu__label" aria-hidden="true">
                    {group.label}
                  </p>
                )}
                {group.items.map((item) => (
                  <button
                    key={item.id}
                    type="button"
                    role={item.checked === undefined ? 'menuitem' : 'menuitemradio'}
                    aria-checked={item.checked}
                    tabIndex={-1}
                    className={`ui-menu__item${item.danger ? ' ui-menu__item--danger' : ''}`}
                    data-item-id={item.id}
                    onClick={() => {
                      close()
                      item.onSelect()
                    }}
                  >
                    <span>
                      {item.label}
                      {item.detail && <small>{item.detail}</small>}
                    </span>
                    {item.checked && <CheckIcon />}
                  </button>
                ))}
              </div>
            ))}
          </div>
        </div>
      )}
    </div>
  )
}
