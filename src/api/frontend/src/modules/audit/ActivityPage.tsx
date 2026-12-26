// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import type { ListKind } from '../../ui/listState'
import { PageHeader } from '../../ui/ResourcePage'
import { ActivityFilters } from './ActivityFilters'
import { ActivityList } from './ActivityList'
import { inSentence, recordMeaning } from './labels'
import { activityQuery, apiFilter, readActivity, whoValue, type ActivityAddress } from './filters'
import { peopleIn, personNames, type People } from './people'
import { useActivityRecords, useWords, type ListedRecord } from './useActivity'
import type { AuditPageResult, TenantAuditFilter } from './types'

const actions: ListKind = {
  one: 'action',
  many: 'actions',
  purpose: 'What people, Git and vPole do appears here.',
}

/** The choices of "Who" beside people, and how the message about an empty result names them. */
const otherActors = {
  automation: { label: 'GitOps and builds', haveNot: 'GitOps and builds have not' },
  credential: { label: 'Tokens', haveNot: 'Tokens have not' },
  system: { label: 'vPole', haveNot: 'vPole itself has not' },
} as const
export type OtherActor = keyof typeof otherActors

/** The records of a tenant or of the installation, with filters that live in the address. */
export function ActivityPage({
  title,
  label,
  queryKey,
  load,
  people,
  actors,
  resourceTypes,
  stranger,
  deniedMessage,
}: {
  title: string
  label: string
  queryKey: readonly unknown[]
  load: (
    filter: TenantAuditFilter,
    after: string | undefined,
    signal: AbortSignal,
  ) => Promise<AuditPageResult<ListedRecord>>
  people: People
  /** The actors beside people that this history has. */
  actors: readonly OtherActor[]
  resourceTypes: readonly { id: string; label: string }[]
  /** A person of the address who is not among `people` and has no record on the page. */
  stranger: string
  deniedMessage: string
}) {
  const { navigation } = useAppServices()
  const { after, ...filters } = readActivity(
    navigation.search,
    resourceTypes.map(({ id }) => id),
  )
  const filtered = Boolean(filters.who || filters.resource || filters.when)
  // The start of "the last 7 days" stays while its pages are open: with another one on every render each
  // read would ask a new question, and the pages would not follow each other.
  const chosen = JSON.stringify(filters.when ?? null)
  const now = useNow()
  const [opened, setOpened] = useState({ chosen, at: now })
  if (opened.chosen !== chosen) setOpened({ chosen, at: now })
  const filter = apiFilter(filters, opened.at)

  const query = useActivityRecords({
    queryKey: [...queryKey, filter],
    cursor: after.at(-1),
    load: (cursor, signal) => load(filter, cursor, signal),
  })
  const records = query.resource?.kind === 'page' ? query.resource.page.items : []
  const words = useWords(people, records)

  const open = (address: Partial<ActivityAddress>) => navigation.setSearch(activityQuery(address))
  const { who } = filters
  const { choices, others, unknown } = whoChoices(who, people, records, actors, stranger)
  const names = personNames({ ...people, items: choices }, records)
  const persons = choices
    .map((person) => ({
      ...person,
      name: person.userId === unknown ? stranger : names.person(person),
    }))
    .sort((a, b) => a.name.localeCompare(b.name))
  const actor = persons.find(({ userId }) => who?.kind === 'User' && userId === who.id)?.name
  const type = resourceTypes.find(({ id }) => id === filters.resource)?.label
  return (
    <div className="page">
      <PageHeader title={title}>{recordMeaning}</PageHeader>
      <ActivityFilters
        filters={filters}
        onChange={open}
        people={persons}
        others={others}
        resourceTypes={resourceTypes}
      />
      <ActivityList
        label={label}
        kind={actions}
        query={query}
        words={words}
        cursors={after}
        onCursors={(cursors) => open({ ...filters, after: cursors })}
        onlyBy={(person) =>
          whoValue(person) === whoValue(who)
            ? undefined
            : `${navigation.href(navigation.viewId)}?${activityQuery({ who: person })}`
        }
        deniedMessage={deniedMessage}
        noMatch={nothingFound(filters, actor, type)}
        onClearFilters={filtered ? () => open({}) : undefined}
      />
    </div>
  )
}

/** The choices of "Who". What the address names is always one of them, also when nobody knows it. */
function whoChoices(
  who: ActivityAddress['who'],
  people: People,
  records: readonly ListedRecord[],
  actors: readonly OtherActor[],
  stranger: string,
) {
  const choices = [...people.items]
  for (const person of peopleIn(records))
    if (!choices.some(({ userId }) => userId === person.userId)) choices.push(person)
  const others: { value: string; label: string }[] = actors.map((kind) => ({
    value: kind,
    label: otherActors[kind].label,
  }))
  const value = whoValue(who)
  let unknown: string | undefined
  if (who?.kind === 'User' && !choices.some(({ userId }) => userId === who.id)) {
    unknown = who.id!
    choices.push({ userId: unknown, email: '' })
  } else if (who && who.kind !== 'User' && !others.some((choice) => choice.value === value)) {
    const actor = records[0]?.actor
    others.push({
      value,
      label:
        who.kind === 'Credential'
          ? actor?.kind === 'Credential'
            ? `Token ${actor.name}`
            : 'One token'
          : who.kind === 'Automation'
            ? 'One source'
            : stranger,
    })
  }
  return { choices, others, unknown }
}

/** "vPole itself has not changed PostgreSQL in the last 7 days." */
function nothingFound(
  { who, when }: Omit<ActivityAddress, 'after'>,
  person?: string,
  type?: string,
) {
  const other = who && who.kind !== 'User' && !who.id ? who.kind.toLowerCase() : ''
  const actor = person
    ? `${person} has not`
    : Object.hasOwn(otherActors, other)
      ? otherActors[other as OtherActor].haveNot
      : who
        ? 'This source or token has not'
        : 'Nobody has'
  const day = (value: string) =>
    new Date(`${value}T00:00`).toLocaleDateString('en-GB', {
      day: 'numeric',
      month: 'long',
      year: 'numeric',
    })
  const period = !when
    ? ''
    : 'period' in when
      ? when.period === '24h'
        ? ' in the last 24 hours'
        : ' in the last 7 days'
      : [when.from && ` since ${day(when.from)}`, when.to && ` until ${day(when.to)}`]
          .filter(Boolean)
          .join('')
  return `${actor} changed ${type ? inSentence(type) : 'anything'}${period}.`
}
