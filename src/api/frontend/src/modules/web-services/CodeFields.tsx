// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { ChoiceCards } from '../../ui/ChoiceCards'
import { Button, EmptyState, Field, Notice } from '../../ui/components'
import type { SourceBuildPlanKind } from '../../types'
import type { Code } from './useCode'

const planKinds: Record<SourceBuildPlanKind, string> = {
  Dockerfile: 'Dockerfile',
  DotNet: '.NET project',
  Node: 'Node.js project',
}

export function CodeFields({ code, tried = false }: { code: Code; tried?: boolean }) {
  const { navigation } = useAppServices()
  const { manager, canConnect, repositories, branches, plan } = code
  const { selection } = manager
  const { analysis, repositoryId, branch } = selection
  const candidates = analysis?.candidates ?? []
  const looking = manager.busy
  const failed = !looking && !analysis && manager.analysisError
  const chosen = Boolean(repositoryId && branch)
  // Without a way to build that was found, the reader has to write the Dockerfile.
  const own = chosen && !looking && (Boolean(failed) || (analysis !== null && !candidates.length))
  const [dockerfileOpen, setDockerfileOpen] = useState(false)

  if (manager.status === 'loading') return <p role="status">Loading the repositories…</p>
  if (manager.status === 'error')
    return (
      <Notice tone="error">
        The repositories could not be loaded. {manager.error}{' '}
        <Button onClick={manager.refresh}>Try again</Button>
      </Notice>
    )
  if (!canConnect && manager.sources.length === 0)
    return (
      <EmptyState title="No repository is connected to this tenant.">
        <p>A tenant administrator can connect one.</p>
      </EmptyState>
    )
  if (manager.connections.length === 0)
    return (
      <EmptyState title="Connect a GitHub account first.">
        <p>vPole reads the repositories through a GitHub App with access to their contents.</p>
        <a className="button" href={navigation.href('integrations')}>
          Open Integrations
        </a>
      </EmptyState>
    )
  return (
    <div className="source-setup">
      {manager.error && (
        <Notice tone="error">
          {manager.error} <Button onClick={manager.refresh}>Try again</Button>
        </Notice>
      )}
      <div>
        <div className="field-pair">
          {manager.connections.length > 1 && (
            <Field label="GitHub account" required>
              <select
                className="field__control"
                value={selection.connectionId ?? ''}
                onChange={(event) => manager.selectConnection(event.target.value)}
              >
                {manager.connections.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.accountLogin}
                  </option>
                ))}
              </select>
            </Field>
          )}
          <Field
            label="Repository"
            required
            hint={canConnect ? undefined : 'Only repositories that are connected to the tenant.'}
          >
            <select
              className="field__control"
              value={repositoryId ?? ''}
              aria-invalid={tried && !repositoryId}
              onChange={(event) => code.selectRepository(event.target.value)}
            >
              <option value="" disabled>
                {canConnect && manager.repositoryStatus === 'loading' && !repositories.length
                  ? 'Loading the repositories…'
                  : repositories.length
                    ? 'Select a repository'
                    : 'None available'}
              </option>
              {repositoryId && !repositories.some((item) => item.id === repositoryId) && (
                <option value={repositoryId} disabled>
                  The selected repository is no longer available
                </option>
              )}
              {repositories.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.fullName}
                </option>
              ))}
            </select>
            {tried && !repositoryId && <span className="field-error">Select a repository.</span>}
          </Field>
          <Field label="Branch" required>
            <select
              className="field__control"
              value={branch}
              disabled={!repositoryId}
              aria-invalid={tried && Boolean(repositoryId) && !branch}
              onChange={(event) => code.selectBranch(event.target.value)}
            >
              <option value="" disabled>
                {!repositoryId
                  ? 'Select a repository first'
                  : manager.branchStatus === 'loading'
                    ? 'Loading the branches…'
                    : 'Select a branch'}
              </option>
              {branch && !branches.includes(branch) && (
                <option value={branch} disabled>
                  {branch} is no longer available
                </option>
              )}
              {branches.map((name) => (
                <option key={name} value={name}>
                  {name}
                </option>
              ))}
            </select>
            {tried && repositoryId && !branch && (
              <span className="field-error">Select a branch.</span>
            )}
          </Field>
        </div>
        <p role="status" className="code-found">
          {looking
            ? 'Looking for ways to build this branch…'
            : candidates.length
              ? `vPole found ${candidates.length === 1 ? 'one way' : `${candidates.length} ways`} to build this branch.`
              : ''}
        </p>
      </div>
      {canConnect && (manager.moreRepositories || manager.moreBranches) && (
        <div className="row-actions">
          {manager.moreRepositories && (
            <Button
              disabled={manager.repositoryStatus !== 'success'}
              onClick={manager.loadMoreRepositories}
            >
              Show more repositories
            </Button>
          )}
          {manager.moreBranches && (
            <Button
              disabled={manager.branchStatus !== 'success'}
              onClick={manager.loadMoreBranches}
            >
              Show more branches
            </Button>
          )}
        </div>
      )}
      {failed && (
        <Notice tone="error">
          vPole could not look into this branch. {manager.analysisError} You can write the
          Dockerfile yourself. <Button onClick={() => void manager.analyze()}>Try again</Button>
        </Notice>
      )}
      {!looking && analysis && !candidates.length && (
        <Notice>
          vPole found no Dockerfile and no .NET or Node.js project in this branch. Write the
          Dockerfile below.
        </Notice>
      )}
      {!looking && manager.analysisStale && (
        <Notice>
          The branch has new commits since vPole looked at it.{' '}
          <Button onClick={() => void manager.analyze()}>Look again</Button>
        </Notice>
      )}
      {!looking && candidates.length > 0 && (
        <ChoiceCards
          label="How to build it"
          value={plan ? String(candidates.indexOf(plan)) : ''}
          choices={candidates.map((item, index) => ({
            value: String(index),
            title: item.displayName,
            description: item.manifestPath,
            detail: planKinds[item.kind],
          }))}
          onChange={(index) => manager.selectCandidate(candidates[Number(index)].candidateKey)}
        />
      )}
      {tried && !looking && candidates.length > 0 && !plan && (
        <p className="field-error">Select how to build it.</p>
      )}
      {!looking && plan?.warnings.map((warning) => <Notice key={warning}>{warning}</Notice>)}
      {!looking && (plan || own) && (
        <details
          className="build-recipe"
          open={own || dockerfileOpen || (tried && !code.dockerfile.trim())}
          onToggle={(event) => {
            if (!own) setDockerfileOpen(event.currentTarget.open)
          }}
        >
          <summary>Dockerfile</summary>
          <Field
            label="Dockerfile"
            required
            hint="Its context is the root of the repository. vPole keeps this text: a later change of the file in the repository does not change it."
          >
            <textarea
              className="field__control field__control--textarea build-recipe__dockerfile"
              value={code.dockerfile}
              maxLength={100000}
              rows={10}
              spellCheck={false}
              aria-invalid={tried && !code.dockerfile.trim()}
              onChange={(event) => code.setDockerfile(event.target.value)}
            />
            {tried && !code.dockerfile.trim() && (
              <span className="field-error">Write a Dockerfile.</span>
            )}
          </Field>
        </details>
      )}
    </div>
  )
}
