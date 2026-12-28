// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useState } from 'react'
import { updateSeaweedFSTags } from '../../api'
import { fieldRefusal } from '../../data/fieldRefusal'
import { parseTags } from '../../data/tags'
import { useProviderInvalidation } from '../../data/useProviderInvalidation'
import { useScopedMutation } from '../../hooks/useScopedMutation'
import { useSettingsDraft } from '../../hooks/useSettingsDraft'
import { useAppServices } from '../../shell/AppContext'
import { ConfirmationDialog, Field, Notice } from '../../ui/components'
import type { Fact } from '../../ui/Facts'
import {
  ConflictQuestion,
  EditedSetting,
  ReadOnlySetting,
  SaveBar,
  SettingsSection,
} from '../../ui/Settings'
import { isOutdated } from './outdated'
import type { SeaweedFSInstance } from './types'

const tagsText = (value: string) => parseTags(value).join(', ') || 'none'

export function SeaweedFSConfiguration({
  instance,
  fixed,
  mayWrite,
  canConfigure,
  onDirtyChange,
  onRefresh,
  onSaved,
}: {
  instance: SeaweedFSInstance
  /** What was chosen at the creation and cannot change. */
  fixed: Fact[]
  /** Whether the access of the reader allows changes, whatever the state of the instance. */
  mayWrite: boolean
  canConfigure: boolean
  onDirtyChange: (dirty: boolean) => void
  onRefresh: () => Promise<unknown>
  onSaved: () => Promise<void>
}) {
  const { api, notifications } = useAppServices()
  const origin = useProviderInvalidation(api)
  const mutation = useScopedMutation(`${origin.identity}:${instance.id}:${canConfigure}`)
  const formId = useId()
  const saved = { tags: instance.tags.join(', ') }
  const draft = useSettingsDraft<'tags'>({
    resource: instance,
    saved,
    editable: canConfigure,
    onDirtyChange,
  })
  const [discarding, setDiscarding] = useState(false)
  const edit = draft.changed.tags
  const conflict = draft.conflicts.length > 0
  const refusal = fieldRefusal(mutation.error, 'Tags')
  const changes = edit ? [`Tags from ${tagsText(saved.tags)} to ${tagsText(edit.to)}`] : []

  const save = () => {
    if (!edit || !draft.dirty || conflict || mutation.busy) return
    const { revision } = instance
    void mutation
      .run(
        (signal) =>
          updateSeaweedFSTags(
            { ...api, token: origin.credential() },
            instance,
            parseTags(edit.to),
            signal,
          ),
        async () => {
          draft.accept(revision)
          await onSaved()
          if (origin.isCurrent())
            notifications.publish(`The changes of ${instance.name} are saved.`)
        },
      )
      .catch((error: unknown) => {
        // Somebody was faster: their version shows whether the tags need a choice.
        if (isOutdated(error)) void onRefresh()
      })
  }

  return (
    <div className="ui-stack">
      {/* The notice above the sections already says that Git manages the instance. */}
      {!canConfigure && !instance.gitOps && instance.lifecycle === 'Active' && (
        <p>
          {mayWrite
            ? 'vPole knows no deployment of this instance, so its settings cannot change now.'
            : 'Your access does not allow changing these settings.'}
        </p>
      )}
      {draft.accepted && (
        <Notice>The changes are saved. This page is loading the new version.</Notice>
      )}
      <div className="panel settings">
        <form
          id={formId}
          className="settings__form"
          noValidate
          onSubmit={(event) => {
            event.preventDefault()
            save()
          }}
        >
          <fieldset className="settings__fields" disabled={mutation.busy || draft.accepted}>
            <SettingsSection title="Tags" description="Words to find the instance by. No restart.">
              {canConfigure ? (
                <EditedSetting changed={Boolean(edit)} wide>
                  <Field
                    label="Tags"
                    note={edit ? `was ${tagsText(saved.tags)}` : undefined}
                    hint="Separate tags with commas."
                  >
                    <input
                      className="field__control"
                      autoComplete="off"
                      aria-invalid={Boolean(refusal)}
                      value={draft.valueOf('tags')}
                      onChange={(event) => {
                        // A refusal is about the values that were sent.
                        mutation.clearError()
                        draft.change('tags', event.target.value)
                      }}
                    />
                    {refusal && <span className="field-error">{refusal}</span>}
                  </Field>
                  {conflict && (
                    <ConflictQuestion
                      text={`Somebody changed this to “${tagsText(saved.tags)}” while you edited it.`}
                      server="Use the new value"
                      mine="Keep mine"
                      onResolve={(keep) => draft.resolve('tags', keep)}
                    />
                  )}
                </EditedSetting>
              ) : (
                <ReadOnlySetting label="Tags">{saved.tags || 'None'}</ReadOnlySetting>
              )}
            </SettingsSection>
            <SettingsSection
              title="Storage and size"
              description="Fixed after creation, like the name, the resource group and the isolation scope. For other values, create a new instance and copy the files."
            >
              {fixed.map(([label, value]) => (
                <ReadOnlySetting key={label} label={label}>
                  {value}
                </ReadOnlySetting>
              ))}
            </SettingsSection>
          </fieldset>
        </form>
      </div>
      {draft.dirty && (
        <SaveBar
          form={formId}
          changes={changes}
          busy={mutation.busy}
          blocked={
            conflict ? 'Somebody changed the tags too. Choose which ones to keep.' : undefined
          }
          failure={
            isOutdated(mutation.error)
              ? 'Somebody else changed the instance, so nothing was saved. Your changes are kept. Look at the page and save again.'
              : mutation.error instanceof Error
                ? mutation.error.message
                : undefined
          }
          saveLabel="Save"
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
