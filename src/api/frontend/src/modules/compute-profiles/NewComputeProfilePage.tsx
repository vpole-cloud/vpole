// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useId, useState } from 'react'
import { useAppServices } from '../../shell/AppContext'
import { useUnsavedChanges } from '../../shell/useUnsavedChanges'
import { Button, EmptyState, Field, Notice, RequiredFieldsNote } from '../../ui/components'
import { PageHeader } from '../../ui/ResourcePage'
import { useClusters } from '../cluster/useClusters'
import {
  allTenants,
  canCreate,
  creationInput,
  creationObstacle,
  describeCopied,
  lessThanReserved,
  newProfileDraft,
  technicalNameMaximumLength,
  technicalNameOf,
  technicalNamePattern,
  type NewProfileDraft,
} from './model'
import { computeProfiles } from './pages'
import { PolicyCheck, ResourceTypeFields, TenantAccessText } from './PolicyFields'
import { isNameTaken, refusalText } from './refusals'
import type { ComputeProfile } from './types'
import {
  useComputeProfile,
  useComputeProfileWrites,
  useDefaultProfileHint,
} from './useComputeProfiles'

export function NewComputeProfilePage() {
  const { navigation } = useAppServices()
  const from = new URLSearchParams(navigation.search).get('from') ?? ''
  return (
    <div className="page">
      <PageHeader
        parent={{ label: 'Compute profiles', href: navigation.href(computeProfiles) }}
        title="New compute profile"
      >
        A size that people choose from when they create something.
      </PageHeader>
      {from ? <CopiedProfileForm key={from} from={from} /> : <NewProfileForm />}
    </div>
  )
}

/** Reads the other profile once. A later read must neither replace typed values nor close the form. */
function CopiedProfileForm({ from }: { from: string }) {
  const [source, setSource] = useState<ComputeProfile | 'missing'>()
  const read = useComputeProfile(from, !source)
  if (!source && read.resource) setSource(read.resource)
  else if (!source && (read.errorStatus === 404 || read.errorStatus === 400)) setSource('missing')
  if (source === 'missing')
    return (
      <>
        <Notice>The profile to copy was not found, so the form starts without its values.</Notice>
        <NewProfileForm />
      </>
    )
  if (source) return <NewProfileForm source={source} />
  if (read.failure)
    return (
      <EmptyState title="Unable to load the values of the other profile." error>
        <p>{read.failure}</p>
        <Button onClick={() => void read.refresh()}>Try again</Button>
      </EmptyState>
    )
  return <EmptyState title="Loading the values of the other profile…" />
}

function NewProfileForm({ source }: { source?: ComputeProfile }) {
  const { navigation } = useAppServices()
  const [draft, setDraft] = useState(() => newProfileDraft(source))
  const [dirty, setDirty] = useState(false)
  useUnsavedChanges(dirty, 'New compute profile')
  const clusters = useClusters()
  const writes = useComputeProfileWrites()
  const defaultHint = useDefaultProfileHint()
  const copied = source && describeCopied(source)
  const errorId = useId()
  const change = (values: Partial<NewProfileDraft>) => {
    setDraft((current) => ({ ...current, ...values }))
    setDirty(true)
    writes.clearError()
  }
  const obstacle = clusters.resource && creationObstacle(clusters.resource)
  const cluster = clusters.resource?.[0]
  const tooSmall = lessThanReserved(draft)
  const refusal = refusalText(writes.error)
  const nameTaken = isNameTaken(writes.error)
  const amount = (
    label: string,
    name: 'cpuReserved' | 'cpuMaximum' | 'memoryReserved' | 'memoryMaximum',
    error?: string,
  ) => {
    const cores = name.startsWith('cpu')
    return (
      <Field label={label} note={error && <span className="field-error">{error}</span>}>
        <input
          className="field__control"
          type="number"
          inputMode={cores ? 'decimal' : 'numeric'}
          min={cores ? 0.001 : 1}
          step={cores ? 0.001 : 1}
          required
          value={draft[name]}
          onChange={(event) => change({ [name]: event.target.value })}
          aria-invalid={Boolean(error)}
        />
      </Field>
    )
  }
  return (
    <>
      {obstacle && (
        <Notice tone="error">
          <div className="cluster-pause">
            <div>
              <strong>You cannot create a compute profile yet</strong>
              <p>{obstacle.text}</p>
            </div>
            {obstacle.action && (
              <a
                className="button button--primary"
                href={`${navigation.href(obstacle.action.view)}${obstacle.action.anchor ? `#${obstacle.action.anchor}` : ''}`}
              >
                {obstacle.action.label}
              </a>
            )}
          </div>
        </Notice>
      )}
      {clusters.failure && (
        <Notice tone="error">
          The state of the cluster could not be loaded. {clusters.failure}{' '}
          <Button onClick={() => void clusters.refresh()}>Try again</Button>
        </Notice>
      )}
      <form
        className="page-form"
        onSubmit={(event) => {
          event.preventDefault()
          if (!cluster || obstacle || !canCreate(draft)) return
          void writes.create(creationInput(draft, cluster.id, source), (profile) =>
            navigation.goTo(computeProfiles, profile.id, { replace: true }),
          )
        }}
      >
        <fieldset
          className="plain-fieldset page-form"
          disabled={!cluster || Boolean(obstacle) || writes.busy}
        >
          <section className="panel">
            <h2 className="panel__title">Size of one instance</h2>
            <RequiredFieldsNote />
            <p className="field__hint">
              The size and the technical name cannot change after creation.
            </p>
            <div className="field-pair">
              <Field label="Name">
                <input
                  className="field__control"
                  value={draft.displayName}
                  maxLength={80}
                  required
                  autoComplete="off"
                  onChange={(event) => change({ displayName: event.target.value })}
                />
              </Field>
              <Field
                label="Technical name"
                hint="Follows the name until you change it."
                note={
                  nameTaken && (
                    <span className="field-error" id={errorId}>
                      Another profile has this technical name.
                    </span>
                  )
                }
              >
                <input
                  className="field__control"
                  value={technicalNameOf(draft)}
                  maxLength={technicalNameMaximumLength}
                  pattern={technicalNamePattern}
                  title="Lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit."
                  required
                  autoComplete="off"
                  spellCheck={false}
                  aria-invalid={nameTaken}
                  onChange={(event) =>
                    // An emptied field follows the name again.
                    change({ technicalName: event.target.value || null })
                  }
                />
              </Field>
              {amount('CPU reserved, cores', 'cpuReserved')}
              {amount(
                'CPU maximum, cores',
                'cpuMaximum',
                tooSmall.cpu ? 'The maximum cannot be less than the reserved CPU.' : undefined,
              )}
              {amount('Memory reserved, MiB', 'memoryReserved')}
              {amount(
                'Memory maximum, MiB',
                'memoryMaximum',
                tooSmall.memory
                  ? 'The maximum cannot be less than the reserved memory.'
                  : undefined,
              )}
            </div>
            {copied && <p className="panel__meta">{copied}</p>}
          </section>
          <section className="panel">
            <h2 className="panel__title">Use</h2>
            <div className="field-stack">
              <Field label="Description" hint="People see it when they choose a size.">
                <input
                  className="field__control"
                  value={draft.description}
                  maxLength={500}
                  onChange={(event) => change({ description: event.target.value })}
                />
              </Field>
              <ResourceTypeFields
                value={draft.allowedResourceTypes}
                onChange={(allowedResourceTypes) => change({ allowedResourceTypes })}
              />
              <TenantAccessText
                access={source?.tenantAccess ?? allTenants}
                sameAs={source?.displayName}
              />
              <PolicyCheck
                label="Default profile"
                hint={defaultHint}
                checked={draft.isDefault}
                onChange={(isDefault) => change({ isDefault })}
              />
            </div>
          </section>
        </fieldset>
        {refusal && <Notice tone="error">{refusal}</Notice>}
        <div className="row-actions">
          <Button
            type="submit"
            variant="primary"
            disabled={!cluster || Boolean(obstacle) || writes.busy || !canCreate(draft)}
          >
            {writes.busy ? 'Creating…' : 'Create profile'}
          </Button>
          <a className="button" href={navigation.href(computeProfiles)}>
            Cancel
          </a>
        </div>
      </form>
    </>
  )
}
