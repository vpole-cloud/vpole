// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useRef, useState, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import { fetchAvailableComputeProfiles, fetchResourceDeploymentSet } from '../../api'
import { computeQuotas, fieldRefusal } from '../../data/fieldRefusal'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { eligibilityKeys } from '../../data/queryKeys'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useSettingsDraft } from '../../hooks/useSettingsDraft'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { Button, ConfirmationDialog, Field, Notice } from '../../ui/components'
import {
  ConflictQuestion,
  EditedSetting,
  ReadOnlySetting,
  SaveBar,
  SettingsSection,
} from '../../ui/Settings'
import { computeText } from '../operations/instanceFacts'
import { resourceDeploymentPermissions } from '../operations/permissions'
import { updateFunction } from './api'
import {
  advancedSettings,
  alwaysReady,
  cardsOf,
  changeTexts,
  chosenProfile,
  handlerItems,
  newHandlerItem,
  newVariableItems,
  problemsOf,
  readCompute,
  readHandler,
  readSecret,
  readVariable,
  rulesText,
  savedSettings,
  saveRefusal,
  scalarHints,
  scalarLabels,
  secretItems,
  secretVariable,
  showsSettingsOf,
  restoredSettings,
  settingText,
  specOf,
  variableItems,
  type FunctionSettings,
  type ScalarName,
} from './configurationModel'
import { HandlerCards, HandlerTitle } from './HandlerCards'
import { servingRelease } from './model'
import { functionType } from './pages'
import type { FunctionDetails, FunctionRelease } from './types'
import { RemovedVariable, VariableRows } from './VariableRows'

/**
 * What the next release of a function runs. The form starts from the newest release, also from one that starts
 * or failed: a save replaces every setting, so it must not take back what somebody just rolled out.
 */
export function FunctionConfiguration({
  details,
  releases,
  active,
  mayWrite,
  canConfigure,
  onDirtyChange,
  onRefresh,
  onSaved,
}: {
  details: FunctionDetails
  /** Newest first. */
  releases: readonly FunctionRelease[]
  /** Whether the section is open; it stays mounted, so a draft survives a look at another one. */
  active: boolean
  /** Whether the access of the reader allows changes, whatever the state of the function. */
  mayWrite: boolean
  canConfigure: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => Promise<unknown>
  onSaved: () => Promise<void>
}) {
  const { functionApp: app } = details
  // The tags of a save come from the function, so a release that is newer than its read must wait.
  const newest = releases.find(({ revisionNumber }) => revisionNumber <= app.revision)
  if (!newest)
    return (
      <p>
        {app.revision > 0
          ? 'The settings are in the newest release, and this page could not read it yet.'
          : 'This function has no release yet, so it has no settings.'}
      </p>
    )
  return (
    <Settings
      details={details}
      release={newest}
      releases={releases}
      active={active}
      mayWrite={mayWrite}
      canConfigure={canConfigure}
      onDirtyChange={onDirtyChange}
      onRefresh={onRefresh}
      onSaved={onSaved}
    />
  )
}

function Settings({
  details,
  release,
  releases,
  active,
  mayWrite,
  canConfigure,
  onDirtyChange,
  onRefresh,
  onSaved,
}: Parameters<typeof FunctionConfiguration>[0] & { release: FunctionRelease }) {
  const { functionApp: app, pendingRevision, publicUrl } = details
  const { api, navigation, tenant, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const { resourceGroupId } = app
  const profilesRead = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.compute(functionType),
    active,
    enabled: canConfigure,
    realtime: [
      ...groupInterests(api.tenantId, resourceGroupId),
      { topic: 'compute-eligibility', tenantId: api.tenantId },
    ],
    resourceGroupId,
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        functionType,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const deployment = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: ['functions', 'deployment', app.id],
    active,
    enabled: tenant.can(resourceDeploymentPermissions.read, { resourceGroupId }),
    resourceGroupId,
    load: (signal) =>
      fetchResourceDeploymentSet(
        api.baseUrl,
        functionType,
        app.id,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const mutation = useScopedMutation(`${origin.identity}:${app.id}:${canConfigure}`)
  const formId = useId()
  const form = useRef<HTMLFormElement>(null)

  const saved = savedSettings(release.spec)
  const draft = useSettingsDraft<string>({
    resource: { name: app.name, revision: release.revisionNumber },
    saved,
    editable: canConfigure,
    onDirtyChange,
  })
  const { changed, conflicts, accepted, dirty } = draft
  const [discarding, setDiscarding] = useState(false)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const [openHandlers, setOpenHandlers] = useState<ReadonlySet<string>>(new Set())
  /** After the first try to save, a field that is still empty shows its problem too. */
  const [tried, setTried] = useState(false)
  /** The last text that the reader typed as the number of instances that are always ready. */
  const [typed, setTyped] = useState<{ text: string; saved: string } | null>(null)
  // The text ends with the change that it made. It can also be the saved number, and then it is no change: it counts
  // while that number stays. After somebody else saved the same number, the page shows it as saved.
  const typedMinimum =
    typed && (changed.minInstances || typed.saved === saved.minInstances) ? typed.text : null
  /** Whether the last save was a new attempt with the same settings. */
  const [repeated, setRepeated] = useState(false)

  const profiles = profilesRead.resource ?? []
  const chosen = changed.compute && readCompute(changed.compute.to).profile
  // A chosen profile that is no longer offered must be chosen again.
  const gone = Boolean(
    chosen &&
    hasHealthyCurrentQueryData(profilesRead) &&
    !accepted &&
    !profiles.some((profile) => chosenProfile(profile) === changed.compute!.to),
  )
  const computeName = (text: string) => {
    const { profile, resources } = readCompute(text)
    const { cpuMillis, memoryMi } = resources.requests
    const current = deployment.resource?.[0]?.compute
    // Other numbers without a profile come from an older release, whose profile nobody knows. And a function may
    // have its own numbers, for example from the API: the name of a profile with other ones would confuse.
    const isCurrent =
      text === saved.compute &&
      current?.requests.cpuMillis === cpuMillis &&
      current.requests.memoryMi === memoryMi &&
      !profiles.some(
        ({ displayName, resources: { requests } }) =>
          displayName === current.displayName &&
          (requests.cpuMillis !== cpuMillis || requests.memoryMi !== memoryMi),
      )
    const name = profile
      ? profiles.find(({ technicalName }) => technicalName === profile)?.displayName
      : isCurrent && current.displayName
    return name
      ? computeText({ displayName: name, requests: resources.requests })
      : `${cpuMillis} mCPU, ${memoryMi} MiB`
  }

  const minimum = alwaysReady(draft.valueOf('minInstances'), typedMinimum)
  const problems: Record<string, string> = { ...problemsOf(saved, changed), ...minimum.problems }
  const refusalOf: Partial<Record<string, string>> = {
    compute: gone
      ? 'This profile is not available any more. Select another one.'
      : fieldRefusal(mutation.error, 'Placement.ComputeProfile', computeQuotas, 'change'),
    maxInstances: fieldRefusal(
      mutation.error,
      'Spec.Scaling.MaxInstances',
      ['WorkloadInstances'],
      'change',
    ),
  }
  const problemOf = (setting: string, value: string) =>
    (tried || value.trim() ? problems[setting] : undefined) || refusalOf[setting] || undefined
  const computeProblem = problemOf('compute', saved.compute)
  const change = (setting: string, to: string) => {
    // A refusal is about the values that were sent.
    mutation.clearError()
    draft.change(setting, to)
  }
  const changes = changeTexts(saved, changed, computeName)
  const conflictOf = (setting: string) => {
    if (!conflicts.includes(setting)) return undefined
    const [server, mine] = [saved[setting] ?? '', changed[setting]?.to ?? '']
    const isScalar = Object.hasOwn(scalarLabels, setting)
    return (
      <ConflictQuestion
        text={
          !isScalar && !server
            ? 'Somebody removed this while you changed it.'
            : `Somebody changed this to “${settingText(setting, server, computeName)}” while you ${isScalar || mine ? 'edited' : 'removed'} it.`
        }
        server={!isScalar && !server ? 'Remove it' : 'Use the new value'}
        mine={isScalar || mine ? 'Keep mine' : 'Remove it'}
        onResolve={(keep) => draft.resolve(setting, keep)}
      />
    )
  }
  const conflictsAt = (items: { setting: string }[]) =>
    Object.fromEntries(items.map(({ setting }) => [setting, conflictOf(setting)]))

  const live = servingRelease(details)?.revisionNumber
  const starting = pendingRevision?.revisionNumber
  const waiting = starting
    ? `Release ${starting} is starting. You can save when it is live or has failed.`
    : undefined

  const showProblem = () => {
    const wrong = [...Object.keys(problems), ...conflicts]
    // The fields must be on the page before one of them can get the focus.
    flushSync(() => {
      setTried(true)
      setOpenHandlers((open) => new Set([...open, ...cardsOf(wrong)]))
      if (advancedSettings.some((name) => wrong.includes(name))) setAdvancedOpen(true)
    })
    form.current
      ?.querySelector<HTMLElement>('[aria-invalid="true"], .setting-conflict button')
      ?.focus()
  }
  /** Without a change it sends the settings of a failed release again, which is a new attempt. */
  const save = (repeat = false) => {
    if (dirty === repeat || mutation.busy || waiting || accepted) return
    setRepeated(repeat)
    if (conflicts.length || gone || Object.keys(problems).length) {
      showProblem()
      return
    }
    const { revisionNumber } = release
    void mutation
      .run(
        (signal) =>
          updateFunction(
            api.baseUrl,
            { id: app.id, name: app.name, revision: revisionNumber },
            {
              spec: specOf(saved, changed, release.spec.image),
              tags: app.tags,
              ...(chosen && { placement: { computeProfile: chosen } }),
            },
            origin.credential(),
            api.tenantId,
            signal,
          ),
        async (answer) => {
          // The server keeps the release when the values are the same, for example 010 instead of 10. No newer
          // release comes then, so the form must not wait for one.
          const isNew = answer.revisionNumber > revisionNumber
          if (isNew) draft.accept(revisionNumber)
          else draft.discard()
          setTried(false)
          setOpenHandlers(new Set())
          await onSaved()
          if (origin.isCurrent())
            notifications.publish(
              !isNew
                ? `These are the settings that ${app.name} has already. Release ${answer.revisionNumber} stays, and no new one starts.`
                : repeat
                  ? `Release ${answer.revisionNumber} of ${app.name} starts now, with the settings of release ${revisionNumber}.`
                  : `The changes of ${app.name} are saved. Release ${answer.revisionNumber} starts now.`,
            )
        },
      )
      // Whatever the server refused, the page must show what the function is now.
      .catch(() => void onRefresh())
  }
  const restore = (older: FunctionSettings) => {
    mutation.clearError()
    setTyped(null)
    for (const [setting, value] of restoredSettings(saved, changed, older, profiles))
      draft.change(setting, value)
  }

  const handlers = handlerItems(saved, changed)
  const variables = variableItems(saved, changed)
  const secrets = secretItems(saved, changed)
  const hasTimer = release.spec.handlers.some(({ trigger }) => trigger.type === 'timer')
  const address = publicUrl ?? `/functions/${app.functionRoute}`
  const liveRelease = releases.find(({ revisionNumber }) => revisionNumber === live)
  const liveSettings = liveRelease && savedSettings(liveRelease.spec)
  const showsLive = Boolean(liveSettings && showsSettingsOf(saved, changed, liveSettings))

  const field = (
    name: ScalarName,
    { numeric = true, wide = false }: { numeric?: boolean; wide?: boolean } = {},
  ) => {
    if (!canConfigure)
      return <ReadOnlySetting label={scalarLabels[name]}>{saved[name]}</ReadOnlySetting>
    const value = draft.valueOf(name)
    const problem = problemOf(name, value)
    return (
      <EditedSetting changed={Boolean(changed[name])} wide={wide}>
        <Field
          label={scalarLabels[name]}
          note={changed[name] && `was ${saved[name]}`}
          hint={scalarHints[name]}
        >
          <input
            className="field__control"
            autoComplete="off"
            spellCheck={false}
            inputMode={numeric ? 'numeric' : undefined}
            aria-invalid={Boolean(problem)}
            value={value}
            onChange={({ target }) => change(name, target.value)}
          />
          {problem && <span className="field-error">{problem}</span>}
        </Field>
        {conflictOf(name)}
      </EditedSetting>
    )
  }

  return (
    <div className="ui-stack">
      {/* The notice above the sections already says that Git manages the function. */}
      {!mayWrite && !app.gitOps && <p>Your access does not allow changing these settings.</p>}
      {accepted && <Notice>The new release is saved. This page is loading it.</Notice>}
      {repeated && !dirty && Boolean(mutation.error) && (
        <Notice tone="error">{saveRefusal(mutation.error, true)}</Notice>
      )}
      {release.status.type === 'failed' && !accepted && (
        <Notice announce={false}>
          Release {release.revisionNumber} did not start.{' '}
          {live ? `Release ${live} is live.` : 'No release is live.'}{' '}
          {showsLive && dirty
            ? `The form has the settings of release ${live} now. Nothing is saved yet.`
            : dirty
              ? `The form started with the settings of release ${release.revisionNumber}, and your changes are not saved yet.`
              : `These are the settings of release ${release.revisionNumber}.`}
          {canConfigure && (!dirty || (liveSettings && !showsLive)) && (
            <div className="row-actions function-restore">
              {!dirty && (
                <Button disabled={mutation.busy || Boolean(waiting)} onClick={() => save(true)}>
                  Try again
                </Button>
              )}
              {liveSettings && !showsLive && (
                <Button disabled={mutation.busy} onClick={() => restore(liveSettings)}>
                  Use the settings of release {live}
                </Button>
              )}
            </div>
          )}
        </Notice>
      )}
      <div className="panel settings">
        <form
          id={formId}
          ref={form}
          className="settings__form"
          noValidate
          onSubmit={(event) => {
            event.preventDefault()
            save()
          }}
        >
          <fieldset className="settings__fields" disabled={mutation.busy || accepted}>
            <SettingsSection title="Code" description="The image contains all handlers.">
              <div className="settings-section__wide">{field('image', { numeric: false })}</div>
            </SettingsSection>
            <SettingsSection
              title="Handlers"
              description="The names and the triggers must be the same as in the code."
            >
              <div className="settings-section__wide">
                {canConfigure ? (
                  <HandlerCards
                    items={handlers}
                    address={address}
                    limit={draft.valueOf('maxConcurrency')}
                    open={openHandlers}
                    problem={problems.handlers}
                    problemOf={problemOf}
                    conflicts={conflictsAt(handlers)}
                    onToggle={(setting) =>
                      setOpenHandlers((open) => {
                        const next = new Set(open)
                        if (!next.delete(setting)) next.add(setting)
                        return next
                      })
                    }
                    onChange={change}
                    onAdd={() => {
                      const [setting, text] = newHandlerItem(
                        changed,
                        draft.valueOf('maxConcurrency'),
                      )
                      change(setting, text)
                      setOpenHandlers((open) => new Set([...open, setting]))
                      return setting
                    }}
                  />
                ) : (
                  <ul className="function-cards">
                    {handlers.map(({ setting, text }) => {
                      const fields = readHandler(text)
                      return (
                        <li key={setting} className="function-card function-card--text">
                          <HandlerTitle fields={fields} title={fields.name} />
                          <p className="field__hint">{rulesText(fields)}</p>
                        </li>
                      )
                    })}
                  </ul>
                )}
                {handlers.some(({ text }) => text && readHandler(text).trigger === 'http') && (
                  <p className="field__hint">
                    All routes start with <span className="function-text">{address}/</span>. This
                    part cannot change.
                  </p>
                )}
                {canConfigure && hasTimer && (
                  <p className="field__hint">
                    When a new release is live, failed runs of the releases before it can no longer
                    be retried.
                  </p>
                )}
              </div>
            </SettingsSection>
            <SettingsSection title="Instances" description="vPole changes their number by load.">
              {canConfigure ? (
                <Minimum
                  value={draft.valueOf('minInstances')}
                  always={minimum.always}
                  saved={saved.minInstances}
                  problem={problemOf('minInstances', draft.valueOf('minInstances'))}
                  conflict={conflictOf('minInstances')}
                  onChange={(value, isText) => {
                    setTyped(isText ? { text: value, saved: saved.minInstances } : null)
                    change('minInstances', value)
                  }}
                />
              ) : (
                <ReadOnlySetting label="Without calls">
                  {minimumText(saved.minInstances)}
                </ReadOnlySetting>
              )}
              {field('maxInstances')}
              {canConfigure ? (
                <EditedSetting changed={Boolean(changed.compute)}>
                  <Field
                    label={scalarLabels.compute}
                    note={changed.compute && `was ${computeName(saved.compute)}`}
                    hint="CPU and memory of each instance, and the kind of servers it runs on."
                  >
                    <select
                      className="field__control"
                      aria-invalid={Boolean(computeProblem)}
                      value={draft.valueOf('compute')}
                      onChange={({ target }) => change('compute', target.value)}
                    >
                      <option value={saved.compute}>{computeName(saved.compute)}</option>
                      {changed.compute &&
                        !profiles.some(
                          (profile) => chosenProfile(profile) === changed.compute!.to,
                        ) && (
                          <option value={changed.compute.to} disabled={gone || !chosen}>
                            {gone ? 'Not available' : computeName(changed.compute.to)}
                          </option>
                        )}
                      {profiles.map((profile) => (
                        <option key={profile.id} value={chosenProfile(profile)}>
                          {computeText({
                            displayName: profile.displayName,
                            requests: profile.resources.requests,
                          })}
                        </option>
                      ))}
                    </select>
                    {computeProblem && <span className="field-error">{computeProblem}</span>}
                  </Field>
                  {conflictOf('compute')}
                </EditedSetting>
              ) : (
                <ReadOnlySetting label={scalarLabels.compute}>
                  {computeName(saved.compute)}
                </ReadOnlySetting>
              )}
              {canConfigure && profilesRead.error && (
                <Notice tone="error">
                  The other profiles could not be loaded.{' '}
                  <Button onClick={() => void profilesRead.refresh()}>Try again</Button>
                </Notice>
              )}
            </SettingsSection>
            <SettingsSection
              title="Network"
              description="Without it, the code reaches only its connections."
            >
              {canConfigure ? (
                <EditedSetting changed={Boolean(changed.internetAccess)} wide>
                  <label className="settings-check">
                    <input
                      type="checkbox"
                      checked={Boolean(draft.valueOf('internetAccess'))}
                      onChange={({ target }) =>
                        change('internetAccess', target.checked ? 'yes' : '')
                      }
                    />
                    {scalarLabels.internetAccess}
                  </label>
                  {conflictOf('internetAccess')}
                </EditedSetting>
              ) : (
                <ReadOnlySetting label={scalarLabels.internetAccess}>
                  {saved.internetAccess ? 'Allowed' : 'Not allowed'}
                </ReadOnlySetting>
              )}
            </SettingsSection>
            <SettingsSection
              title="Variables"
              description="Text that the code reads from its environment. Do not put passwords here."
            >
              <div className="settings-section__wide">
                {canConfigure ? (
                  <VariableRows
                    items={variables}
                    problemOf={problemOf}
                    conflicts={conflictsAt(variables)}
                    onChange={change}
                    onAdd={(added) => {
                      const items = newVariableItems(changed, added)
                      for (const [setting, text] of items) change(setting, text)
                      return items.at(-1)![0]
                    }}
                  />
                ) : variables.length ? (
                  <dl className="function-values">
                    {variables.map(({ setting, text }) => {
                      const { name, value } = readVariable(text)
                      return (
                        <div key={setting}>
                          <dt>{name}</dt>
                          <dd>{value}</dd>
                        </div>
                      )
                    })}
                  </dl>
                ) : (
                  <p>None</p>
                )}
                {secrets.length > 0 && (
                  <div className="function-secrets">
                    <h3>From secrets</h3>
                    <ul>
                      {secrets.map(({ setting, saved: before, text }) => {
                        const name = secretVariable(setting)
                        const { secret, key } = readSecret(text || before)
                        const problem = problemOf(setting, name)
                        return (
                          <li key={setting}>
                            {text ? (
                              <div className="function-secret">
                                <span className="function-text">
                                  <code>{name}</code>{' '}
                                  {secret ? (
                                    <>
                                      from {secret}, key <code>{key}</code>
                                    </>
                                  ) : (
                                    <>
                                      from the key <code>{key}</code> of a deleted secret
                                    </>
                                  )}
                                </span>
                                {canConfigure && (
                                  <Button
                                    aria-label={`Remove ${name}`}
                                    aria-invalid={problem ? true : undefined}
                                    onClick={() => change(setting, '')}
                                  >
                                    Remove
                                  </Button>
                                )}
                              </div>
                            ) : (
                              <RemovedVariable name={name} onKeep={() => change(setting, before)} />
                            )}
                            {problem && canConfigure && <p className="field-error">{problem}</p>}
                            {conflictOf(setting)}
                          </li>
                        )
                      })}
                    </ul>
                  </div>
                )}
                {canConfigure && (
                  <p className="field__hint">
                    To read a value from a secret or a database, go to{' '}
                    <a href={navigation.href('functions', app.id, 'connections')}>Connections</a>.
                  </p>
                )}
              </div>
            </SettingsSection>
            <details
              className="settings__advanced"
              open={advancedOpen}
              onToggle={(event) => setAdvancedOpen(event.currentTarget.open)}
            >
              <summary>
                <h2>Advanced: concurrency and timeouts</h2>
              </summary>
              <SettingsSection
                title="Concurrency"
                description="How many calls and runs one instance takes, over all handlers."
              >
                {field('targetConcurrency')}
                {field('maxConcurrency')}
              </SettingsSection>
              <SettingsSection title="Timeouts">
                {field('scaleDownDelay')}
                {field('activationTimeout')}
              </SettingsSection>
            </details>
          </fieldset>
        </form>
      </div>
      {dirty && (
        <SaveBar
          form={formId}
          changes={changes}
          busy={mutation.busy}
          waiting={waiting}
          blocked={
            conflicts.length
              ? 'Somebody changed the same settings. Choose a value at each of them.'
              : undefined
          }
          note={live ? `Release ${live} stays live until the new one is ready.` : undefined}
          failure={saveRefusal(mutation.error)}
          saveLabel="Save and roll out"
          onDiscard={() => setDiscarding(true)}
        />
      )}
      {discarding && (
        <ConfirmationDialog
          title="Discard the changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            draft.discard()
            setTyped(null)
            mutation.clearError()
            setTried(false)
            setDiscarding(false)
          }}
        >
          <ul>
            {changes.map((item) => (
              <li key={item}>{item}</li>
            ))}
          </ul>
        </ConfirmationDialog>
      )}
    </div>
  )
}

const minimumText = (value: string) =>
  Number(value) ? `${value} always ready` : 'No instance runs'

/** How many instances run without calls: none, or a number of them. */
function Minimum({
  value,
  always,
  saved,
  problem,
  conflict,
  onChange,
}: {
  value: string
  always: boolean
  saved: string
  problem?: string
  conflict: ReactNode
  /** `typed` is true for a text of the field, and false for the choice above it. */
  onChange: (value: string, typed: boolean) => void
}) {
  return (
    <EditedSetting changed={value !== saved}>
      <Field
        label="Without calls"
        note={value !== saved && `was ${minimumText(saved).toLowerCase()}`}
        hint={always ? undefined : 'No instance runs. The next call or run waits for a start.'}
      >
        <select
          className="field__control"
          value={always ? 'ready' : 'zero'}
          onChange={({ target }) =>
            onChange(target.value === 'zero' ? '0' : saved === '0' ? '1' : saved, false)
          }
        >
          <option value="zero">Scale to zero</option>
          <option value="ready">Always ready</option>
        </select>
      </Field>
      {always && (
        <Field label={scalarLabels.minInstances}>
          <input
            className="field__control"
            autoComplete="off"
            inputMode="numeric"
            aria-invalid={Boolean(problem)}
            value={value}
            onChange={({ target }) => onChange(target.value, true)}
          />
          {problem && <span className="field-error">{problem}</span>}
        </Field>
      )}
      {conflict}
    </EditedSetting>
  )
}
