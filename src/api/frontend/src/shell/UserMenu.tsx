// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { ChevronIcon } from '../ui/icons'
import { Menu } from '../ui/Menu'
import type { AppServices, Theme } from './contracts'

const themes: readonly { id: Theme; label: string }[] = [
  { id: 'light', label: 'Light' },
  { id: 'dark', label: 'Dark' },
]

export function UserMenu({
  auth,
  theme,
  onSignOut,
}: {
  auth: AppServices['auth']
  theme: AppServices['theme']
  onSignOut: () => void
}) {
  const name = auth.userName ?? 'Signed-in user'
  return (
    <Menu
      className="user-menu"
      label={`User menu: ${name}`}
      trigger={
        <>
          <span className="user-menu__mark" aria-hidden="true">
            {name.slice(0, 1).toUpperCase()}
          </span>
          <span className="user-menu__name">{name}</span>
          <ChevronIcon />
        </>
      }
      heading={
        <>
          <strong>{name}</strong>
          {auth.isPlatformAdmin && <small>Platform administrator</small>}
        </>
      }
      groups={[
        {
          label: 'Theme',
          items: themes.map(({ id, label }) => ({
            id,
            label,
            checked: theme.value === id,
            onSelect: () => theme.set(id),
          })),
        },
        { items: [{ id: 'sign-out', label: 'Sign out', onSelect: onSignOut }] },
      ]}
    />
  )
}
