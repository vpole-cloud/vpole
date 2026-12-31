// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, type ReactNode } from 'react'
import { LogoMark } from '../ui/Logo'
import type { AppServices, AppView, NavigationGroup } from './contracts'
import { shellPart } from './introductionSteps'

/** The entries of one group; a view within another one has none. */
const entriesOf = (views: readonly AppView[], group: string) =>
  views.flatMap(({ id, label, navigation }) =>
    'group' in navigation && navigation.group === group
      ? [{ id, label, Icon: navigation.icon }]
      : [],
  )

/** The menu of a tenant or of the administration area: grouped links to every view the user can open. */
export function SideNav({
  views,
  groups,
  current,
  href,
  place,
  back,
  footer,
}: {
  views: readonly AppView[]
  groups: readonly NavigationGroup[]
  current?: AppView
  href: AppServices['navigation']['href']
  /** Says where the reader is: the tenant menu, or the name of the area. */
  place: ReactNode
  /** The way from the area to the tenant, for a reader who has one. */
  back?: { href: string; tenant: string }
  /** Stays at the bottom, also when the entries above it scroll. */
  footer?: ReactNode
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
      {place}
      <nav className="side-nav__menu" aria-label="Primary" {...shellPart('navigation')}>
        {back && (
          <a className="side-nav__item" href={back.href}>
            <span>
              <span aria-hidden="true">← </span>Back to {back.tenant}
            </span>
          </a>
        )}
        {groups.map((group) => {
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
        {footer && <div className="side-nav__footer">{footer}</div>}
      </nav>
    </div>
  )
}

/** Names the administration area where the tenant menu stands otherwise. */
export const AdministrationPlace = () => (
  <p className="side-nav__area">
    <strong>Administration</strong>
    <small>For the whole installation</small>
  </p>
)
