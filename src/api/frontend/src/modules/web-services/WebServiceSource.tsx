// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { BuildRecipeForm } from '../../components/BuildRecipeForm'
import { useAppServices } from '../../shell/AppContext'
import { accessDenied } from '../../shell/permissions'
import { Button, ConfirmationDialog, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { ReadOnlySetting, SettingsSection } from '../../ui/Settings'
import { gitProviderPermissions } from '../platform/permissions'
import { CodeFields } from './CodeFields'
import { isTechnicalName, technicalNameRule } from './newService'
import { useCode } from './useCode'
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
  const [removing, setRemoving] = useState(false)
  const [recipeDirty, setRecipeDirty] = useState(false)
  const [setupDirty, setSetupDirty] = useState(false)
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
  const dirty = setupDirty || recipeDirty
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
        <SourceSetup service={service} manager={manager} onDirtyChange={setSetupDirty} />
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

/** The choice of a repository for a service that was made to be built but has nothing to build from. */
function SourceSetup({
  service,
  manager,
  onDirtyChange,
}: {
  service: WebService
  manager: SourceBuildsManager
  onDirtyChange: (dirty: boolean) => void
}) {
  const code = useCode({ canUse: true, active: true })
  const [ownName, setOwnName] = useState<string | null>(null)
  const [tried, setTried] = useState(false)
  const name = (ownName ?? service.name).trim()
  const busy = manager.actionStatus === 'loading'
  const { repository, dirty: codeDirty } = code
  const dirty = codeDirty || ownName !== null
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])
  return (
    <form
      className="settings-section__wide source-setup"
      noValidate
      onSubmit={(event) => {
        event.preventDefault()
        if (busy || code.manager.busy) return
        setTried(true)
        if (
          !repository ||
          !isTechnicalName(name) ||
          !isTechnicalName(repository.technicalName) ||
          !code.dockerfile.trim()
        )
          return
        void manager
          .connect(repository, service.id, name, { dockerfile: code.dockerfile })
          .catch(() => {})
      }}
    >
      <RequiredFieldsNote />
      <fieldset className="source-setup" disabled={busy}>
        <CodeFields code={code} tried={tried} />
        <Field label="Build configuration technical name" required>
          <input
            className="field__control"
            autoComplete="off"
            spellCheck={false}
            value={ownName ?? service.name}
            aria-invalid={!isTechnicalName(name)}
            onChange={(event) => setOwnName(event.target.value)}
          />
          {!isTechnicalName(name) && <span className="field-error">{technicalNameRule}</span>}
        </Field>
      </fieldset>
      {repository && !code.connected && (
        <p className="field__hint">This also connects {repository.fullName} to the tenant.</p>
      )}
      <Button type="submit" variant="primary" disabled={busy}>
        Use this repository
      </Button>
    </form>
  )
}
