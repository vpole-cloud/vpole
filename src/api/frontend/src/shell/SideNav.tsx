// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'
import { LogoMark } from '../ui/Logo'
import { navigationGroups, type AppServices, type AppView } from './contracts'
import { shellPart } from './introductionSteps'

/** The entries of one group; a view within another one has none. */
const entriesOf = (views: readonly AppView[], group: string) =>
  views.flatMap(({ id, label, navigation }) =>
    'group' in navigation && navigation.group === group
      ? [{ id, label, Icon: navigation.icon }]
      : [],
  )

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
  const currentId =
    current && ('within' in current.navigation ? current.navigation.within : current.id)
  return (
    <div className="side-nav" {...shellPart('menu')}>
      <a className="side-nav__brand" href="/">
        <LogoMark />
        <span className="side-nav__title">vPole</span>
      </a>
      {tenantMenu}
      <nav className="side-nav__menu" aria-label="Primary" {...shellPart('navigation')}>
        {navigationGroups.map((group) => {
          const items = entriesOf(views, group)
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
                {items.map(({ id, label, Icon }) => (
                  <li key={id}>
                    <a
                      className={`side-nav__item${id === currentId ? ' is-active' : ''}`}
                      aria-current={id === currentId ? 'page' : undefined}
                      href={href(id)}
                      {...shellPart(`view-${id}`)}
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
