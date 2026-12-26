// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { BuildRecipeForm } from '../../components/BuildRecipeForm'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import { Button, ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { ReadOnlySetting, SettingsSection } from '../../ui/Settings'
import { gitProviderPermissions } from '../platform/permissions'
import type { SourceRepository } from '../../types'
import { GitSourcePicker } from './GitSourcePicker'
import { sourceBuildPermissions } from './permissions'
import type { WebService } from './types'
import type { SourceBuildsManager } from './useSourceBuilds'

/** Where the code of a service comes from. Its changes save at once: they start no rollout. */
export function WebServiceSource({
  service,
  manager,
  canWrite,
  onDirtyChange,
}: {
  service: WebService
  manager: SourceBuildsManager
  canWrite: boolean
  onDirtyChange: (dirty: boolean) => void
}) {
  const { tenant } = useAppServices()
  // Linked repositories belong to the whole tenant; the builds of this service do not need them.
  const sourcesDenied = accessDenied(tenant, gitProviderPermissions.read)
  const [selected, setSelected] = useState<SourceRepository | null>(null)
  const [technicalName, setTechnicalName] = useState('')
  const [dockerfile, setDockerfile] = useState('')
  const [removing, setRemoving] = useState(false)
  const [recipeDirty, setRecipeDirty] = useState(false)
  const configuration = manager.configurations.find((item) => item.webServiceId === service.id)
  const repository = manager.sourceRepositories.find(
    (item) => item.id === configuration?.sourceRepositoryId,
  )
  const authority = service.spec.imageAuthority
  // A service that runs an image can still have a configuration that somebody made for it.
  const unused = !authority || authority.mode === 'Direct'
  const bound = service.spec.imageAuthority?.configurationId === configuration?.id
  const connectable =
    !configuration &&
    service.spec.imageAuthority?.mode === 'UnboundSourceBuild' &&
    service.lifecycle === 'Prepared' &&
    !service.gitOps
  const editable = canWrite && !configuration?.gitOps
  const busy = manager.actionStatus === 'loading'
  const dirty = (!configuration && Boolean(selected)) || recipeDirty
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  const failure = manager.error || (removing ? '' : manager.actionError)
  return (
    <SettingsSection
      title={unused ? 'Unused build configuration' : 'Source'}
      description={
        unused
          ? 'This service runs an image, so nothing is built from this repository.'
          : configuration
            ? 'A deployment builds the latest commit of this branch.'
            : 'The repository that this service is built from.'
      }
    >
      {failure && (
        <Notice tone="error">
          {failure} <Button onClick={() => void manager.refresh()}>Try again</Button>
        </Notice>
      )}
      {manager.status === 'loading' && !configuration ? (
        <p>Loading the source…</p>
      ) : configuration ? (
        <>
          <ReadOnlySetting label="Repository">
            {repository?.repositoryFullName ??
              (sourcesDenied ? 'Not shown to you' : configuration.sourceRepositoryId)}
          </ReadOnlySetting>
          <ReadOnlySetting label="Branch">
            {repository?.branch ?? (sourcesDenied ? 'Not shown to you' : 'Unknown')}
          </ReadOnlySetting>
          <ReadOnlySetting label="Build configuration">
            {configuration.technicalName}, revision {configuration.revision}
          </ReadOnlySetting>
          <div className="settings-section__wide">
            <BuildRecipeForm
              key={configuration.id}
              configuration={configuration}
              canWrite={editable}
              busy={busy}
              onSave={(recipe) => manager.updateRecipe(configuration.id, recipe)}
              onDirtyChange={setRecipeDirty}
            />
          </div>
          {editable && !bound && !manager.hasActiveBuild && (
            <Button
              variant="danger"
              disabled={busy}
              onClick={() => {
                manager.clearActionError()
                setRemoving(true)
              }}
            >
              Remove build configuration
            </Button>
          )}
        </>
      ) : connectable && canWrite && !sourcesDenied ? (
        <form
          className="settings-section__wide source-setup"
          onSubmit={(event) => {
            event.preventDefault()
            if (busy || !selected || !technicalName.trim() || !dockerfile.trim()) return
            void manager
              .create(selected.id, service.id, technicalName, { dockerfile })
              .then(() => setSelected(null))
              .catch(() => {})
          }}
        >
          <RequiredFieldsNote />
          <GitSourcePicker
            source={selected}
            onSelect={setSelected}
            onRecipeSelected={setDockerfile}
            disabled={busy}
            permission={sourceBuildPermissions.write}
            resourceGroupId={service.resourceGroupId}
          />
          <Field
            label="Build configuration technical name"
            required
            hint="Lowercase letters, digits and hyphens, starting with a letter."
          >
            <input
              className="field__control"
              value={technicalName}
              onChange={(event) => setTechnicalName(event.target.value)}
              disabled={busy}
            />
          </Field>
          <Field label="Dockerfile" required>
            <textarea
              className="field__control field__control--textarea"
              value={dockerfile}
              onChange={(event) => setDockerfile(event.target.value)}
              disabled={busy}
            />
          </Field>
          <Button
            type="submit"
            variant="primary"
            disabled={busy || !selected || !technicalName.trim() || !dockerfile.trim()}
          >
            Use this repository
          </Button>
        </form>
      ) : (
        <p>
          {connectable
            ? 'No repository is chosen, and your access does not allow choosing one.'
            : 'The repository of this service is not shown to you.'}
        </p>
      )}
      {removing && configuration && (
        <ConfirmationDialog
          title="Remove the build configuration?"
          confirmLabel="Remove build configuration"
          busy={busy}
          failure={manager.actionError}
          onCancel={() => {
            manager.clearActionError()
            setRemoving(false)
          }}
          onConfirm={() =>
            void manager
              .remove(configuration.id)
              .then(() => setRemoving(false))
              .catch(() => {})
          }
        >
          <p>{service.name} keeps its current image and the history of its builds.</p>
        </ConfirmationDialog>
      )}
    </SettingsSection>
  )
}
