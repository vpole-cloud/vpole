// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useId, useRef, useState } from 'react'
import { ApiError, fetchAvailableComputeProfiles, updateRedisService } from '../../api'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { eligibilityKeys } from '../../data/queryKeys'
import { parseTags } from '../../data/tags'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedQuery } from '../../data/useScopedQuery'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { groupInterests } from '../../realtime/resourceInterests'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import type { RedisService } from '../../types'
import { Button, ConfirmationDialog, Field, Notice } from '../../ui/components'
import {
  ConflictQuestion,
  EditedSetting,
  ReadOnlySetting,
  SaveBar,
  SettingsSection,
} from '../../ui/Settings'
import { computeText } from '../operations/instanceFacts'
import {
  changeSetting,
  conflictsOf,
  draftForNewVersion,
  emptyDraft,
  resolveConflict,
  savedSettings,
  withoutSettled,
  type SettingName,
} from './configurationDraft'
import { redisType } from './pages'
import { computeQuotas, redisRefusal } from './refusals'

const labels: Record<SettingName, string> = { computeProfileId: 'Compute profile', tags: 'Tags' }

export function RedisConfiguration({
  redis,
  active,
  mayWrite,
  canConfigure,
  onDirtyChange,
  onRefresh,
  onSaved,
}: {
  redis: RedisService
  /** Whether the section is open; it stays mounted, so a draft survives a look at another one. */
  active: boolean
  /** Whether the access of the reader allows changes, whatever the state of the service. */
  mayWrite: boolean
  canConfigure: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => Promise<unknown>
  onSaved: () => Promise<void>
}) {
  const { api, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const compute = useScopedQuery({
    scope: [api.baseUrl, api.tenantId],
    key: eligibilityKeys.compute(redisType),
    active,
    enabled: canConfigure,
    realtime: [
      ...groupInterests(api.tenantId, redis.resourceGroupId),
      { topic: 'compute-eligibility', tenantId: api.tenantId },
    ],
    resourceGroupId: redis.resourceGroupId,
    load: (signal) =>
      fetchAvailableComputeProfiles(
        api.baseUrl,
        redisType,
        origin.credential(),
        api.tenantId,
        signal,
      ),
  })
  const mutation = useScopedMutation(`${origin.identity}:${redis.id}:${canConfigure}`)
  const formId = useId()
  const form = useRef<HTMLFormElement>(null)
  const [draft, setDraft] = useState(emptyDraft)
  /** The version that the draft was last compared with. */
  const [seen, setSeen] = useState(redis)
  /** The revision that an accepted save replaced. The page then waits for the next one. */
  const [replacedRevision, setReplacedRevision] = useState<number | null>(null)
  const [discarding, setDiscarding] = useState(false)
  if (replacedRevision !== null && redis.revision > replacedRevision) {
    // The page can read the new version before or after the answer to the save arrives.
    setReplacedRevision(null)
    setSeen(redis)
    setDraft(emptyDraft)
  } else if (redis.revision !== seen.revision) {
    setSeen(redis)
    setDraft(draftForNewVersion(redis, draft, savedSettings(seen)))
  }
  // Without the permission nobody could save or discard the draft.
  if (!canConfigure && draft !== emptyDraft) setDraft(emptyDraft)

  const saved = savedSettings(redis)
  const changed = withoutSettled(redis, draft)
  const conflicts = conflictsOf(redis, draft)
  const accepted = replacedRevision !== null
  const dirty = Object.keys(changed).length > 0 && !accepted
  useUnsavedChanges(dirty, redis.name)
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])

  const current = redis.placement?.compute
  const profiles = compute.resource ?? []
  const wanted = changed.computeProfileId
    ? profiles.find((profile) => profile.id === changed.computeProfileId!.to)
    : undefined
  // A chosen profile that is no longer offered must be chosen again.
  const gone = Boolean(
    changed.computeProfileId && hasHealthyCurrentQueryData(compute) && !wanted && !accepted,
  )
  const textOf = (name: SettingName, value: string) =>
    name === 'tags'
      ? parseTags(value).join(', ') || 'none'
      : ((value === saved.computeProfileId
          ? current?.displayName
          : profiles.find((profile) => profile.id === value)?.displayName) ?? 'another profile')
  const changes = (Object.keys(labels) as SettingName[]).flatMap((name) => {
    const edit = changed[name]
    return edit
      ? [`${labels[name]} from ${textOf(name, saved[name])} to ${textOf(name, edit.to)}`]
      : []
  })
  const change = (name: SettingName, to: string) => {
    // A refusal is about the values that were sent.
    mutation.clearError()
    setDraft((before) => changeSetting(redis, before, name, to))
  }
  const errorOf: Record<SettingName, string> = {
    computeProfileId: gone
      ? 'This profile is not available any more. Select another one.'
      : redisRefusal(mutation.error, 'Placement.ComputeProfile', computeQuotas, 'change'),
    tags: redisRefusal(mutation.error, 'Tags'),
  }
  const was = (name: SettingName) =>
    changed[name] ? `was ${textOf(name, saved[name])}` : undefined
  const conflict = (name: SettingName) =>
    conflicts.includes(name) && (
      <ConflictQuestion
        text={`Somebody changed this to “${textOf(name, saved[name])}” while you edited it.`}
        server="Use the new value"
        mine="Keep mine"
        onResolve={(keep) => setDraft((before) => resolveConflict(redis, before, name, keep))}
      />
    )

  const save = () => {
    if (!dirty || mutation.busy) return
    if (conflicts.length || gone || (changed.computeProfileId && !wanted)) {
      form.current
        ?.querySelector<HTMLElement>('[aria-invalid="true"], .setting-conflict button')
        ?.focus()
      return
    }
    const { revision } = redis
    void mutation
      .run(
        (signal) =>
          updateRedisService(
            api.baseUrl,
            redis,
            {
              // Unchanged tags go back as they are: one from elsewhere can have a comma inside.
              tags: changed.tags ? parseTags(changed.tags.to) : redis.tags,
              // Without a profile the service keeps the values that the current one had when it was chosen.
              ...(wanted && { placement: { computeProfile: wanted.technicalName } }),
            },
            origin.credential(),
            api.tenantId,
            signal,
          ),
        async () => {
          setReplacedRevision(revision)
          await onSaved()
          if (origin.isCurrent())
            notifications.publish(
              `The changes of ${redis.name} are saved${wanted ? '. Redis restarts now.' : '.'}`,
            )
        },
      )
      .catch((error: unknown) => {
        // Somebody was faster: their version shows which fields need a choice.
        if (isOutdated(error)) void onRefresh()
      })
  }

  return (
    <div className="ui-stack">
      {/* The notice above the sections already says that Git manages the service. */}
      {!canConfigure && !redis.gitOps && redis.lifecycle === 'Active' && (
        <p>
          {mayWrite
            ? 'vPole knows no deployment of this service, so its settings cannot change now.'
            : 'Your access does not allow changing these settings.'}
        </p>
      )}
      {accepted && <Notice>The changes are saved. This page is loading the new version.</Notice>}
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
            <SettingsSection
              title="Size"
              description="Redis keeps all its data in memory. Another profile restarts Redis."
            >
              {canConfigure ? (
                <EditedSetting changed={Boolean(changed.computeProfileId)} wide>
                  <Field
                    label={labels.computeProfileId}
                    note={was('computeProfileId')}
                    hint={
                      changed.computeProfileId
                        ? undefined
                        : 'The service keeps the values that the profile had when it was chosen.'
                    }
                  >
                    <select
                      className="field__control"
                      aria-invalid={Boolean(errorOf.computeProfileId)}
                      value={draft.computeProfileId?.to ?? saved.computeProfileId}
                      onChange={(event) => change('computeProfileId', event.target.value)}
                    >
                      <option value={saved.computeProfileId}>
                        {current ? computeText(current) : 'None'}
                      </option>
                      {gone && (
                        <option value={changed.computeProfileId!.to} disabled>
                          Not available
                        </option>
                      )}
                      {profiles
                        .filter((profile) => profile.id !== saved.computeProfileId)
                        .map((profile) => (
                          <option key={profile.id} value={profile.id}>
                            {computeText({
                              displayName: profile.displayName,
                              requests: profile.resources.requests,
                            })}
                          </option>
                        ))}
                    </select>
                    {errorOf.computeProfileId && (
                      <span className="field-error">{errorOf.computeProfileId}</span>
                    )}
                  </Field>
                  {conflict('computeProfileId')}
                </EditedSetting>
              ) : (
                <ReadOnlySetting label={labels.computeProfileId}>
                  {current ? computeText(current) : 'Unknown'}
                </ReadOnlySetting>
              )}
              {wanted && (
                <Notice>
                  Saving restarts Redis, and applications cannot reach it until it is back. Before
                  it stops, Redis writes its data to the disk. Nothing is lost if that takes less
                  than 30 seconds.
                  {current && wanted.resources.limits.memoryMi < current.limits.memoryMi && (
                    <>
                      {' '}
                      The new profile has less memory: Redis cannot start again if its data does not
                      fit.
                    </>
                  )}
                </Notice>
              )}
              {canConfigure && compute.error && (
                <Notice tone="error">
                  The other profiles could not be loaded.{' '}
                  <Button onClick={() => void compute.refresh()}>Try again</Button>
                </Notice>
              )}
            </SettingsSection>
            <SettingsSection
              title="Storage"
              description="Fixed after creation, like the name, the resource group and the isolation scope."
            >
              <ReadOnlySetting label="Size">{redis.spec.storage.sizeGb} GiB</ReadOnlySetting>
              <p className="field__hint">
                Redis does not write every change to the disk at once. After a crash it returns to
                the last copy that it saved, and later changes are lost. With the present defaults
                of Redis, it saves a copy after an hour if anything changed, after 5 minutes with at
                least 100 changes, and after a minute with at least 10,000.
              </p>
            </SettingsSection>
            <SettingsSection title="Tags" description="Words to find the service by. No restart.">
              {canConfigure ? (
                <EditedSetting changed={Boolean(changed.tags)} wide>
                  <Field label={labels.tags} note={was('tags')} hint="Separate tags with commas.">
                    <input
                      className="field__control"
                      autoComplete="off"
                      aria-invalid={Boolean(errorOf.tags)}
                      value={draft.tags?.to ?? saved.tags}
                      onChange={(event) => change('tags', event.target.value)}
                    />
                    {errorOf.tags && <span className="field-error">{errorOf.tags}</span>}
                  </Field>
                  {conflict('tags')}
                </EditedSetting>
              ) : (
                <ReadOnlySetting label={labels.tags}>{saved.tags || 'None'}</ReadOnlySetting>
              )}
            </SettingsSection>
          </fieldset>
        </form>
      </div>
      {dirty && (
        <SaveBar
          form={formId}
          changes={changes}
          busy={mutation.busy}
          blocked={
            conflicts.length
              ? 'Somebody changed the same settings. Choose a value at each of them.'
              : undefined
          }
          failure={
            isOutdated(mutation.error)
              ? 'Somebody else changed the service, so nothing was saved. Your changes are kept. Look at the page and save again.'
              : mutation.error instanceof Error
                ? mutation.error.message
                : undefined
          }
          saveLabel={changed.computeProfileId ? 'Save and restart' : 'Save'}
          onDiscard={() => setDiscarding(true)}
        />
      )}
      {discarding && (
        <ConfirmationDialog
          title="Discard the changes?"
          confirmLabel="Discard changes"
          onCancel={() => setDiscarding(false)}
          onConfirm={() => {
            setDraft(emptyDraft)
            mutation.clearError()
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

/** The server compares the version that the page showed. */
const isOutdated = (error: unknown) => error instanceof ApiError && error.status === 412
