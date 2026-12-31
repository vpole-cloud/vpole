// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useState } from 'react'
import { hasHealthyCurrentQueryData } from '../../data/hasHealthyCurrentQueryData'
import { useAppServices } from '../../shell/AppContext'
import { Button, DataTable, Field, Notice } from '../../ui/components'
import { fetchCandidates } from './api'
import { maximumSelection } from './lifecycleModel'
import { safeCode } from './model'
import { PageControls } from './PageControls'
import { State } from './parts'
import { declarableKinds, kindLabel } from './resourceKinds'
import type { CandidateSearch, GitOpsSource, ResourceIdentity } from './types'
import { useGitOpsQuery } from './useGitOpsQuery'

const consumerKinds = ['WebService', 'FunctionApp', 'PostgresCluster']
const blockers: Record<string, string> = {
  OwnershipConflict: 'Another source manages it',
  ResourceDeleting: 'It is being deleted',
  ResourceSuspended: 'It is suspended until a deleted resource is restored',
}

/** Finds existing resources by their exact names. A secret binding can have no name, so its secret and user find it. */
export function AdoptionFields({
  source,
  active,
  selected,
  onChange,
}: {
  source: GitOpsSource
  /** False while the form is behind another section. */
  active: boolean
  selected: readonly ResourceIdentity[]
  onChange: (resources: ResourceIdentity[]) => void
}) {
  const { resourceTypes } = useAppServices()
  const [kind, setKind] = useState('WebService')
  const [name, setName] = useState('')
  const [secret, setSecret] = useState('')
  const [consumerKind, setConsumerKind] = useState(consumerKinds[0])
  const [consumer, setConsumer] = useState('')
  const [search, setSearch] = useState<CandidateSearch | null>(null)
  const [page, setPage] = useState(1)
  const binding = kind === 'SecretBinding'
  const label = (value: string) => kindLabel(value, resourceTypes)
  const found = useGitOpsQuery(
    ['adoption-candidates', source.id, search, page],
    active && search !== null,
    false,
    (api, signal) => fetchCandidates(api, { sourceId: source.id, search: search!, page }, signal),
  )
  const entered: CandidateSearch = binding
    ? {
        kind,
        relatedKind: 'Secret',
        relatedName: secret.trim(),
        consumerKind,
        consumerName: consumer.trim(),
      }
    : { kind, name: name.trim() }
  // The results belong to the fields as they were when "Find" was used.
  const matches = JSON.stringify(search) === JSON.stringify(entered)
  const current = matches && hasHealthyCurrentQueryData(found)
  const text = (title: string, value: string, set: (value: string) => void, hint?: string) => (
    <Field label={title} hint={hint}>
      <input
        className="field__control"
        value={value}
        onChange={(event) => set(event.target.value)}
      />
    </Field>
  )
  const isSelected = (item: ResourceIdentity) =>
    selected.some(
      (other) =>
        other.kind === item.kind &&
        (other.resourceId === item.resourceId || other.name === item.name),
    )
  return (
    <>
      <div className="field-pair">
        <Field label="Kind">
          <select
            className="field__control"
            value={kind}
            onChange={(event) => {
              setKind(event.target.value)
              setSearch(null)
              setPage(1)
            }}
          >
            {declarableKinds.map((value) => (
              <option key={value} value={value}>
                {label(value)}
              </option>
            ))}
          </select>
        </Field>
        {binding ? (
          <>
            {text('Secret', secret, setSecret)}
            <Field label="Kind of its user">
              <select
                className="field__control"
                value={consumerKind}
                onChange={(event) => setConsumerKind(event.target.value)}
              >
                {consumerKinds.map((value) => (
                  <option key={value} value={value}>
                    {label(value)}
                  </option>
                ))}
              </select>
            </Field>
            {text('Name of its user', consumer, setConsumer)}
            {text(
              'Name in Git',
              name,
              setName,
              'The name of the binding in its manifest. If the binding has a name already, the manifest must use that one.',
            )}
          </>
        ) : (
          text('Name', name, setName, 'The exact name, the same as in the manifest.')
        )}
      </div>
      <div className="row-actions gitops-form-actions">
        <Button
          disabled={binding ? !(secret.trim() && consumer.trim() && name.trim()) : !name.trim()}
          onClick={() => {
            setPage(1)
            setSearch(entered)
          }}
        >
          Find
        </Button>
      </div>
      {found.failure && <Notice tone="error">{found.failure}</Notice>}
      {search && !matches && found.resource && (
        <Notice>The fields changed. Choose “Find” again.</Notice>
      )}
      {matches && page === 1 && found.resource?.items.length === 0 && (
        <Notice>No {label(kind)} with this exact name exists in the tenant.</Notice>
      )}
      {Boolean(found.resource?.items.length) && (
        <DataTable
          label="Found resources"
          items={found.resource!.items}
          itemKey={(item) => item.resourceId}
          rowTestId={(item) => `gitops-candidate-${item.resourceId}`}
          columns={[
            {
              id: 'name',
              label: 'Found',
              render: (item) => (
                <>
                  <strong>{item.name ?? 'Secret binding'}</strong>
                  <p className="field__hint">
                    {label(item.kind)}
                    {item.binding &&
                      `: ${item.binding.secret.name} for ${label(item.binding.consumer.kind)} ${item.binding.consumer.name}`}
                  </p>
                </>
              ),
            },
            {
              id: 'state',
              label: 'State',
              render: (item) =>
                item.blocker ? (
                  <span>
                    {blockers[item.blocker] ?? 'Cannot be adopted'}{' '}
                    <code>{safeCode(item.blocker)}</code>
                  </span>
                ) : (
                  <State words={{ label: 'Can be adopted', tone: 'neutral' }} />
                ),
            },
            {
              id: 'select',
              label: 'Choice',
              render: (item) => {
                // A binding without a name gets the one of its manifest; everything else keeps its own.
                const resource = {
                  kind: item.kind,
                  name: item.name ?? name.trim(),
                  resourceId: item.resourceId,
                }
                const added = isSelected(resource)
                return (
                  <Button
                    disabled={
                      !current ||
                      !item.selectable ||
                      !resource.name ||
                      added ||
                      selected.length >= maximumSelection
                    }
                    onClick={() => onChange([...selected, resource])}
                  >
                    {added ? 'Added' : 'Add'}
                  </Button>
                )
              },
            },
          ]}
        />
      )}
      {(page > 1 || found.resource?.hasMore) && (
        <PageControls label="results" page={page} value={found.resource} onPage={setPage} />
      )}
      <section aria-label="Resources to adopt">
        <h3>Resources to adopt</h3>
        {selected.length ? (
          <ul className="recent-changes">
            {selected.map((item) => (
              <li key={`${item.kind}/${item.resourceId}`} className="gitops-selected">
                <span>
                  {label(item.kind)} <strong>{item.name}</strong>
                </span>
                <Button
                  variant="link"
                  onClick={() => onChange(selected.filter((other) => other !== item))}
                >
                  Remove from the list
                </Button>
              </li>
            ))}
          </ul>
        ) : (
          <p className="field__hint">None yet. Find a resource and add it.</p>
        )}
      </section>
    </>
  )
}
