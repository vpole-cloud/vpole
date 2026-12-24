// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'
import { navigationGroups, type AppServices, type AppView } from './contracts'

/** The tenant menu and the grouped links to every view the user can open. */
export function SideNav({
  views,
  current,
  href,
  tenantMenu,
}: {
  views: readonly AppView[]
  current?: AppView
  href: AppServices['navigation']['href']
  tenantMenu: ReactNode
}) {
  const labels = useId()
  return (
    <div className="side-nav">
      <a className="side-nav__brand" href="/">
        <span className="side-nav__brand-mark" aria-hidden="true">
          P
        </span>
        <span className="side-nav__title">Pole</span>
      </a>
      {tenantMenu}
      <nav className="side-nav__menu" aria-label="Primary">
        {navigationGroups.map((group) => {
          const items = views.filter((view) => view.navigation.group === group)
          if (!items.length) return null
          const labelId = `${labels}-${group}`
          return (
            <div key={group} className="side-nav__group">
              {group !== 'General' && (
                <p className="side-nav__label" id={labelId}>
                  {group}
                </p>
              )}
              <ul aria-labelledby={group === 'General' ? undefined : labelId}>
                {items.map(({ id, label, navigation: { icon: Icon } }) => (
                  <li key={id}>
                    <a
                      className={`side-nav__item${id === current?.id ? ' is-active' : ''}`}
                      aria-current={id === current?.id ? 'page' : undefined}
                      href={href(id)}
                    >
                      <Icon />
                      {label}
                    </a>
                  </li>
                ))}
              </ul>
            </div>
          )
        })}
      </nav>
    </div>
  )
}
