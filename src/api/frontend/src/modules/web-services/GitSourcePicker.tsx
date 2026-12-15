// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import type { SourceRepository } from '../../types'
import { Button, EmptyState, Notice } from '../../ui/components'
import { useGitSourceSelection } from './useGitSourceSelection'
import { sourceSelectionCurrent } from '../platform/gitRealtime'
import { gitProviderPermissions } from '../platform/permissions'
import type { Permission } from '../../shell/permissions'

export function GitSourcePicker({
  source,
  onSelect,
  disabled = false,
  active = true,
  onSourceCurrent,
  onRecipeSelected,
  permission,
  resourceGroupId,
}: {
  source: SourceRepository | null
  /** The permission the caller's action needs to use a source, checked in `resourceGroupId`. */
  permission: Permission
  /** The group the source will serve; omitted when it is not chosen yet. */
  resourceGroupId?: string
  onSelect: (source: SourceRepository | null) => void
  disabled?: boolean
  active?: boolean
  onSourceCurrent?: (id: string, current: boolean) => void
  onRecipeSelected?: (dockerfile: string) => void
}) {
  const { api, tenant, navigation } = useAppServices()
  // Choosing a linked source is part of the caller's action; linking a repository also manages
  // the tenant's Git provider connections.
  const canSelect = !disabled && tenant.can(permission, { resourceGroupId })
  const canLink = canSelect && tenant.can(gitProviderPermissions.manage)
  const manager = useGitSourceSelection(api, canSelect, active)
  const selectedCurrent =
    !source || !manager.sourcesCurrent || sourceSelectionCurrent(source, manager.sources)
  useEffect(() => {
    if (source && active && manager.sourcesCurrent) onSourceCurrent?.(source.id, selectedCurrent)
  }, [source, active, manager.sourcesCurrent, selectedCurrent, onSourceCurrent])
  const [technicalName, setTechnicalName] = useState('')
  const [chooseNew, setChooseNew] = useState(false)
  const plan = manager.selection.analysis?.candidates.find(
    (item) => item.candidateKey === manager.selection.candidateKey,
  )
  const readOnly = !canSelect
  return (
    <section data-testid="git-source-picker" className="panel git-source-picker">
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">Git source</p>
          <h2 className="panel__title">Repository and build plan</h2>
        </div>
        <Button disabled={manager.busy} onClick={manager.refresh}>
          Refresh sources
        </Button>
      </div>
      {manager.error && <Notice tone="error">{manager.error}</Notice>}
      {!selectedCurrent && (
        <Notice>
          The linked source changed or was removed. Refresh sources and select it again before
          creating the service.
        </Notice>
      )}
      {manager.analysisStale && (
        <Notice>
          The branch changed after analysis. Analyze it again before using this build plan.
        </Notice>
      )}
      {manager.status === 'loading' && <p role="status">Loading GitHub accounts and sources…</p>}
      {manager.status === 'error' && <Button onClick={manager.refresh}>Retry sources</Button>}
      <label className="field">
        <span className="field__label">Linked source</span>
        <select
          className="field__control"
          value={source?.id ?? ''}
          disabled={readOnly || manager.status !== 'success'}
          onChange={(event) => {
            onSelect(manager.sources.find((item) => item.id === event.target.value) ?? null)
          }}
        >
          <option value="">Choose a linked source</option>
          {manager.sources.map((item) => (
            <option key={item.id} value={item.id}>
              {item.technicalName} · {item.repositoryFullName} · {item.branch}
            </option>
          ))}
        </select>
      </label>
      {source && (
        <div className="git-source-summary">
          <strong>{source.repositoryFullName}</strong>
          <span>
            {source.branch} · {source.technicalName}
          </span>
          <p className="field__hint">Build resolves the latest branch commit when requested.</p>
        </div>
      )}
      {canLink && (
        <Button onClick={() => setChooseNew((value) => !value)}>
          {chooseNew ? 'Hide repository selection' : 'Choose another repository'}
        </Button>
      )}
      {(chooseNew || (manager.status === 'success' && manager.sources.length === 0)) && (
        <fieldset disabled={!canLink || manager.busy} className="web-service-form__fields">
          {manager.status === 'success' && manager.connections.length === 0 ? (
            <EmptyState title="Connect a GitHub account first.">
              <p>
                A tenant administrator must connect a GitHub App installation with repository
                contents access.
              </p>
              <Button onClick={() => navigation.goTo('integrations')}>
                Open GitHub connections
              </Button>
            </EmptyState>
          ) : (
            <>
              <div className="form-grid form-grid--three">
                <label className="field">
                  <span className="field__label">GitHub account</span>
                  <select
                    className="field__control"
                    value={manager.selection.connectionId ?? ''}
                    onChange={(event) => manager.selectConnection(event.target.value)}
                  >
                    <option value="">Choose an account</option>
                    {manager.connections.map((item) => (
                      <option key={item.id} value={item.id}>
                        {item.accountLogin}
                      </option>
                    ))}
                  </select>
                </label>
                <label className="field">
                  <span className="field__label">Repository</span>
                  <select
                    className="field__control"
                    value={manager.selection.repositoryId ?? ''}
                    disabled={manager.repositoryStatus !== 'success'}
                    onChange={(event) => manager.selectRepository(event.target.value)}
                  >
                    <option value="">Choose a repository</option>
                    {manager.repositories.map((item) => (
                      <option key={item.id} value={item.id}>
                        {item.fullName}
                        {item.isPrivate ? ' · private' : ''}
                      </option>
                    ))}
                  </select>
                </label>
                <label className="field">
                  <span className="field__label">Branch</span>
                  <select
                    className="field__control"
                    value={manager.selection.branch}
                    disabled={manager.branchStatus !== 'success'}
                    onChange={(event) => manager.selectBranch(event.target.value)}
                  >
                    <option value="">Choose a branch</option>
                    {manager.branches.map((item) => (
                      <option key={item.name} value={item.name}>
                        {item.name}
                      </option>
                    ))}
                  </select>
                </label>
              </div>
              {manager.repositoryStatus === 'loading' && <p role="status">Loading repositories…</p>}
              {manager.branchStatus === 'loading' && <p role="status">Loading branches…</p>}
              {manager.repositoryStatus === 'success' && manager.repositories.length === 0 && (
                <Notice>
                  No repositories are accessible. Check the GitHub App repository selection in
                  Integrations.
                </Notice>
              )}
              {manager.branchStatus === 'success' && manager.branches.length === 0 && (
                <Notice>No branches are available for this repository.</Notice>
              )}
              <label className="field">
                <span className="field__label">Repository technical name</span>
                <input
                  className="field__control"
                  value={technicalName}
                  onChange={(event) => setTechnicalName(event.target.value)}
                />
              </label>
              <div className="row-actions">
                {manager.moreRepositories && (
                  <Button
                    disabled={manager.repositoryStatus !== 'success'}
                    onClick={manager.loadMoreRepositories}
                  >
                    More repositories
                  </Button>
                )}
                {manager.moreBranches && (
                  <Button
                    disabled={manager.branchStatus !== 'success'}
                    onClick={manager.loadMoreBranches}
                  >
                    More branches
                  </Button>
                )}
                <Button
                  disabled={
                    !manager.selection.repositoryId ||
                    !manager.selection.branch ||
                    manager.branchStatus !== 'success' ||
                    !manager.branches.some((item) => item.name === manager.selection.branch)
                  }
                  onClick={() => void manager.analyze()}
                >
                  {manager.busy ? 'Working…' : 'Analyze branch'}
                </Button>
              </div>
              <Button
                variant="primary"
                disabled={!technicalName || !manager.selection.branch}
                onClick={() =>
                  void manager.link(technicalName).then((linked) => {
                    if (linked) {
                      onSelect(linked)
                      if (plan && !manager.analysisStale) onRecipeSelected?.(plan.dockerfilePreview)
                      setChooseNew(false)
                    }
                  })
                }
              >
                Use this source
              </Button>
              {manager.selection.analysis && (
                <>
                  <p className="field__hint">
                    Analyzed commit {manager.selection.analysis.commitSha.slice(0, 10)}. Choose how
                    this application will be built.
                  </p>
                  {manager.selection.analysis.candidates.length === 0 ? (
                    <Notice>
                      No supported build plan was detected. Add a Dockerfile or a supported
                      .NET/Node project, then analyze again.
                    </Notice>
                  ) : (
                    <label className="field">
                      <span className="field__label">Build plan</span>
                      <select
                        className="field__control"
                        value={manager.selection.candidateKey ?? ''}
                        onChange={(event) => manager.selectCandidate(event.target.value)}
                      >
                        <option value="">Choose a build plan</option>
                        {manager.selection.analysis.candidates.map((item) => (
                          <option key={item.candidateKey} value={item.candidateKey}>
                            {item.displayName} · {item.manifestPath}
                          </option>
                        ))}
                      </select>
                    </label>
                  )}
                  {plan && (
                    <>
                      <div className="git-source-summary">
                        <span>
                          {plan.kind} · {plan.confidence} confidence
                        </span>
                        {plan.warnings.map((warning, index) => (
                          <Notice key={index}>{warning}</Notice>
                        ))}
                        <details>
                          <summary>Build recipe preview</summary>
                          <pre data-testid="git-recipe-preview" className="git-recipe-preview">
                            {plan.dockerfilePreview}
                          </pre>
                        </details>
                      </div>
                    </>
                  )}
                </>
              )}
            </>
          )}
        </fieldset>
      )}
    </section>
  )
}
