// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { Field, Notice } from '../../ui/components'
import {
  fetchGitProviderConnections,
  fetchProviderBranches,
  fetchProviderRepositories,
} from '../platform/gitApi'
import { safeGitOpsError, type GitOpsApi } from './api'
import { PageControls } from './PageControls'
import type { RepositoryLocation } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'

const safely =
  <T,>(load: (api: GitOpsApi, signal: AbortSignal) => Promise<T>) =>
  async (api: GitOpsApi, signal: AbortSignal) => {
    try {
      return await load(api, signal)
    } catch (error) {
      throw safeGitOpsError(error)
    }
  }

/** The name of a repository that the API gives only by its ID; it is looked up in the connection. */
export function RepositoryTitle({ location }: { location: RepositoryLocation }) {
  const { connectionId, externalRepositoryId } = location
  const read = useGitOpsQuery(
    ['picker', 'repositories', connectionId, 1],
    true,
    false,
    safely((api, signal) =>
      fetchProviderRepositories(
        api.baseUrl,
        connectionId,
        api.credential(),
        api.tenantId,
        signal,
        1,
      ),
    ),
  )
  return (
    read.resource?.items.find(({ id }) => id === externalRepositoryId)?.fullName ??
    `repository ${externalRepositoryId}`
  )
}

/** Where the manifests are: a connection, a repository that it can read, a branch and a directory. */
export function RepositoryFields({
  value,
  active = true,
  onChange,
}: {
  value: RepositoryLocation
  /** False while the form is behind another section. */
  active?: boolean
  onChange: (value: RepositoryLocation, repositoryName?: string) => void
}) {
  const { navigation } = useAppServices()
  const { connectionId, externalRepositoryId } = value
  const [repositoryPage, setRepositoryPage] = useState(1)
  const [branchPage, setBranchPage] = useState(1)
  const connections = useGitOpsQuery(
    ['picker', 'connections'],
    active,
    false,
    safely((api, signal) =>
      fetchGitProviderConnections(api.baseUrl, api.credential(), api.tenantId, signal),
    ),
  )
  const repositories = useGitOpsQuery(
    ['picker', 'repositories', connectionId, repositoryPage],
    active && Boolean(connectionId),
    false,
    safely((api, signal) =>
      fetchProviderRepositories(
        api.baseUrl,
        connectionId,
        api.credential(),
        api.tenantId,
        signal,
        repositoryPage,
      ),
    ),
  )
  const branches = useGitOpsQuery(
    ['picker', 'branches', connectionId, externalRepositoryId, branchPage],
    active && Boolean(connectionId && externalRepositoryId),
    false,
    safely((api, signal) =>
      fetchProviderBranches(
        api.baseUrl,
        connectionId,
        externalRepositoryId,
        api.credential(),
        api.tenantId,
        signal,
        branchPage,
      ),
    ),
  )
  const failure = connections.failure || repositories.failure || branches.failure
  const known = repositories.resource?.items.some(({ id }) => id === externalRepositoryId)
  const branchKnown = branches.resource?.items.some(({ name }) => name === value.branch)
  return (
    <>
      {failure && <Notice tone="error">{failure}</Notice>}
      <div className="field-pair">
        <Field
          label="GitHub connection"
          note={
            connections.resource?.length === 0 && (
              <span className="field-missing">
                No GitHub account is connected yet.{' '}
                <a href={navigation.href('integrations')}>Connect GitHub</a>
              </span>
            )
          }
        >
          <select
            className="field__control"
            required
            value={connectionId}
            onChange={(event) => {
              setRepositoryPage(1)
              onChange({
                ...value,
                connectionId: event.target.value,
                externalRepositoryId: '',
                branch: '',
              })
            }}
          >
            <option value="">Select a connection</option>
            {connections.resource?.map((item) => (
              <option key={item.id} value={item.id}>
                {item.accountLogin} ({item.technicalName})
              </option>
            ))}
          </select>
        </Field>
        <Field label="Repository">
          <select
            className="field__control"
            required
            disabled={!connectionId}
            value={externalRepositoryId}
            onChange={(event) => {
              const chosen = repositories.resource?.items.find(
                ({ id }) => id === event.target.value,
              )
              setBranchPage(1)
              onChange(
                {
                  ...value,
                  externalRepositoryId: event.target.value,
                  branch: chosen?.defaultBranch ?? '',
                },
                chosen?.fullName,
              )
            }}
          >
            <option value="">
              {connectionId ? 'Select a repository' : 'Select a connection first'}
            </option>
            {externalRepositoryId && !known && (
              <option value={externalRepositoryId}>Repository {externalRepositoryId}</option>
            )}
            {repositories.resource?.items.map((item) => (
              <option key={item.id} value={item.id}>
                {item.fullName}
              </option>
            ))}
          </select>
        </Field>
        <Field label="Branch">
          <select
            className="field__control"
            required
            disabled={!externalRepositoryId}
            value={value.branch}
            onChange={(event) => onChange({ ...value, branch: event.target.value })}
          >
            <option value="">
              {externalRepositoryId ? 'Select a branch' : 'Select a repository first'}
            </option>
            {value.branch && !branchKnown && <option>{value.branch}</option>}
            {branches.resource?.items.map((item) => (
              <option key={item.name}>{item.name}</option>
            ))}
          </select>
        </Field>
        <Field
          label="Directory"
          hint="Optional. vPole reads the manifests only from here and below."
        >
          <input
            className="field__control"
            maxLength={1024}
            value={value.manifestDirectory}
            placeholder="For example deploy/production"
            onChange={(event) => onChange({ ...value, manifestDirectory: event.target.value })}
          />
        </Field>
      </div>
      {(repositoryPage > 1 || repositories.resource?.hasMore) && (
        <PageControls
          label="repositories"
          page={repositoryPage}
          value={repositories.resource}
          onPage={setRepositoryPage}
        />
      )}
      {(branchPage > 1 || branches.resource?.hasMore) && (
        <PageControls
          label="branches"
          page={branchPage}
          value={branches.resource}
          onPage={setBranchPage}
        />
      )}
    </>
  )
}
