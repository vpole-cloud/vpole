// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { Button, Field, FieldAction, Notice, RequiredFieldsNote } from '../ui/components'
import { listState, type ListKind } from '../ui/listState'
import { ResourceList } from '../ui/ResourceList'
import { gitProviderPermissions } from '../modules/platform/permissions'
import { useState } from 'react'
import type { GitHubConnectionNotice } from '../modules/platform/integrationsState'
import type { GitIntegrationsManager } from '../modules/platform/useGitIntegrationsManager'

interface IntegrationsPageProps {
  manager: GitIntegrationsManager
  notice: GitHubConnectionNotice | null
  onDismissNotice: () => void
  canManageProviders: boolean
  canAnalyze: boolean
}

const callbackErrors: Record<string, string> = {
  'not-configured': 'GitHub App integration is not configured.',
  'invalid-installation-callback': 'GitHub returned an invalid installation callback.',
  'expired-or-invalid-state': 'The GitHub setup session expired or was already used.',
  'contents-permission-required': 'The installation must grant read access to repository contents.',
  'github-installation-unavailable': 'GitHub could not verify the installation.',
  'installation-access-denied': 'Your GitHub user cannot access this installation.',
  'installation-access-incomplete':
    'Your GitHub user must have access to every repository of this installation. Ask a user with that access to connect it, or limit the repositories of the installation on GitHub.',
  'oauth-verification-failed': 'GitHub user verification failed.',
  'git-providers.github.setup-not-found':
    'This GitHub setup expired, was already used, or was started by another user or in another tenant. Connect GitHub again.',
  'git-providers.github.installation-already-linked':
    'This GitHub installation belongs to another vPole tenant.',
  'git-providers.connections.name-conflict': 'This connection name is already used in the tenant.',
  'git-providers.connections.name-mismatch':
    'This installation is already connected with a different immutable name.',
}

const accounts = {
  one: 'GitHub account',
  many: 'GitHub accounts',
  purpose: 'Connect GitHub to build services from your repositories.',
  create: {
    label: 'Connect GitHub account',
    verb: 'connect',
    permission: gitProviderPermissions.manage,
  },
} satisfies ListKind

const shortSha = (value: string) => value.slice(0, 10)

const formatDate = (value: string) =>
  new Intl.DateTimeFormat(undefined, {
    dateStyle: 'medium',
    timeStyle: 'short',
  }).format(new Date(value))

export function IntegrationsPage({
  manager,
  notice,
  onDismissNotice,
  canManageProviders,
  canAnalyze,
}: IntegrationsPageProps) {
  const [previewMode, setPreviewMode] = useState<'dockerfile' | 'commands'>('dockerfile')
  const selectedConnection = manager.connections.find(
    (connection) => connection.id === manager.selection.connectionId,
  )
  const selectedRepository = manager.repositories.find(
    (repository) => repository.id === manager.selection.repositoryId,
  )
  const selectedPlan = manager.selection.analysis?.candidates.find(
    (candidate) => candidate.candidateKey === manager.selection.candidateKey,
  )
  const isLinked = Boolean(
    manager.sourceRepositories.some(
      (source) =>
        source.connectionId === manager.selection.connectionId &&
        source.externalRepositoryId === manager.selection.repositoryId &&
        source.branch === manager.selection.branch,
    ),
  )

  const disconnect = async (connectionId: string) => {
    if (
      window.confirm(
        'Remove this connection from vPole? The GitHub App installation will remain installed on GitHub.',
      )
    ) {
      await manager.disconnect(connectionId)
    }
  }

  const unlink = async (sourceRepositoryId: string, fullName: string) => {
    if (window.confirm(`Unlink ${fullName} from vPole?`)) {
      await manager.unlink(sourceRepositoryId)
    }
  }

  return (
    <div className="integrations-page">
      <header className="integrations-header">
        <div>
          <p className="panel__eyebrow">Integrations</p>
          <h1>Source control</h1>
        </div>
        <div className="integrations-header__actions">
          <button className="button" onClick={() => void manager.refresh()} type="button">
            Refresh
          </button>
          {canManageProviders && (
            <>
              <Field
                label="Connection technical name"
                required
                hint="Immutable, tenant-unique lowercase name."
              >
                <input
                  className="field__control"
                  value={manager.technicalName}
                  onChange={(event) => manager.setTechnicalName(event.target.value)}
                  disabled={!canManageProviders || manager.actionStatus === 'loading'}
                  maxLength={63}
                  pattern="[a-z]([a-z0-9-]*[a-z0-9])?"
                  placeholder="production-git"
                />
              </Field>
              <FieldAction>
                <button
                  className="button button--primary"
                  disabled={
                    !canManageProviders ||
                    !manager.connectionNameValid ||
                    manager.actionStatus === 'loading'
                  }
                  onClick={() => void manager.connectGitHub()}
                  type="button"
                >
                  {accounts.create.label}
                </button>
              </FieldAction>
            </>
          )}
        </div>
      </header>
      {canManageProviders && <RequiredFieldsNote />}

      {notice && (
        <div className="ui-notification">
          <Notice
            tone={
              notice.status === 'error'
                ? 'error'
                : notice.status === 'confirming'
                  ? 'info'
                  : 'success'
            }
          >
            {notice.status === 'error'
              ? (callbackErrors[notice.reason] ?? 'GitHub connection failed.')
              : notice.status === 'confirming'
                ? 'Finishing the GitHub connection…'
                : 'GitHub installation connected.'}
          </Notice>
          <Button onClick={onDismissNotice}>Dismiss</Button>
        </div>
      )}

      <div className="row-actions" aria-label="GitHub repository pages">
        <button
          className="button"
          disabled={manager.repositoryPage === 1 || manager.repositoryStatus === 'loading'}
          onClick={() => manager.selectRepositoryPage(manager.repositoryPage - 1)}
          type="button"
        >
          Previous repositories
        </button>
        <span>Repositories page {manager.repositoryPage}</span>
        <button
          className="button"
          disabled={!manager.hasMoreRepositories || manager.repositoryStatus !== 'success'}
          onClick={() => manager.selectRepositoryPage(manager.repositoryPage + 1)}
          type="button"
        >
          Next repositories
        </button>
        <button
          className="button"
          disabled={manager.branchPage === 1 || manager.branchStatus === 'loading'}
          onClick={() => manager.selectBranchPage(manager.branchPage - 1)}
          type="button"
        >
          Previous branches
        </button>
        <span>Branches page {manager.branchPage}</span>
        <button
          className="button"
          disabled={!manager.hasMoreBranches || manager.branchStatus !== 'success'}
          onClick={() => manager.selectBranchPage(manager.branchPage + 1)}
          type="button"
        >
          Next branches
        </button>
      </div>
      {(manager.error || manager.actionError) && (
        <Notice tone="error">{manager.actionError || manager.error}</Notice>
      )}

      <div className="integrations-metrics" aria-label="Integration summary">
        <div>
          <span>GitHub accounts</span>
          <strong>{manager.connections.length}</strong>
        </div>
        <div>
          <span>Linked sources</span>
          <strong>{manager.sourceRepositories.length}</strong>
        </div>
        <div>
          <span>Selected account</span>
          <strong>{selectedConnection?.accountLogin ?? 'None'}</strong>
        </div>
      </div>

      <div className="integrations-overview-grid">
        <section className="panel integrations-connections">
          <div className="panel__header">
            <div>
              <p className="panel__eyebrow">GitHub App</p>
              <h2 className="panel__title">Connected accounts</h2>
            </div>
            <span className="panel__meta">{manager.connections.length} total</span>
          </div>

          <ResourceList
            kind={accounts}
            state={listState(manager.connectionsRead, manager.connections.length)}
            read={manager.connectionsRead}
            hint="Enter a connection name at the top of this page and choose “Connect GitHub account”."
          >
            <div className="integration-account-list">
              {manager.connections.map((connection) => (
                <div
                  className={`integration-account-row${connection.id === manager.selection.connectionId ? ' is-selected' : ''}`}
                  key={connection.id}
                >
                  <button
                    className="integration-account-row__select"
                    onClick={() => manager.selectConnection(connection.id)}
                    type="button"
                  >
                    <span className="integration-provider-mark" aria-hidden="true">
                      GH
                    </span>
                    <span>
                      <strong>{connection.technicalName}</strong>
                      <small>
                        {connection.accountLogin} · {connection.accountType} ·{' '}
                        {connection.repositorySelection} repositories
                      </small>
                    </span>
                  </button>
                  <button
                    className="button button--danger"
                    disabled={!canManageProviders || manager.actionStatus === 'loading'}
                    onClick={() => void disconnect(connection.id)}
                    type="button"
                  >
                    Disconnect
                  </button>
                </div>
              ))}
            </div>
          </ResourceList>
        </section>

        <section className="panel integrations-linked">
          <div className="panel__header">
            <div>
              <p className="panel__eyebrow">vPole sources</p>
              <h2 className="panel__title">Linked repositories</h2>
            </div>
            <span className="panel__meta">{manager.sourceRepositories.length} total</span>
          </div>

          {manager.status === 'success' && manager.sourceRepositories.length === 0 && (
            <div className="integration-compact-state">No repositories linked.</div>
          )}
          <div className="integration-source-list">
            {manager.sourceRepositories.map((source) => {
              const busy = manager.busySourceRepositoryId === source.id
              return (
                <div className="integration-source-row" key={source.id}>
                  <div className="integration-source-row__main">
                    <a href={source.repositoryUrl} rel="noreferrer" target="_blank">
                      {source.repositoryFullName}
                    </a>
                    <span>
                      {source.technicalName} · {source.branch}
                      {source.gitOps && ' · Managed by Git'}
                    </span>
                  </div>
                  <code>r{source.revision}</code>
                  <div className="row-actions">
                    <button
                      className="button"
                      disabled={!canAnalyze || busy}
                      onClick={() => void manager.reanalyze(source.id)}
                      type="button"
                    >
                      {busy ? 'Working...' : 'Reanalyze'}
                    </button>
                    <button
                      className="button button--danger"
                      disabled={!canManageProviders || busy || Boolean(source.gitOps)}
                      onClick={() => void unlink(source.id, source.repositoryFullName)}
                      type="button"
                    >
                      Unlink
                    </button>
                  </div>
                </div>
              )
            })}
          </div>
        </section>
      </div>

      <section className="panel repository-workbench">
        <div className="panel__header">
          <div>
            <p className="panel__eyebrow">Repository analysis</p>
            <h2 className="panel__title">Build-plan preview</h2>
          </div>
          <div className="repository-controls">
            <Field
              label="Repository technical name"
              required
              hint="Lowercase letters, digits and hyphens, starting with a letter."
            >
              <input
                className="field__control"
                value={manager.sourceTechnicalName}
                onChange={(event) => manager.setSourceTechnicalName(event.target.value)}
                maxLength={63}
                disabled={!canManageProviders || manager.actionStatus === 'loading'}
                placeholder="application-source"
              />
            </Field>
            <FieldAction>
              <button
                className="button button--primary"
                type="button"
                disabled={
                  !canManageProviders ||
                  !manager.selection.repositoryId ||
                  !manager.selection.branch ||
                  !manager.sourceNameValid ||
                  isLinked ||
                  manager.actionStatus === 'loading'
                }
                onClick={() => void manager.link()}
              >
                {isLinked ? 'Already linked' : 'Link repository'}
              </button>
            </FieldAction>
          </div>

          {manager.selection.analysis && (
            <span className="panel__meta">
              {shortSha(manager.selection.analysis.commitSha)} ·{' '}
              {formatDate(manager.selection.analysis.analyzedAtUtc)}
            </span>
          )}
        </div>

        <div className="repository-controls">
          <Field label="Account" required>
            <select
              className="field__control"
              disabled={manager.connections.length === 0}
              onChange={(event) => manager.selectConnection(event.target.value)}
              value={manager.selection.connectionId ?? ''}
            >
              <option value="">Select an account</option>
              {manager.connections.map((connection) => (
                <option key={connection.id} value={connection.id}>
                  {connection.accountLogin}
                </option>
              ))}
            </select>
          </Field>

          <Field label="Repository" required>
            <select
              className="field__control"
              disabled={!manager.selection.connectionId || manager.repositoryStatus === 'loading'}
              onChange={(event) => manager.selectRepository(event.target.value)}
              value={manager.selection.repositoryId ?? ''}
            >
              <option value="">
                {manager.repositoryStatus === 'loading'
                  ? 'Loading repositories...'
                  : 'Select a repository'}
              </option>
              {manager.repositories.map((repository) => (
                <option key={repository.id} value={repository.id}>
                  {repository.fullName}
                </option>
              ))}
            </select>
          </Field>

          <Field label="Branch" required>
            <select
              className="field__control"
              disabled={!selectedRepository || manager.branchStatus === 'loading'}
              onChange={(event) => manager.selectBranch(event.target.value)}
              value={manager.selection.branch}
            >
              {!manager.selection.branch && <option value="">Select a branch</option>}
              {manager.selection.branch &&
                !manager.branches.some((branch) => branch.name === manager.selection.branch) && (
                  <option value={manager.selection.branch}>{manager.selection.branch}</option>
                )}
              {manager.branches.map((branch) => (
                <option key={branch.name} value={branch.name}>
                  {branch.name}
                  {branch.isProtected ? ' · protected' : ''}
                </option>
              ))}
            </select>
          </Field>
          <FieldAction>
            <button
              className="button button--primary repository-controls__action"
              disabled={
                !canAnalyze ||
                !manager.selection.repositoryId ||
                !manager.selection.branch ||
                manager.actionStatus === 'loading'
              }
              onClick={() => void manager.analyze()}
              type="button"
            >
              {manager.actionStatus === 'loading' ? 'Analyzing...' : 'Analyze'}
            </button>
          </FieldAction>
        </div>

        {manager.repositoryStatus === 'success' &&
          manager.selection.connectionId &&
          manager.repositories.length === 0 && (
            <div className="integration-compact-state">
              No repositories available to this installation.
            </div>
          )}

        <div className="repository-controls">
          <Field
            label="Repository technical name"
            required
            hint="Lowercase letters, digits and hyphens, starting with a letter."
          >
            <input
              className="field__control"
              value={manager.sourceTechnicalName}
              onChange={(event) => manager.setSourceTechnicalName(event.target.value)}
              maxLength={63}
              disabled={!canManageProviders || manager.actionStatus === 'loading'}
              placeholder="application-source"
            />
          </Field>
          <FieldAction>
            <button
              className="button button--primary"
              type="button"
              disabled={
                !canManageProviders ||
                !manager.selection.repositoryId ||
                !manager.selection.branch ||
                !manager.sourceNameValid ||
                isLinked ||
                manager.actionStatus === 'loading'
              }
              onClick={() => void manager.link()}
            >
              {isLinked ? 'Already linked' : 'Link repository'}
            </button>
          </FieldAction>
        </div>

        {manager.selection.analysis && (
          <div className="analysis-workspace">
            <div className="analysis-candidates" role="radiogroup" aria-label="Build plans">
              <div className="analysis-candidates__header">
                <strong>Detected candidates</strong>
                <span>{manager.selection.analysis.candidates.length}</span>
              </div>
              {manager.selection.analysis.candidates.length === 0 && (
                <div className="integration-compact-state">No deployable project was detected.</div>
              )}
              {manager.selection.analysis.candidates.map((candidate) => (
                <label
                  className={`analysis-candidate${candidate.candidateKey === manager.selection.candidateKey ? ' is-selected' : ''}`}
                  key={candidate.candidateKey}
                >
                  <input
                    checked={candidate.candidateKey === manager.selection.candidateKey}
                    name="build-plan"
                    onChange={() => manager.selectCandidate(candidate.candidateKey)}
                    type="radio"
                  />
                  <span className="analysis-candidate__body">
                    <span className="analysis-candidate__title">
                      <strong>{candidate.displayName}</strong>
                      <small>{candidate.confidence}</small>
                    </span>
                    <code>{candidate.manifestPath}</code>
                    <small>{candidate.signals.join(' · ')}</small>
                  </span>
                </label>
              ))}
            </div>

            <div className="analysis-preview">
              {selectedPlan ? (
                <>
                  <div className="analysis-preview__toolbar">
                    <div className="segmented-control" aria-label="Preview mode">
                      <button
                        className={previewMode === 'dockerfile' ? 'is-active' : ''}
                        onClick={() => setPreviewMode('dockerfile')}
                        type="button"
                      >
                        Dockerfile
                      </button>
                      <button
                        className={previewMode === 'commands' ? 'is-active' : ''}
                        onClick={() => setPreviewMode('commands')}
                        type="button"
                      >
                        Commands
                      </button>
                    </div>
                    <span>
                      {selectedPlan.kind} · {selectedPlan.sourceRoot}
                    </span>
                  </div>

                  {selectedPlan.warnings.length > 0 && (
                    <ul className="analysis-warnings">
                      {selectedPlan.warnings.map((warning) => (
                        <li key={warning}>{warning}</li>
                      ))}
                    </ul>
                  )}

                  <pre className="build-preview" aria-label="Read-only build plan">
                    {previewMode === 'dockerfile'
                      ? selectedPlan.dockerfilePreview
                      : [
                          ...selectedPlan.commands,
                          ...(selectedPlan.startCommand
                            ? [`Start: ${selectedPlan.startCommand}`]
                            : []),
                        ].join('\n')}
                  </pre>

                  <div className="analysis-preview__actions">
                    <span>
                      Branch <strong>{manager.selection.analysis.branch}</strong> at{' '}
                      <code>{shortSha(manager.selection.analysis.commitSha)}</code>
                    </span>

                    {manager.analysisStale && (
                      <p role="status">
                        The branch changed after analysis. Analyze it again before linking this
                        plan.
                      </p>
                    )}
                  </div>
                </>
              ) : (
                <div className="integration-compact-state">
                  {manager.selection.analysis.candidates.length > 1
                    ? 'Select one build-plan candidate.'
                    : 'Select a build-plan candidate.'}
                </div>
              )}
            </div>
          </div>
        )}
      </section>
    </div>
  )
}
