// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { ConfirmationDialog, Field, Notice, StatusBadge } from '../ui/components'
import { ResourceLink } from '../ui/ResourceLink'
import { GitSourcePicker } from '../modules/web-services/GitSourcePicker'
import { useAppServices } from '../shell/AppContext'
import { BuildRecipeForm } from './BuildRecipeForm'
import { SourceBuildLogViewer } from './SourceBuildLogViewer'
import type { SourceBuildsManager } from '../modules/web-services/useSourceBuilds'
import type { SourceBuildJob, SourceRepository, WebService } from '../types'
import { buildTone } from '../modules/web-services/statusTones'
import { sourceBuildPermissions } from '../modules/web-services/permissions'
import { gitProviderPermissions } from '../modules/platform/permissions'
import { accessDenied } from '../shell/permissions'

interface SourceBuildPanelProps {
  webService: WebService
  manager: SourceBuildsManager
  canWrite: boolean
  onDirtyChange?: (dirty: boolean) => void
  active?: boolean
}

const shortSha = (value: string) => value.slice(0, 10)
const buildPhases = ['Queued', 'Cloning', 'Analyzing', 'Building', 'Pushing', 'Deploying'] as const
const shortDigest = (value?: string | null) => (value ? `${value.slice(0, 19)}...` : null)
const formatDate = (value: string) =>
  new Intl.DateTimeFormat(undefined, {
    dateStyle: 'medium',
    timeStyle: 'short',
  }).format(new Date(value))

const buildDetail = (job: SourceBuildJob) => {
  if (job.state.status === 'failed') {
    return job.state.failureMessage ?? 'Build failed.'
  }
  if (job.state.status === 'succeeded') {
    return shortDigest(job.state.imageDigest) ?? 'Build and deployment application completed.'
  }
  return job.state.phase != null ? buildPhases[job.state.phase] : job.state.status
}

export function SourceBuildPanel({
  webService,
  manager,
  canWrite,
  onDirtyChange,
  active = true,
}: SourceBuildPanelProps) {
  const { navigation, tenant } = useAppServices()
  // Linked repositories belong to the whole tenant; builds of this service do not need them.
  const sourcesDenied = accessDenied(tenant, gitProviderPermissions.read)
  const deploymentResource = {
    resourceTypeId: 'pole/web-service',
    resourceId: webService.id,
    section: 'deployments',
  }
  const [selectedSource, setSelectedSource] = useState<SourceRepository | null>(null)
  const [technicalName, setTechnicalName] = useState('')
  const [dockerfile, setDockerfile] = useState('')
  const [removing, setRemoving] = useState(false)
  const [recipeDirty, setRecipeDirty] = useState(false)
  const [logJobId, setLogJobId] = useState<string | null>(
    () => /^#build-([a-f0-9]{24})$/i.exec(window.location.hash)?.[1] ?? null,
  )
  useEffect(() => {
    const changed = () =>
      setLogJobId(/^#build-([a-f0-9]{24})$/i.exec(window.location.hash)?.[1] ?? null)
    window.addEventListener('hashchange', changed)
    return () => window.removeEventListener('hashchange', changed)
  }, [])
  const selectLog = (jobId: string | null) => {
    setLogJobId(jobId)
    const url = new URL(window.location.href)
    if (jobId) url.hash = `build-${jobId}`
    else if (url.hash.startsWith('#build-')) url.hash = ''
    window.history.replaceState(window.history.state, '', url)
  }
  const configuration = manager.configurations.find((item) => item.webServiceId === webService.id)
  const source = manager.sourceRepositories.find(
    (item) => item.id === configuration?.sourceRepositoryId,
  )
  const configurationBound =
    Boolean(configuration) &&
    webService.spec.imageAuthority?.configurationId === configuration?.id &&
    webService.lifecycle !== 'Deleting'
  const canAttachConfiguration =
    webService.spec.imageAuthority?.mode === 'UnboundSourceBuild' &&
    webService.lifecycle === 'Prepared' &&
    !webService.gitOps
  const canConfigure = canWrite && !configuration?.gitOps
  const busy = manager.actionStatus === 'loading'
  const askingRemoval = removing && Boolean(configuration)
  const actionError = askingRemoval ? '' : manager.actionError
  const dirty = (!configuration && Boolean(selectedSource)) || recipeDirty
  useEffect(() => {
    onDirtyChange?.(dirty)
  }, [dirty, onDirtyChange])

  return (
    <section className="panel source-build-panel">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">Delivery</p>
          <h2 className="panel__title">Source builds</h2>
        </div>
        <div className="row-actions">
          <span data-testid="source-build-kind" className="panel__meta">
            {configuration ? 'Dockerfile' : 'Not configured'}
          </span>
          <button className="button" onClick={() => void manager.refresh()} type="button">
            Refresh
          </button>
        </div>
      </div>

      {(manager.error || actionError || manager.jobsError) && (
        <Notice tone="error">{actionError || manager.error || manager.jobsError}</Notice>
      )}

      {sourcesDenied && (
        <p className="field__hint">
          Repositories belong to the whole tenant and your access does not include them. Builds of
          this service remain available.
        </p>
      )}

      {manager.status === 'loading' && !configuration ? (
        <div className="integration-compact-state">Loading source configuration...</div>
      ) : configuration ? (
        <div className="source-build-configuration">
          <div className="source-build-configuration__identity">
            <strong>{source?.repositoryFullName ?? configuration.sourceRepositoryId}</strong>
            <span>{source?.branch ?? 'Linked branch'} · each Build resolves the latest commit</span>
            <span>
              {configuration.technicalName} · revision {configuration.revision}
            </span>
          </div>
          <div className="row-actions">
            <button
              className="button button--primary"
              disabled={!canWrite || busy || manager.buildInProgress}
              onClick={() => void manager.start(configuration.id).catch(() => {})}
              type="button"
            >
              {manager.buildInProgress ? 'Build in progress' : 'Build and deploy'}
            </button>
            <button
              className="button button--danger"
              disabled={!canConfigure || configurationBound || busy || manager.hasActiveBuild}
              onClick={() => {
                manager.clearActionError()
                setRemoving(true)
              }}
              type="button"
            >
              Remove configuration
            </button>
          </div>
          {configurationBound && (
            <p>This build configuration cannot be removed while it is bound to this service.</p>
          )}
          <BuildRecipeForm
            key={configuration.id}
            configuration={configuration}
            canWrite={canConfigure}
            busy={busy}
            onSave={(recipe) => manager.updateRecipe(configuration.id, recipe)}
            onDirtyChange={setRecipeDirty}
          />
        </div>
      ) : !canAttachConfiguration ? (
        <p>
          This service uses a container image. Create a service with Git source to use source
          builds.
        </p>
      ) : (
        <div className="source-build-setup">
          {canWrite && !sourcesDenied ? (
            <>
              <GitSourcePicker
                source={selectedSource}
                onSelect={setSelectedSource}
                onRecipeSelected={setDockerfile}
                disabled={busy}
                permission={sourceBuildPermissions.write}
                resourceGroupId={webService.resourceGroupId}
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
            </>
          ) : (
            <p>No source is configured. Your tenant access cannot configure source builds.</p>
          )}
          <button
            className="button button--primary"
            disabled={
              !canWrite ||
              sourcesDenied ||
              busy ||
              !selectedSource ||
              !technicalName ||
              !dockerfile.trim()
            }
            onClick={() =>
              void manager
                .create(selectedSource!.id, webService.id, technicalName, { dockerfile })
                .then(() => setSelectedSource(null))
                .catch(() => {})
            }
            type="button"
          >
            Configure source builds
          </button>
        </div>
      )}

      <div className="source-build-history">
        <p className="field__hint">
          Build progress and deployment reconciliation are separate. A successful build does not
          establish application readiness.
        </p>
        <ResourceLink
          href={navigation.resourceHref(deploymentResource)}
          onNavigate={() => navigation.openResource(deploymentResource)}
        >
          Inspect deployment results
        </ResourceLink>
        {active && logJobId && (
          <SourceBuildLogViewer
            jobId={logJobId}
            webServiceId={webService.id}
            onClose={() => selectLog(null)}
          />
        )}
        <div className="source-build-history__header">
          <strong>Recent builds</strong>
          <span>{manager.jobs.length}</span>
        </div>
        {manager.jobsStatus === 'loading' && manager.jobs.length === 0 && (
          <div className="integration-compact-state">Loading build history...</div>
        )}
        {manager.jobsStatus === 'success' && manager.jobs.length === 0 && (
          <div className="integration-compact-state">No builds have run for this service.</div>
        )}
        <div className="source-build-list">
          {manager.jobs.map((job) => (
            <article
              className="source-build-row"
              key={job.id}
              data-testid={`build-row-${job.id}`}
              id={`build-${job.id}`}
            >
              <div>
                <strong>{job.state.status}</strong>
                <span>{formatDate(job.createdAtUtc)}</span>
              </div>
              <div>
                <code>{shortSha(job.commitSha)}</code>
                <span>{job.branch}</span>
              </div>
              <div className="source-build-row__result">
                <StatusBadge data-testid="build-status" tone={buildTone(job.state.status)}>
                  {job.state.status}
                </StatusBadge>
                <small title={job.state.failureMessage ?? job.state.imageDigest ?? undefined}>
                  {buildDetail(job)}
                </small>
                {job.state.failureCode && <code>{job.state.failureCode}</code>}
                <button
                  className="button"
                  type="button"
                  aria-label={`View logs for build ${job.id}`}
                  onClick={() => selectLog(job.id)}
                >
                  View logs
                </button>
                {job.state.status === 'failed' && (
                  <span className="field__hint">
                    Check the source recipe and reported failure. Correct the cause, then use Build
                    and deploy to build the latest branch commit.
                  </span>
                )}
              </div>
            </article>
          ))}
        </div>
      </div>
      {removing && configuration && (
        <ConfirmationDialog
          title="Remove source configuration?"
          confirmLabel="Remove configuration"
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
          <p>{webService.name} keeps its current image and build history.</p>
        </ConfirmationDialog>
      )}
    </section>
  )
}
