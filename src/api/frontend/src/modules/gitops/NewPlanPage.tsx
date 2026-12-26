// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState, type ReactNode } from 'react'
import type { ApiError } from '../../api/transport'
import { gitOpsSourceResourceType } from '../../data/gitOps'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, EmptyState, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { AdoptionFields } from './AdoptionFields'
import { createPreview, fetchAllResources, safeGitOpsError } from './api'
import { BlockedPlanError } from './blockedPlan'
import { BlockedPlanMessage } from './BlockedPlanMessage'
import {
  initialLifecycleDraft,
  maximumSelection,
  previewRequest,
  resourceIdentity,
  validLifecycleDraft,
  type LifecycleDraft,
} from './lifecycleModel'
import { planTasks, type PlanTask } from './pages'
import { previewActivityAllowed } from './previewModel'
import { RepositoryFields } from './RepositoryFields'
import { kindLabel } from './resourceKinds'
import { PlanTasks } from './SourcePlans'
import { directoryName, repositoryName, resourceCount } from './texts'
import type { GitOpsSource, ResourceIdentity, SourceResource } from './types'
import { useGitOpsMutation, useGitOpsQuery } from './useGitOpsQuery'

interface FormProps {
  source: GitOpsSource
  /** The last read of the source succeeded. */
  healthy: boolean
  /** False while another section is shown over the form. */
  active: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => void
  /** The form ended in a plan or was left with Cancel, so its draft goes. */
  onClose: () => void
}

/** The form of the task in the address. It makes a plan, which changes nothing. */
export function NewPlanPage({
  search,
  canManage,
  ...props
}: FormProps & { /** The query of the address: the task and its resource. */ search: string } & {
  canManage: boolean
}) {
  const { source } = props
  const query = new URLSearchParams(search)
  const task = planTasks.find(({ id }) => id === query.get('task'))
  if (!canManage) return <EmptyState title="Your tenant access cannot plan changes." />
  if (!task) return <PlanTasks source={source} />
  if (!previewActivityAllowed(source, task.intent))
    return <EmptyState title="This source cannot make this plan in its current state." />
  return <PlanForm {...props} task={task} preselected={query.get('resource')} />
}

/** What each task does and does not do, beside its form. */
const consequences: Record<string, readonly [term: string, text: string][]> = {
  apply: [
    ['Reads', 'The latest commit of the branch.'],
    ['Finds by itself', 'Everything that the branch creates, changes and no longer has.'],
  ],
  adopt: [
    ['Needs in Git', 'A manifest with the same kind and name for each resource. Push it first.'],
    ['Changes', 'Fields that differ from the manifest. The plan lists them.'],
    ['Afterwards', 'The resource can no longer be changed by hand.'],
  ],
  remove: [
    ['Needs in Git', 'The manifest must be gone from the branch.'],
    ['Data', 'Is deleted with a database, a cache or a storage.'],
  ],
  replace: [
    ['Needs in Git', 'A manifest with the new name, and none with the old one.'],
    ['Data', 'Does not move. Copy it yourself before you approve.'],
    ['Interruption', 'The old resource is gone before the new one starts.'],
  ],
  move: [
    ['Resources', 'Stay, when the new place describes them under the same names.'],
    ['Old repository', 'vPole stops reading it and does not change it.'],
  ],
  detach: [
    ['Resources', 'Keep running with the configuration that they have now.'],
    ['Repository', 'Does not change, and vPole does not need access to it.'],
    ['Back to Git', 'Needs a new source and an adoption.'],
  ],
}

type OwnedResources = Awaited<ReturnType<typeof fetchAllResources>>

const keyOf = ({ kind, resourceId }: ResourceIdentity) => `${kind}/${resourceId}`

/** The resources of the draft that must still be in the inventory of the source. */
const chosenResources = (draft: LifecycleDraft) =>
  draft.intent === 'Removal'
    ? draft.resources
    : draft.intent === 'Replacement'
      ? draft.replacements.map(({ original }) => original)
      : []

function PlanForm({
  source,
  healthy,
  active,
  task,
  preselected,
  onDirtyChange,
  onRefresh,
  onClose,
}: FormProps & {
  task: PlanTask
  /** `<kind>/<ID>` of the resource whose row opened this form. */
  preselected: string | null
}) {
  const { navigation } = useAppServices()
  const [draft, setDraft] = useState<LifecycleDraft>(() =>
    initialLifecycleDraft(task.intent, source),
  )
  const [touched, setTouched] = useState(false)
  const [failure, setFailure] = useState<ApiError | null>(null)
  // A plan may exist from the moment of the request until a clear answer, also when the form was left.
  const [sent, setSent] = useState(false)
  // The state of the source that the person looked at when they made their choice.
  const [seen, setSeen] = useState({
    revision: source.revision,
    inventory: source.inventory.revision,
  })
  const current = seen.revision === source.revision && seen.inventory === source.inventory.revision
  const mutation = useGitOpsMutation(`plan:${source.id}`, active)
  const choosesOwned = task.intent === 'Removal' || task.intent === 'Replacement'
  const owned = useGitOpsQuery<OwnedResources>(
    ['resources', source.id, 'all', source.inventory.revision],
    active && choosesOwned,
    (value) => (value?.inventoryRevision === source.inventory.revision ? 20000 : 5000),
    (api, signal) => fetchAllResources(api, source.id, signal),
  )
  const items =
    owned.resource?.inventoryRevision === source.inventory.revision
      ? owned.resource.items
      : undefined
  const available = (resource: ResourceIdentity) =>
    items?.some((item) => keyOf(item) === keyOf(resource)) ?? false
  const unknown = sent && !mutation.busy
  const dirty = touched && !mutation.busy
  useUnsavedChanges(dirty, task.title)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const change = (next: LifecycleDraft) => {
    setDraft(next)
    setTouched(true)
    setFailure(null)
  }
  // The row that opened the form is chosen once its resource is known.
  const [opened, setOpened] = useState(preselected === null)
  if (items && !opened) {
    setOpened(true)
    const row = items.find((item) => keyOf(item) === preselected)
    if (row && draft.intent === 'Removal')
      setDraft({ ...draft, resources: [resourceIdentity(row)] })
    if (row && draft.intent === 'Replacement')
      setDraft({ ...draft, replacements: [replacementOf(row)] })
  }
  const ready =
    healthy &&
    current &&
    !unknown &&
    !mutation.busy &&
    validLifecycleDraft(draft, source) &&
    chosenResources(draft).every(available)
  const submit = async () => {
    if (!ready) return
    setFailure(null)
    setSent(true)
    try {
      await mutation.run(
        (api, signal) =>
          createPreview(
            api,
            { sourceId: source.id, request: previewRequest(draft, source.revision) },
            signal,
          ),
        (plan) => {
          onClose()
          navigation.openResource(
            {
              resourceTypeId: gitOpsSourceResourceType,
              resourceId: source.id,
              section: 'plans',
              item: plan.id,
            },
            { replace: true },
          )
        },
      )
    } catch (error) {
      if (error instanceof DOMException && error.name === 'AbortError') return
      const safe = safeGitOpsError(error)
      setFailure(safe)
      setSent(safe.status === 0 || safe.status >= 500)
      if (safe.code === 'gitops.revision-conflict') onRefresh()
    }
  }
  const plans = navigation.href('gitops', source.id, 'plans')
  return (
    <form
      className="create-layout"
      onSubmit={(event) => {
        event.preventDefault()
        void submit()
      }}
    >
      <fieldset className="create-layout__fields" disabled={sent}>
        <section className="panel" aria-label={task.title}>
          <p className="gitops-back">
            <a href={plans}>All plans</a>
          </p>
          <h2 className="panel__title">{task.title}</h2>
          <p className="field__hint">{task.description}</p>
          <div className="gitops-task-fields">
            <TaskFields
              source={source}
              active={active}
              draft={draft}
              items={items}
              onChange={change}
            />
          </div>
          {choosesOwned && owned.failure && (
            <Notice tone="error">
              {owned.failure} <Button onClick={() => void owned.refresh()}>Try again</Button>
            </Notice>
          )}
        </section>
        {!current && (
          <Notice tone="warning">
            The source changed while this form was open. Check your choice before you make the plan.{' '}
            <Button
              disabled={choosesOwned && !items}
              onClick={() => {
                // Nothing stays chosen without being seen, also not a resource that is in the branch again.
                if (draft.intent === 'Removal')
                  setDraft({
                    ...draft,
                    resources: draft.resources.filter((chosen) =>
                      items?.some((item) => item.pendingRemoval && keyOf(item) === keyOf(chosen)),
                    ),
                  })
                if (draft.intent === 'Replacement')
                  setDraft({
                    ...draft,
                    replacements: draft.replacements.filter(({ original }) => available(original)),
                  })
                setSeen({ revision: source.revision, inventory: source.inventory.revision })
              }}
            >
              I checked it
            </Button>
          </Notice>
        )}
        {failure instanceof BlockedPlanError ? (
          <BlockedPlanMessage reason={failure.reason} context="preview" />
        ) : (
          failure && <Notice tone="error">{failure.message}</Notice>
        )}
      </fieldset>
      <section className="panel create-layout__summary" aria-label="Good to know">
        <h2 className="panel__title">Good to know</h2>
        <dl className="create-summary">
          {consequences[task.id].map(([term, text]) => (
            <div key={term}>
              <dt>{term}</dt>
              <dd>{text}</dd>
            </div>
          ))}
        </dl>
        <p className="field__hint">
          The plan changes nothing. You see every step and approve it on the next page.
        </p>
        {unknown && (
          <Notice tone="warning">
            It is not known whether vPole made the plan. Look for it in{' '}
            <a href={plans} onClick={onClose}>
              all plans
            </a>{' '}
            before you make another one.
          </Notice>
        )}
        <div className="create-layout__actions">
          <Button type="submit" variant="primary" disabled={!ready}>
            {mutation.busy ? 'Making the plan…' : 'Show plan'}
          </Button>
          <a className="button" href={plans} onClick={onClose}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}

const replacementOf = (item: ResourceIdentity) => ({
  original: resourceIdentity(item),
  desired: { kind: item.kind, name: item.name },
})

function TaskFields({
  source,
  active,
  draft,
  items,
  onChange,
}: {
  source: GitOpsSource
  active: boolean
  draft: LifecycleDraft
  /** The resources that the task can change, once they are loaded. */
  items?: readonly SourceResource[]
  onChange: (draft: LifecycleDraft) => void
}): ReactNode {
  const { resourceTypes } = useAppServices()
  switch (draft.intent) {
    case 'ResourceChanges':
      return source.prune === 'Prune' ? (
        <p>Resources whose manifests are gone will be removed, as the settings say.</p>
      ) : (
        <>
          <h3>Resources whose manifests are gone</h3>
          <ChoiceCards
            label="Resources whose manifests are gone"
            value={draft.removal}
            onChange={(removal) => onChange({ ...draft, removal })}
            choices={[
              {
                value: 'Retain',
                title: 'Keep them',
                description: 'The plan leaves them as they are.',
              },
              {
                value: 'Remove',
                title: 'Remove them',
                description: 'The plan deletes them, only this time.',
              },
            ]}
          />
        </>
      )
    case 'Adoption':
      return (
        <AdoptionFields
          source={source}
          active={active}
          selected={draft.resources}
          onChange={(resources) => onChange({ ...draft, resources })}
        />
      )
    case 'Removal':
      return (
        <RemovalFields
          source={source}
          items={items}
          selected={draft.resources}
          onChange={(resources) => onChange({ ...draft, resources })}
        />
      )
    case 'Replacement': {
      const { replacements } = draft
      const set = (index: number, next: (typeof replacements)[number] | null) =>
        onChange({
          ...draft,
          replacements: next
            ? Object.assign([...replacements], { [index]: next })
            : replacements.filter((_, at) => at !== index),
        })
      const free = (items ?? []).filter(
        (item) => !replacements.some(({ original }) => keyOf(original) === keyOf(item)),
      )
      const label = (item: ResourceIdentity) =>
        `${item.name} (${kindLabel(item.kind, resourceTypes)})`
      const selection = (index: number, value?: ResourceIdentity) => (
        <Field label="Resource" required={index === 0}>
          <select
            className="field__control"
            required={index === 0}
            value={value ? keyOf(value) : ''}
            onChange={(event) => {
              const item = free.find((candidate) => keyOf(candidate) === event.target.value)
              set(index, item ? replacementOf(item) : null)
            }}
          >
            <option value="">
              {items ? (index ? 'Add another resource' : 'Select a resource') : 'Loading…'}
            </option>
            {value && <option value={keyOf(value)}>{label(value)}</option>}
            {free.map((item) => (
              <option key={keyOf(item)} value={keyOf(item)}>
                {label(item)}
              </option>
            ))}
          </select>
        </Field>
      )
      return (
        <>
          <RequiredFieldsNote />
          {replacements.map((item, index) => (
            <div key={keyOf(item.original)} className="field-pair">
              {selection(index, item.original)}
              <Field
                label={`Name in Git for ${item.original.name}`}
                hint="A new name renames the resource. The same name creates it again from scratch."
              >
                <input
                  className="field__control"
                  required
                  value={item.desired.name}
                  onChange={(event) =>
                    set(index, { ...item, desired: { ...item.desired, name: event.target.value } })
                  }
                />
              </Field>
            </div>
          ))}
          {(!items || free.length > 0) && replacements.length < maximumSelection && (
            <div className="field-pair">{selection(replacements.length)}</div>
          )}
        </>
      )
    }
    case 'Relocation':
      return (
        <>
          <p>
            Now: {repositoryName(source.repository)} · {source.repository.branch} ·{' '}
            {directoryName(source.repository)}
          </p>
          <RepositoryFields
            active={active}
            value={draft.destination}
            onChange={(destination) => onChange({ ...draft, destination })}
          />
        </>
      )
    case 'Detach':
      return (
        <p>
          {source.inventory.owned
            ? `${resourceCount(source.inventory.owned)} will be changed by hand again.`
            : 'This source manages no resources.'}
        </p>
      )
  }
}

/**
 * The resources that a plan can remove. Which manifests are gone is known only from the last run, so the
 * others can be chosen too: vPole reads the branch for the plan and refuses what is still in it.
 */
function RemovalFields({
  source,
  items,
  selected,
  onChange,
}: {
  source: GitOpsSource
  items?: readonly SourceResource[]
  selected: ResourceIdentity[]
  onChange: (resources: ResourceIdentity[]) => void
}) {
  const { resourceTypes } = useAppServices()
  const [showsOthers, setShowsOthers] = useState(false)
  if (!items) return <p className="field__hint">Loading resources…</p>
  if (!items.length) return <Notice>This source manages no resources.</Notice>
  const gone = items.filter(({ pendingRemoval }) => pendingRemoval)
  const others = items.filter(({ pendingRemoval }) => !pendingRemoval)
  const choices = (label: string, list: readonly SourceResource[]) => (
    <div className="gitops-choices" role="group" aria-label={label}>
      {list.map((item) => (
        <label className="toggle-row" key={keyOf(item)}>
          <input
            type="checkbox"
            checked={selected.some((chosen) => keyOf(chosen) === keyOf(item))}
            onChange={(event) =>
              onChange(
                event.target.checked
                  ? [...selected, resourceIdentity(item)]
                  : selected.filter((chosen) => keyOf(chosen) !== keyOf(item)),
              )
            }
          />
          <span>
            {kindLabel(item.kind, resourceTypes)} <strong>{item.name}</strong>
          </span>
        </label>
      ))}
    </div>
  )
  return (
    <>
      {gone.length ? (
        choices('Resources to remove', gone)
      ) : (
        <Notice>
          At the last run, every resource of this source still had its manifest in the branch.
        </Notice>
      )}
      {others.length > 0 && (
        <>
          <p className="field__hint">
            {source.activity === 'Paused'
              ? 'vPole does not read the branch while syncing is paused. '
              : ''}
            Is a manifest gone since the last run? Then choose its resource among the others. vPole
            reads the branch for the plan and refuses it when the manifest is still there.
          </p>
          {showsOthers ||
          others.some((item) => selected.some((chosen) => keyOf(chosen) === keyOf(item))) ? (
            choices('Resources with a manifest at the last run', others)
          ) : (
            <div>
              <Button onClick={() => setShowsOthers(true)}>
                Show the others ({others.length})
              </Button>
            </div>
          )}
        </>
      )}
    </>
  )
}
