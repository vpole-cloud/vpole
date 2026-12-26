// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { StatusBadge } from '../../ui/components'
import { AttentionIcon, CheckIcon, UpdatingIcon } from '../../ui/icons'
import {
  connectionStates,
  tileColor,
  type GroupConnection,
  type GroupItem,
  type GroupMapModel,
  type MapTile,
  type TileColor,
} from './mapModel'

const icons: Record<TileColor, typeof CheckIcon | null> = {
  ready: CheckIcon,
  updating: UpdatingIcon,
  attention: AttentionIcon,
  plain: null,
}

/**
 * The resources of a group as tiles and their connections as lines. The lines are decoration: every tile
 * says in words what it uses, and the list beside the map names every connection.
 */
export function GroupMap({
  map,
  items,
  connections,
}: {
  map: GroupMapModel
  items: readonly GroupItem[]
  connections: readonly GroupConnection[]
}) {
  const [current, setCurrent] = useState<string | null>(null)
  const nameOf = (key: string) => items.find((item) => item.key === key)?.name
  const column = (tiles: MapTile[], label: string, className = 'group-map__column') => (
    <ul className={className} aria-label={label}>
      {tiles.map(({ item, leftOut }) => {
        const color = item.otherGroup ? 'other' : tileColor(item)
        const Icon = color === 'other' ? null : icons[color]
        const uses = connections.filter(({ from }) => from === item.key)
        const content = (
          <>
            <strong title={item.name}>{item.name}</strong>
            <span className="group-map__kind">{item.kind}</span>
            <span className="group-map__state">
              {item.otherGroup ? (
                <>In {item.otherGroup}</>
              ) : (
                <>
                  {Icon && <Icon />}
                  {item.status?.label ?? 'State not known'}
                </>
              )}
              {leftOut > 0 && (
                <small>
                  +{leftOut} connection{leftOut === 1 ? '' : 's'}
                </small>
              )}
            </span>
            {uses.length > 0 && (
              <span className="visually-hidden">
                . Uses{' '}
                {uses
                  .map(
                    ({ to, state }) =>
                      `${nameOf(to)}${state === 'failed' ? ', which it cannot reach' : state === 'pending' ? ', a connection that is still being opened' : ''}`,
                  )
                  .join('; ')}
              </span>
            )}
          </>
        )
        const events = {
          onPointerEnter: () => setCurrent(item.key),
          onPointerLeave: () => setCurrent(null),
          onFocus: () => setCurrent(item.key),
          onBlur: () => setCurrent(null),
        }
        const className = `group-map__tile group-map__tile--${color}`
        return (
          <li key={item.key}>
            {item.href ? (
              <a className={className} href={item.href} {...events}>
                {content}
              </a>
            ) : (
              <span className={className} {...events}>
                {content}
              </span>
            )}
          </li>
        )
      })}
    </ul>
  )
  const middle = (row: number) => row + 0.5
  return (
    <div className="group-map">
      {map.rows > 0 && (
        <div className="group-map__connected">
          {column(map.left, 'Applications')}
          <div className="group-map__lines" aria-hidden="true">
            <svg viewBox={`0 0 100 ${map.rows}`} preserveAspectRatio="none">
              {map.lines.map(({ connection, from, to }) => {
                const start = from.side === 'left' ? 0 : 100
                const end = to.side === 'left' ? 0 : 100
                // A line between two tiles of one column leaves it and comes back.
                const bend = start === end ? Math.abs(start - 55) : 50
                const state =
                  current && current !== connection.from && current !== connection.to
                    ? 'is-quiet'
                    : ''
                return (
                  <path
                    key={connection.id}
                    className={`group-map__line group-map__line--${connection.state} ${state}`}
                    d={`M${start} ${middle(from.row)}C${bend} ${middle(from.row)} ${bend} ${middle(to.row)} ${end} ${middle(to.row)}`}
                  />
                )
              })}
            </svg>
            {/* Which of the two tiles in one column is used by the other. */}
            {map.lines
              .filter(({ from, to }) => from.side === to.side)
              .map(({ connection, to }) => (
                <span
                  key={connection.id}
                  className="group-map__end"
                  style={{
                    left: to.side === 'left' ? 0 : '100%',
                    top: `${(100 * middle(to.row)) / map.rows}%`,
                  }}
                />
              ))}
          </div>
          {column(map.right, 'What they use')}
        </div>
      )}
      {map.loose.length > 0 && (
        <>
          {map.rows > 0 && <p className="group-map__label">Not connected</p>}
          {column(map.loose, 'Not connected', 'group-map__loose')}
        </>
      )}
    </div>
  )
}

export function ConnectionState({ state }: Pick<GroupConnection, 'state'>) {
  const { label, tone } = connectionStates[state]
  return <StatusBadge tone={tone}>{label}</StatusBadge>
}
