// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Button, DataTable, Notice } from '../../ui/components'
import { AttentionIcon } from '../../ui/icons'
import { ResourceList } from '../../ui/ResourceList'
import { listState, seesSomeGroups } from '../../ui/listState'
import { ConnectionState, GroupMap } from './GroupMap'
import { tileColor, type GroupConnection } from './mapModel'
import { NewResourceMenu } from './NewResourceMenu'
import { groupResources, resourceGroupList } from './listKind'
import { overviewLimit, type GroupContents, type Problem } from './useGroupContents'

const shownProblems = 4
const shownOthers = 5
const shownConnections = 20

export function GroupOverview({
  groupId,
  contents,
  resourcesHref,
}: {
  groupId: string
  contents: GroupContents
  resourcesHref: string
}) {
  const { resources, connections, states, onMap, others, links, problems, total, map } = contents
  const state = listState(resources, contents.items.length)
  if (state !== 'rows')
    return (
      <ResourceList
        kind={groupResources(groupId)}
        state={state}
        read={resources}
        create={{ menu: <NewResourceMenu groupId={groupId} /> }}
      >
        {null}
      </ResourceList>
    )
  // One that could not be stopped counts with those that need attention, as in the list of problems.
  const isDeleted = (item: (typeof onMap)[number]) =>
    Boolean(item.deleted) && tileColor(item) !== 'attention'
  const count = (color: ReturnType<typeof tileColor>) =>
    onMap.filter((item) => !item.otherGroup && !isDeleted(item) && tileColor(item) === color).length
  const deleted = onMap.filter(isDeleted).length
  const own = onMap.filter((item) => !item.otherGroup).length
  return (
    <>
      {resources.failure && (
        <Notice tone="error">
          {resources.failure} The states may be out of date.{' '}
          <Button onClick={() => void resources.refresh()}>Try again</Button>
        </Notice>
      )}
      {connections.failure && (
        <Notice tone="error">
          The connections could not be loaded, so the map may lack lines.{' '}
          <Button onClick={() => void connections.refresh()}>Try again</Button>
        </Notice>
      )}
      {states.read.failure && (
        <Notice tone="error">
          It is not known which resources are ready. “Deployed” says only that the configuration was
          applied. <Button onClick={() => void states.read.refresh()}>Try again</Button>
        </Notice>
      )}
      {onMap.length > 0 && (
        <MapPanel
          contents={contents}
          links={links}
          summary={
            map.shown < onMap.length ? (
              <>
                <strong>
                  {own} resources: {count('attention')} need attention, {count('updating')}{' '}
                  updating, {count('ready')} ready
                  {count('plain') > 0 && `, ${count('plain')} not checked`}
                  {deleted > 0 && `, ${deleted} deleted`}.
                </strong>{' '}
                The map shows {map.shown}: first those that need attention, then those with the most
                connections. <a href={resourcesHref}>See all resources</a>
              </>
            ) : null
          }
        />
      )}
      {total > overviewLimit && (
        <Notice>
          The map and its totals cover {overviewLimit} of {total} resources. Another one may need
          attention. <a href={resourcesHref}>See all resources</a>
        </Notice>
      )}
      <div className="group-columns">
        {problems.length > 0 && <Attention problems={problems} />}
        {others.length > 0 && (
          <section className="panel" aria-labelledby="also-in-group">
            <h2 className="panel__title" id="also-in-group">
              Also in this group
            </h2>
            <ul className="group-others">
              {others.slice(0, shownOthers).map((item) => (
                <li key={item.key}>
                  {item.href ? <a href={item.href}>{item.name}</a> : <span>{item.name}</span>}
                  <small>{item.kind}</small>
                </li>
              ))}
            </ul>
            {others.length > shownOthers && (
              <a href={resourcesHref}>{others.length - shownOthers} more in Resources</a>
            )}
          </section>
        )}
      </div>
    </>
  )
}

/** Says when the connections shown, and every count of them, are not all that exist. */
export function ConnectionCoverage({ contents }: { contents: GroupContents }) {
  const { tenant } = useAppServices()
  const read = contents.connections.resource
  if (!read) return null
  const partial = contents.connectionTotal > read.items.length
  const hidden = seesSomeGroups(tenant, resourceGroupList)
  if (!partial && !hidden) return null
  return (
    <p>
      {partial &&
        `The counts cover ${read.items.length} of ${contents.connectionTotal} connections. `}
      {hidden && 'Connections with groups that you cannot see are not shown or counted.'}
    </p>
  )
}

function MapPanel({
  contents,
  links,
  summary,
}: {
  contents: GroupContents
  links: readonly GroupConnection[]
  summary: React.ReactNode
}) {
  const [view, setView] = useState<'map' | 'list'>('map')
  return (
    <section className="group-map-panel" aria-label="How the resources use each other">
      {view === 'map' ? (
        <GroupMap map={contents.map} items={contents.onMap} connections={links} />
      ) : (
        <ConnectionList contents={contents} links={links} />
      )}
      <div className="group-map-panel__footer">
        <div>
          {summary && <p>{summary}</p>}
          <p>
            {!links.length && contents.connections.resource
              ? contents.suspendedConnections
                ? 'All connections are suspended, because a resource that they lead to or from is deleted. Its restore opens them again.'
                : 'No connections yet. A service gets one on its page.'
              : view === 'map' && (
                  <>
                    A line leads from a service to what it uses. A dashed line does not work.
                    {links.some(({ state }) => state === 'pending') &&
                      ' A dotted line is still being opened.'}
                  </>
                )}
          </p>
          <ConnectionCoverage contents={contents} />
        </div>
        {links.length > 0 && (
          <div className="segmented-control" role="group" aria-label="Show connections as">
            {(['map', 'list'] as const).map((value) => (
              <button
                key={value}
                type="button"
                aria-pressed={view === value}
                className={view === value ? 'is-active' : ''}
                onClick={() => setView(value)}
              >
                {value === 'map' ? 'Map' : 'List'}
              </button>
            ))}
          </div>
        )}
      </div>
    </section>
  )
}

function ConnectionList({
  contents: { onMap },
  links,
}: {
  contents: GroupContents
  links: readonly GroupConnection[]
}) {
  const [all, setAll] = useState(false)
  const end = (key: string) => {
    const item = onMap.find((candidate) => candidate.key === key)
    if (!item) return 'A resource'
    return (
      <>
        {item.href ? <a href={item.href}>{item.name}</a> : item.name}
        <small>{item.otherGroup ? `${item.kind} in ${item.otherGroup}` : item.kind}</small>
      </>
    )
  }
  // What does not work comes first.
  const sorted = [...links].sort(
    (one, other) => Number(other.state === 'failed') - Number(one.state === 'failed'),
  )
  return (
    <>
      <DataTable
        label="Connections of this group"
        items={all ? sorted : sorted.slice(0, shownConnections)}
        itemKey={(link) => link.id}
        columns={[
          { id: 'from', label: 'Resource', render: (link) => end(link.from) },
          { id: 'to', label: 'Uses', render: (link) => end(link.to) },
          {
            id: 'state',
            label: 'Connection',
            render: (link) => <ConnectionState state={link.state} />,
          },
        ]}
      />
      {!all && links.length > shownConnections && (
        <Button onClick={() => setAll(true)}>Show all {links.length} connections</Button>
      )}
    </>
  )
}

function Attention({ problems }: { problems: readonly Problem[] }) {
  const [all, setAll] = useState(false)
  return (
    <section className="group-attention" aria-label="Needs attention">
      <ul>
        {(all ? problems : problems.slice(0, shownProblems)).map((problem) => (
          <li key={problem.key}>
            <AttentionIcon />
            <div>
              <h2>{problem.title}</h2>
              <p>{problem.text}</p>
            </div>
            {problem.action && (
              <a className="button" href={problem.action.href}>
                {problem.action.label}
              </a>
            )}
          </li>
        ))}
      </ul>
      {!all && problems.length > shownProblems && (
        <Button onClick={() => setAll(true)}>Show all {problems.length} problems</Button>
      )}
    </section>
  )
}
