// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState, type ReactNode } from 'react'
import type { DeletionPlan, PlannedDeletion, PlannedResource } from '../../data/deletionPlan'
import { useNow } from '../../hooks/useNow'
import { useAppServices } from '../../shell/AppContext'
import { Button, Notice, StatusBadge } from '../components'
import {
  blockerAction,
  blockerText,
  dayText,
  disconnectionNotes,
  disconnectionText,
  listed,
  momentText,
} from './deletionTexts'
import { partsText, sameResource } from './deletionTexts'
import './deletion.css'

const shownAtFirst = 6

/** The parts of a deletion plan, the same for every kind of resource. A part without content is left out. */
export function DeletionPlanParts({
  plan,
  previous,
}: {
  plan: DeletionPlan
  /** The plan that the user saw before this one, when it went out of date. What is new gets a mark. */
  previous?: DeletionPlan | null
}) {
  // A long list is cut, and what has data must not disappear there.
  const chosen = plan.deletions
    .filter(({ needs }) => !needs)
    .sort((one, other) => Number(other.data === 'Kept') - Number(one.data === 'Kept'))
  const notes = disconnectionNotes(plan.disconnections.visible)
  const dependent = plan.deletions.filter(({ needs }) => needs)
  const { visible, hiddenCount } = plan.disconnections
  const isNew = (
    known: readonly { resource: PlannedResource }[] | undefined,
    item: PlannedResource,
  ) => known !== undefined && !known.some(({ resource }) => sameResource(resource, item))
  return (
    <div className="deletion-plan">
      {plan.blockers.length > 0 && (
        <Part title="Solve this first">
          <Notice tone="error">
            <ul className="deletion-blockers">
              {plan.blockers.map((blocker) => (
                <li key={`${blocker.code}:${blocker.resource.resourceId}`}>
                  {blockerText(blocker)}{' '}
                  {blocker.at && (
                    <ResourceHref resource={blocker.at}>
                      {blockerAction(blocker.code, blocker.at.name)}
                    </ResourceHref>
                  )}
                </li>
              ))}
            </ul>
          </Notice>
        </Part>
      )}
      <Part title="Deleted">
        <Resources
          within={plan.resource.name}
          items={chosen.map((item) => ({
            resource: item.resource,
            text: item.parts.length > 0 && `With ${partsText(item.parts)}`,
            isNew: isNew(previous?.deletions, item.resource),
          }))}
        />
      </Part>
      {dependent.length > 0 && (
        <Part
          title="Also deleted"
          hint={`${listed(dependent.map(({ resource }) => resource.name))} cannot exist without ${listed([...new Set(dependent.map(({ needs }) => needs!.name))])}.`}
        >
          <Resources
            items={dependent.map((item) => ({
              resource: item.resource,
              text: `Keeps its metadata in ${item.needs!.name}${item.parts.length ? `. With ${partsText(item.parts)}` : ''}`,
              isNew: isNew(previous?.deletions, item.resource),
            }))}
          />
        </Part>
      )}
      {plan.alreadyDeleted.length > 0 && (
        <Part title="Already deleted" hint="Kept until its own date, which does not change.">
          <Resources
            items={plan.alreadyDeleted.map((item) => ({
              resource: item.resource,
              text: `Kept until ${dayText(item.keptUntilUtc)}. Can be restored only after ${item.needs.name}`,
              isNew: isNew(previous?.alreadyDeleted, item.resource),
            }))}
          />
        </Part>
      )}
      {visible.length + hiddenCount > 0 && (
        <Part title="Disconnected" hint="These stay, but lose what they use.">
          <Resources
            items={visible.map((item) => ({
              resource: item.resource,
              text: disconnectionText(item),
              isNew: isNew(previous?.disconnections.visible, item.resource),
            }))}
          />
          {hiddenCount > 0 && (
            <p>
              {visible.length > 0 && 'And '}
              <strong>
                {hiddenCount} {hiddenCount === 1 ? 'resource' : 'resources'}
              </strong>{' '}
              in groups that you cannot see. Tell the people who run them.
            </p>
          )}
          {notes.length > 0 && (
            <ul className="deletion-notes">
              {notes.map((note) => (
                <li key={note}>{note}</li>
              ))}
            </ul>
          )}
        </Part>
      )}
      {visible.length + hiddenCount === 0 && (
        <Part title="Disconnected">
          <p>Nothing else uses it.</p>
        </Part>
      )}
      <DataPart plan={plan} />
    </div>
  )
}

function DataPart({ plan }: { plan: DeletionPlan }) {
  const now = useNow()
  const of = (data: PlannedDeletion['data']) => plan.deletions.filter((item) => item.data === data)
  const kept = of('Kept')
  const erased = of('Erased')
  if (!kept.length && !erased.length)
    return (
      <Part title="Data">
        <p>It keeps no data of its own. It cannot be restored, only created again.</p>
      </Part>
    )
  const onlySecrets = erased.every(({ resource }) => resource.resourceType === 'pole/secret')
  const names = (items: readonly PlannedDeletion[]) =>
    items.length > 3
      ? `${items.length} resources`
      : listed(items.map(({ resource }) => resource.name))
  const until = dayText(now + plan.keptForDays * 86_400_000)
  const later = kept.filter(({ needs }) => needs)
  const unprotected = plan.deletions.filter(({ lastBackup }) => lastBackup === 'None')
  return (
    <Part title="Data">
      {kept.length > 0 && (
        <p>
          The data of {names(kept)} is kept for {plan.keptForDays} days. You can restore{' '}
          {kept.length === 1 ? 'it' : 'them'} until <strong>{until}</strong>; then the data is
          erased. Until then the disks count toward your storage limit.
        </p>
      )}
      {later.map(({ resource, needs }) => (
        <p key={resource.resourceId}>
          Restore {needs!.name} first: {resource.name} cannot be restored without it.
        </p>
      ))}
      {erased.length > 0 && (
        <p>
          The {onlySecrets ? 'values' : 'data'} of {names(erased)} {onlySecrets ? 'are' : 'is'}{' '}
          erased at once and cannot be restored.
        </p>
      )}
      {plan.deletions.map(
        ({ resource, lastBackup }) =>
          lastBackup &&
          lastBackup !== 'None' && (
            <p key={resource.resourceId}>
              Last backup of {resource.name}:{' '}
              <strong>{momentText(lastBackup.completedAtUtc)}</strong>, in{' '}
              <ResourceHref
                resource={{ resourceType: 'pole/backup-destination', ...lastBackup.storage }}
              >
                {lastBackup.storage.name}
              </ResourceHref>
              . Its copies stay.
            </p>
          ),
      )}
      {unprotected.length > 0 && (
        <Notice tone="warning" announce={false}>
          {names(unprotected)} {unprotected.length === 1 ? 'has' : 'have'} no backup.{' '}
          {kept.length ? `After ${until}` : 'After the deletion'} nothing can bring the data back.
        </Notice>
      )}
    </Part>
  )
}

const Part = ({ title, hint, children }: { title: string; hint?: string; children: ReactNode }) => (
  <section className="deletion-part" aria-label={title}>
    <h3>{title}</h3>
    {hint && <p className="deletion-part__hint">{hint}</p>}
    {children}
  </section>
)

function Resources({
  items,
  within,
}: {
  /** The group that the plan deletes, which its resources need not repeat. */
  within?: string
  items: { resource: PlannedResource; text: ReactNode; isNew: boolean }[]
}) {
  const { resourceTypes, views } = useAppServices()
  const [all, setAll] = useState(false)
  // One more line would take the place of the button.
  const cut = !all && items.length > shownAtFirst + 1
  const rows = cut ? items.slice(0, shownAtFirst) : items
  return (
    <>
      <ul className="deletion-resources">
        {rows.map(({ resource, text, isNew }) => {
          const type = resourceTypes.find(({ id }) => id === resource.resourceType)
          const navigation = views.find(({ id }) => id === type?.viewId)?.navigation
          const Icon = navigation && 'icon' in navigation ? navigation.icon : null
          return (
            <li key={`${resource.resourceType}:${resource.resourceId}`}>
              {Icon && <Icon />}
              <div>
                <p>
                  <ResourceHref resource={resource}>{resource.name}</ResourceHref>{' '}
                  <span className="field__hint">
                    {type?.label ?? resource.resourceType}
                    {resource.group && resource.group !== within && ` in ${resource.group}`}
                  </span>
                  {isNew && <StatusBadge tone="warning">New</StatusBadge>}
                </p>
                {text && <p className="field__hint">{text}</p>}
              </div>
            </li>
          )
        })}
      </ul>
      {cut && (
        <Button variant="link" onClick={() => setAll(true)}>
          Show {items.length - shownAtFirst} more
        </Button>
      )}
    </>
  )
}

/** Opens in a new tab, so that the question stays open. */
function ResourceHref({
  resource,
  children,
}: {
  resource: { resourceType: string; resourceId: string; section?: string; item?: string }
  children: ReactNode
}) {
  const { navigation } = useAppServices()
  const { resourceType: resourceTypeId, resourceId, section, item } = resource
  return (
    <a
      href={navigation.resourceHref({ resourceTypeId, resourceId, section, item })}
      target="_blank"
      rel="noreferrer"
    >
      {children}
      <span className="visually-hidden">, opens a new tab</span>
    </a>
  )
}
