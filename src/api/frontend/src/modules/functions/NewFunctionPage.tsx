// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useRef, useState, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import { computeQuotas, fieldRefusal } from '../../data/fieldRefusal'
import { isBlocking, type Requirement } from '../../data/requirements'
import { resourceNameRule } from '../../data/resourceName'
import { parseTags } from '../../data/tags'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useResourceChoices } from '../../data/useResourceChoices'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { ClusterPauseNotice } from '../../ui/ClusterPauseNotice'
import { Button, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { Disclosure } from '../../ui/Disclosure'
import { GroupOptions } from '../../ui/GroupOptions'
import {
  MissingRequirements,
  RequirementNote,
  RequirementPlaceholder,
  type RequirementName,
} from '../../ui/Requirement'
import { CreatePage } from '../../ui/ResourcePage'
import { computeText } from '../operations/instanceFacts'
import { createFunction } from './api'
import {
  advancedSettings,
  alwaysReady,
  cardsOf,
  chosenProfile,
  handlerItems,
  newHandlerItem,
  newVariableItems,
  scalarHints,
  scalarLabels,
  specOf,
  variableItems,
  type ScalarName,
} from './configurationModel'
import { HandlerCards } from './HandlerCards'
import {
  changeNewFunction,
  creationRefusal,
  firstDraft,
  firstHandler,
  handlersSummary,
  identityRefusal,
  isChanged,
  nameProblem,
  newFunctionProblems,
  newSettings,
  pauseText,
  routeProblem,
} from './newFunction'
import { functionsTitle, functionType } from './pages'
import { functionPermissions } from './permissions'
import { VariableRows } from './VariableRows'
import './functions.css'

export function NewFunctionPage() {
  const { navigation } = useAppServices()
  return (
    <CreatePage
      parent={{ label: functionsTitle, href: navigation.href('functions') }}
      title="New function"
      description="Code that an HTTP call or a schedule starts."
      permission={functionPermissions.write}
    >
      <NewFunctionForm />
    </CreatePage>
  )
}

function NewFunctionForm() {
  const { api, navigation, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${origin.identity}:create-function`)
  const form = useRef<HTMLFormElement>(null)
  const [typedName, setName] = useState('')
  /** The route follows the name until the reader gives one. */
  const [ownRoute, setOwnRoute] = useState<string | null>(null)
  const [groupId, setGroupId] = useState('')
  const [isolationScopeId, setIsolationScopeId] = useState('')
  const [computeId, setComputeId] = useState('')
  const [tags, setTags] = useState('')
  const [draft, setDraft] = useState(firstDraft)
  const [openHandlers, setOpenHandlers] = useState<ReadonlySet<string>>(new Set([firstHandler]))
  /** The last text that the reader typed as the number of instances that are always ready. */
  const [typedMinimum, setTypedMinimum] = useState<string | null>(null)
  /** After the first try to create, a field that is still empty shows its problem too. */
  const [tried, setTried] = useState(false)
  const [submitted, setSubmitted] = useState(false)
  const choices = useResourceChoices(api, functionType, functionPermissions.write, {
    groupId,
    isolationScopeId,
    computeProfileId: computeId,
    withoutStorage: true,
  })
  const { requirements, groups, scopes, cluster, compute, group, isolation, computeProfile } =
    choices
  const name = typedName.trim()
  const route = (ownRoute ?? name).trim()
  useUnsavedChanges(
    !submitted &&
      Boolean(
        typedName ||
        ownRoute ||
        groupId ||
        isolationScopeId ||
        computeId ||
        tags ||
        isChanged(draft),
      ),
    'New function',
  )

  // A refusal is about the values that were sent.
  const edited =
    <T,>(set: (value: T) => void) =>
    (value: T) => {
      mutation.clearError()
      set(value)
    }
  const change = (setting: string, to: string) => {
    mutation.clearError()
    setDraft((current) => changeNewFunction(current, setting, to))
  }
  const valueOf = (setting: ScalarName) => draft[setting]?.to ?? newSettings[setting]

  const { error } = mutation
  const minimum = alwaysReady(valueOf('minInstances'), typedMinimum)
  const problems: Record<string, string> = { ...newFunctionProblems(draft), ...minimum.problems }
  const problemOf = (setting: string, value: string) =>
    (tried || value.trim() ? problems[setting] : undefined) || undefined
  const nameError =
    ((tried || name) && nameProblem(name)) || identityRefusal(error, 'Name') || undefined
  const routeError =
    // Until the reader gives a route, a problem of the name says enough, and a short name is still being typed.
    ((tried || (ownRoute ?? '') || route.length > 2) &&
      !(ownRoute === null && nameProblem(name)) &&
      routeProblem(route)) ||
    identityRefusal(error, 'FunctionRoute') ||
    undefined
  const wrongIdentity = Boolean(nameProblem(name) || routeProblem(route))

  // "More settings" opens when something in it needs the reader.
  const undecided = (state: Requirement, chosen: string) =>
    ['missing', 'failed', 'gone'].includes(state.kind) || (state.kind === 'ready' && !chosen)
  const needsScope = undecided(requirements.isolation, isolation)
  const [moreOpen, setMoreOpen] = useState(needsScope)
  const [neededScope, setNeededScope] = useState(needsScope)
  if (needsScope !== neededScope) {
    setNeededScope(needsScope)
    if (needsScope) setMoreOpen(true)
  }
  const required: [label: string, state: Requirement][] = [
    ['Resource group', requirements.group],
    ['Isolation scope', requirements.isolation],
    ['Compute profile', requirements.compute],
  ]
  const rereadable =
    Boolean(error) || required.some(([, { kind }]) => kind === 'failed' || kind === 'missing')
  const note = (field: RequirementName, chosen: string) =>
    requirements[field].kind === 'ready' && !chosen ? (
      <span className="field-missing">There is no default. Select one.</span>
    ) : (
      <RequirementNote
        name={field}
        state={requirements[field]}
        resource="functions"
        groupsWithoutPermission={choices.groupsWithoutPermission}
      />
    )

  const isMore = (setting: string) =>
    setting.startsWith('variable:') || advancedSettings.some((item) => item === setting)
  const submit = () => {
    if (mutation.busy || cluster.paused) return
    const wrong = Object.keys(problems)
    if (wrong.length || wrongIdentity || !choices.allowed) {
      // The fields must be on the page before one of them can get the focus.
      flushSync(() => {
        setTried(true)
        setOpenHandlers((open) => new Set([...open, ...cardsOf(wrong)]))
        if (needsScope || wrong.some(isMore)) setMoreOpen(true)
      })
      form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus()
      return
    }
    const { names } = choices
    const profile = compute.resource!.find((item) => item.id === computeProfile)!
    void mutation
      .run(
        async (signal) => {
          const created = await createFunction(
            api.baseUrl,
            {
              name,
              functionRoute: route,
              resourceGroup: names.resourceGroup,
              spec: specOf({ ...newSettings, compute: chosenProfile(profile) }, draft),
              tags: parseTags(tags),
              placement: {
                isolationScope: names.isolationScope,
                computeProfile: names.computeProfile,
              },
            },
            origin.credential(),
            api.tenantId,
            signal,
          )
          await origin.invalidate([
            ['functions'],
            ['resource-groups'],
            ['overview'],
            ['search'],
            ['audit-records'],
          ])
          return created
        },
        ({ functionAppId }) => {
          if (!origin.isCurrent()) return
          setSubmitted(true)
          navigation.openResource(
            { resourceTypeId: functionType, resourceId: functionAppId },
            { replace: true },
          )
          // Opening a page clears the last message.
          notifications.publish(`${name} is created. Its first release starts now.`)
        },
      )
      .catch((failure: unknown) => {
        if (['Placement.IsolationScope', 'Tags'].some((field) => fieldRefusal(failure, field)))
          setMoreOpen(true)
      })
  }

  const number = (setting: ScalarName, refusal?: string) => {
    const problem = problemOf(setting, valueOf(setting)) || refusal
    return (
      <Field label={scalarLabels[setting]} hint={scalarHints[setting]} required>
        <input
          className="field__control"
          autoComplete="off"
          inputMode="numeric"
          aria-invalid={Boolean(problem)}
          value={valueOf(setting)}
          onChange={({ target }) => {
            if (setting === 'minInstances') setTypedMinimum(target.value)
            change(setting, target.value)
          }}
        />
        {problem && <span className="field-error">{problem}</span>}
      </Field>
    )
  }
  const errorText = (problem: ReactNode) =>
    problem && <span className="field-error">{problem}</span>
  const imageProblem = problemOf('image', valueOf('image'))
  const computeRefusal = fieldRefusal(error, 'Placement.ComputeProfile', computeQuotas)
  const scopeRefusal = fieldRefusal(error, 'Placement.IsolationScope')
  const groupRefusal = fieldRefusal(error, 'ResourceGroup')
  const tagsRefusal = fieldRefusal(error, 'Tags')

  // Nothing here is a change of something else, so the cards have no mark.
  const handlers = handlerItems(newSettings, draft).map((item) => ({ ...item, changed: false }))
  const variables = variableItems(newSettings, draft).map((item) => ({ ...item, changed: false }))
  const { always } = minimum
  const most = valueOf('maxInstances').trim() || '?'
  const least = (always && !problems.minInstances && valueOf('minInstances').trim()) || '1'
  const profile = compute.resource?.find((item) => item.id === computeProfile)
  const address = `/functions/${route || '…'}`
  const moreText = `${[
    `${valueOf('maxConcurrency').trim() || '?'} concurrent calls per instance`,
    pauseText(valueOf('scaleDownDelay')),
    valueOf('internetAccess') ? 'internet access' : 'no internet access',
    variables.length && `${variables.length} variable${variables.length === 1 ? '' : 's'}`,
  ]
    .filter(Boolean)
    .join(', ')}.`

  return (
    <form
      ref={form}
      className="create-layout"
      noValidate
      onSubmit={(event) => {
        event.preventDefault()
        submit()
      }}
    >
      <ClusterPauseNotice cluster={cluster} onCheck={choices.refresh} />
      <fieldset className="create-layout__fields" disabled={mutation.busy || cluster.paused}>
        <section className="panel" aria-label="Code">
          <h2 className="panel__title">Code</h2>
          <RequiredFieldsNote />
          <Field label={scalarLabels.image} hint={scalarHints.image} required>
            <input
              className="field__control"
              autoComplete="off"
              spellCheck={false}
              placeholder="ghcr.io/example/jobs:1.0.0"
              aria-invalid={Boolean(imageProblem)}
              value={valueOf('image')}
              onChange={({ target }) => change('image', target.value)}
            />
            {errorText(imageProblem)}
          </Field>
          <div className="field-pair">
            <Field label="Name" hint={resourceNameRule} required>
              <input
                className="field__control"
                autoComplete="off"
                spellCheck={false}
                aria-invalid={Boolean(nameError)}
                value={typedName}
                onChange={({ target }) => edited(setName)(target.value)}
              />
              {errorText(nameError)}
            </Field>
            <Field label="Resource group" required note={note('group', group)}>
              <select
                className="field__control"
                value={group}
                aria-invalid={
                  Boolean(groupRefusal) || (tried && undecided(requirements.group, group))
                }
                onChange={({ target }) => {
                  edited(setGroupId)(target.value)
                  setIsolationScopeId('')
                }}
              >
                <GroupOptions groups={groups.items} selected={group} state={requirements.group} />
              </select>
              {errorText(groupRefusal)}
            </Field>
          </div>
          <Field
            label="Route prefix"
            hint="All routes of the function start with it. No other function in this vPole installation has the same one, and it cannot change later."
            required
          >
            <input
              className="field__control"
              autoComplete="off"
              spellCheck={false}
              aria-invalid={Boolean(routeError)}
              value={ownRoute ?? name}
              onChange={({ target }) => edited(setOwnRoute)(target.value)}
            />
            {errorText(routeError)}
          </Field>
        </section>
        <section className="panel" aria-label="Handlers">
          <h2 className="panel__title">Handlers</h2>
          <p className="field__hint">The names and the triggers must be the same as in the code.</p>
          <HandlerCards
            creating
            items={handlers}
            address={address}
            limit={valueOf('maxConcurrency')}
            open={openHandlers}
            problem={tried ? problems.handlers : undefined}
            problemOf={problemOf}
            onToggle={(setting) =>
              setOpenHandlers((open) => {
                const next = new Set(open)
                if (!next.delete(setting)) next.add(setting)
                return next
              })
            }
            onChange={change}
            onAdd={() => {
              const [setting, text] = newHandlerItem(draft, valueOf('maxConcurrency'))
              change(setting, text)
              setOpenHandlers((open) => new Set([...open, setting]))
              return setting
            }}
          />
        </section>
        <section className="panel" aria-label="Instances">
          <h2 className="panel__title">Instances</h2>
          <ChoiceCards
            label="Without calls"
            value={always ? 'ready' : 'zero'}
            onChange={(value) => {
              setTypedMinimum(null)
              change('minInstances', value === 'zero' ? '0' : '1')
            }}
            choices={[
              {
                value: 'zero',
                title: 'Scale to zero',
                description: 'Nothing runs while idle. The first call waits for the start.',
                detail: `0 to ${most}`,
              },
              {
                value: 'ready',
                title: 'Always ready',
                description: 'At least one instance runs.',
                detail: `${least} to ${most}`,
              },
            ]}
          />
          <div className="field-pair">
            <Field
              label={scalarLabels.compute}
              hint="CPU and memory of each instance, and the kind of servers it runs on."
              note={note('compute', computeProfile)}
              required
            >
              <select
                className="field__control"
                value={computeProfile}
                aria-invalid={
                  Boolean(computeRefusal) ||
                  (tried && undecided(requirements.compute, computeProfile))
                }
                onChange={({ target }) => edited(setComputeId)(target.value)}
              >
                <RequirementPlaceholder state={requirements.compute} choose="Select a profile" />
                {compute.resource?.map((item) => (
                  <option key={item.id} value={item.id}>
                    {computeText({
                      displayName: item.displayName,
                      requests: item.resources.requests,
                    })}
                  </option>
                ))}
              </select>
              {errorText(computeRefusal)}
            </Field>
            {always && number('minInstances')}
            {number(
              'maxInstances',
              fieldRefusal(error, 'Spec.Scaling.MaxInstances', ['WorkloadInstances']),
            )}
          </div>
        </section>
        <Disclosure title="More settings" closed={moreText} open={moreOpen} onToggle={setMoreOpen}>
          <div className="create-more">
            <div className="field-pair">
              {advancedSettings.map((setting) => (
                <div key={setting}>{number(setting)}</div>
              ))}
              <Field
                label="Isolation scope"
                required
                note={note('isolation', isolation)}
                hint="Resources in the same scope share a runtime boundary. It cannot change later."
              >
                <select
                  className="field__control"
                  value={isolation}
                  aria-invalid={Boolean(scopeRefusal) || (tried && needsScope)}
                  onChange={({ target }) => edited(setIsolationScopeId)(target.value)}
                >
                  {!scopes.items.some((item) => item.id === isolation) && (
                    <RequirementPlaceholder
                      state={requirements.isolation}
                      choose="Select a scope"
                      waiting="Select a group first"
                    />
                  )}
                  {scopes.items.map((item) => (
                    <option key={item.id} value={item.id}>
                      {item.name}
                      {item.isDefault ? ' (default)' : ''}
                    </option>
                  ))}
                </select>
                {errorText(scopeRefusal)}
              </Field>
              <Field label="Tags" hint="Separate tags with commas.">
                <input
                  className="field__control"
                  autoComplete="off"
                  aria-invalid={Boolean(tagsRefusal)}
                  value={tags}
                  onChange={({ target }) => edited(setTags)(target.value)}
                />
                {errorText(tagsRefusal)}
              </Field>
            </div>
            <label className="settings-check">
              <input
                type="checkbox"
                checked={Boolean(valueOf('internetAccess'))}
                onChange={({ target }) => change('internetAccess', target.checked ? 'yes' : '')}
              />
              The code may call addresses on the internet
            </label>
            <h3>Variables</h3>
            <p className="field__hint">
              Text that the code reads from its environment. Do not put passwords here.
            </p>
            <VariableRows
              items={variables}
              problemOf={problemOf}
              conflicts={{}}
              onChange={change}
              onAdd={(added) => {
                const items = newVariableItems(draft, added)
                for (const [setting, text] of items) change(setting, text)
                return items.at(-1)![0]
              }}
            />
          </div>
        </Disclosure>
      </fieldset>
      <section className="panel create-layout__summary" aria-label="What will be created">
        <h2 className="panel__title">What will be created</h2>
        <dl className="create-summary">
          <div>
            <dt>Function</dt>
            <dd>
              {name || 'No name yet,'} in{' '}
              {groups.items.find((item) => item.id === group)?.name ?? 'no group yet'}
            </dd>
          </div>
          {handlersSummary(draft).map(({ title, text }) => (
            <div key={title}>
              <dt>{title}</dt>
              <dd>{text}</dd>
            </div>
          ))}
          <div>
            <dt>Instances</dt>
            <dd>
              {always ? least : 0} to {most}
              {profile &&
                `, each with ${profile.resources.requests.cpuMillis} mCPU and ${profile.resources.requests.memoryMi} MiB of memory`}
            </dd>
          </div>
        </dl>
        <p className="field__hint">
          You can connect databases and secrets after the function is created.
        </p>
        {/* The reason stands beside the button too: its field can be far away, most of all on a phone. */}
        {error instanceof Error && <Notice tone="error">{creationRefusal(error)}</Notice>}
        <MissingRequirements fields={required} />
        <div className="create-layout__actions">
          <Button
            variant="primary"
            type="submit"
            disabled={
              mutation.busy || cluster.paused || required.some(([, state]) => isBlocking(state))
            }
          >
            {mutation.busy ? 'Creating…' : 'Create function'}
          </Button>
          {rereadable && <Button onClick={choices.refresh}>Refresh choices</Button>}
          <a className="button" href={navigation.href('functions')}>
            Cancel
          </a>
        </div>
      </section>
    </form>
  )
}
