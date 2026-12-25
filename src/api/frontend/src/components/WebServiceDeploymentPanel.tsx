// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

import { useEffect, useState } from 'react'
import type {
  AvailableComputeProfile,
  AvailableDeploymentTarget,
  LoadStatus,
  WebService,
  WebServiceDeployment,
  WebServiceScale,
} from '../types'
import { Button, EmptyState, Field, Notice, RequiredFieldsNote } from '../ui/components'
import { PlacementFailure, PlacementStatus } from '../ui/PlacementSummary'

interface WebServiceDeploymentPanelProps {
  webService: WebService
  availableTargets: AvailableDeploymentTarget[]
  computeProfilesByTarget: Record<string, AvailableComputeProfile[]>
  computeProfilesStatusByTarget: Record<string, LoadStatus>
  canWrite: boolean
  /** Another change of this service is on its way. */
  busy: boolean
  onLoadComputeProfiles: (targetId: string) => Promise<AvailableComputeProfile[]>
  onSave: (scale: WebServiceScale) => Promise<unknown>
  /** Pass only when the reader may retry. */
  onRetry?: (placement: WebServiceDeployment) => Promise<unknown>
  onDirtyChange: (dirty: boolean) => void
}

export function WebServiceDeploymentPanel({
  webService,
  availableTargets,
  canWrite,
  busy,
  onRetry,
  ...form
}: WebServiceDeploymentPanelProps) {
  const { placement } = webService
  if (!placement) return <EmptyState title="This service has no deployment." />
  const target = availableTargets.find((item) => item.id === placement.deploymentTargetId)
  return (
    <section className="panel" data-testid={`deployment-${placement.deploymentId}`}>
      <div className="panel__header">
        <div>
          <p className="panel__eyebrow">Placement</p>
          <h2 className="panel__title">Deployment</h2>
        </div>
        <PlacementStatus placement={placement} />
      </div>
      <dl className="web-service-facts">
        <div>
          <dt>Deployment target</dt>
          <dd>{target?.displayName ?? placement.deploymentTargetId}</dd>
        </div>
        <div>
          <dt>Generation</dt>
          <dd>
            {placement.observedGeneration}/{placement.desiredGeneration}
          </dd>
        </div>
        <div>
          <dt>Replicas</dt>
          <dd>{placement.fixedReplicas}</dd>
        </div>
        <div>
          <dt>Compute profile</dt>
          <dd>{placement.compute.displayName}</dd>
        </div>
      </dl>
      <PlacementFailure
        placement={placement}
        busy={busy}
        onRetry={onRetry && (() => void onRetry(placement).catch(() => {}))}
      />
      {canWrite && (
        <ScaleForm
          key={placement.deploymentId}
          webService={webService}
          placement={placement}
          busy={busy}
          {...form}
        />
      )}
      <p className="field__hint">Manage hostnames in the Domains section.</p>
    </section>
  )
}

function ScaleForm({
  webService,
  placement,
  computeProfilesByTarget,
  computeProfilesStatusByTarget,
  busy,
  onLoadComputeProfiles,
  onSave,
  onDirtyChange,
}: Pick<
  WebServiceDeploymentPanelProps,
  | 'webService'
  | 'computeProfilesByTarget'
  | 'computeProfilesStatusByTarget'
  | 'busy'
  | 'onLoadComputeProfiles'
  | 'onSave'
  | 'onDirtyChange'
> & { placement: WebServiceDeployment }) {
  const targetId = placement.deploymentTargetId
  const unchanged = {
    expectedRevision: webService.activeRevision,
    replicas: String(placement.fixedReplicas),
    computeProfileId: '',
  }
  // Undefined while nothing is edited, so the form follows the server.
  const [draft, setDraft] = useState<typeof unchanged>()
  const [error, setError] = useState('')
  const value = draft ?? unchanged
  const dirty = value.replicas !== unchanged.replicas || value.computeProfileId !== ''
  const outdated = dirty && value.expectedRevision !== webService.activeRevision
  const current = placement.compute.profile.computeProfileId
  const profiles = (computeProfilesByTarget[targetId] ?? []).filter((item) => item.id !== current)

  useEffect(() => {
    void onLoadComputeProfiles(targetId)
  }, [onLoadComputeProfiles, targetId])
  useEffect(() => {
    onDirtyChange(dirty)
    return () => onDirtyChange(false)
  }, [dirty, onDirtyChange])

  const change = (next: Partial<typeof unchanged>) => {
    const edited = { ...value, ...next }
    setError('')
    setDraft(
      edited.replicas === unchanged.replicas && !edited.computeProfileId ? undefined : edited,
    )
  }
  const save = async () => {
    if (!dirty || outdated || busy) return
    const replicas = Number(value.replicas)
    if (!Number.isInteger(replicas) || replicas < 1 || replicas > 1000) {
      setError('Replicas must be a whole number from 1 to 1000.')
      return
    }
    try {
      await onSave({
        expectedRevision: value.expectedRevision,
        replicas,
        computeProfileId: value.computeProfileId || undefined,
      })
      setDraft(undefined)
    } catch {
      // The page shows why; the draft stays for another attempt.
    }
  }

  return (
    <form
      className="database-form"
      noValidate
      onSubmit={(event) => {
        event.preventDefault()
        void save()
      }}
    >
      <RequiredFieldsNote />
      {outdated && (
        <Notice>
          The service changed while this draft was open. Your draft is kept. Discard changes to load
          the latest configuration.
        </Notice>
      )}
      <fieldset disabled={busy}>
        <div className="form-grid">
          <Field label="Replicas" required>
            <input
              className="field__control"
              type="number"
              min="1"
              max="1000"
              value={value.replicas}
              onChange={(event) => change({ replicas: event.target.value })}
            />
          </Field>
          <Field
            label="Compute profile"
            hint="The current profile keeps the values it had when it was chosen."
          >
            <select
              className="field__control"
              value={value.computeProfileId}
              onChange={(event) => change({ computeProfileId: event.target.value })}
            >
              <option value="">Keep current · {placement.compute.displayName}</option>
              {profiles.map((profile) => (
                <option key={profile.id} value={profile.id}>
                  {profile.displayName}
                </option>
              ))}
            </select>
          </Field>
        </div>
      </fieldset>
      {computeProfilesStatusByTarget[targetId] === 'error' && (
        <Notice tone="error">
          Compute profiles are unavailable.{' '}
          <Button onClick={() => void onLoadComputeProfiles(targetId)}>Retry profiles</Button>
        </Notice>
      )}
      {error && <Notice tone="error">{error}</Notice>}
      <div className="row-actions">
        <Button type="submit" variant="primary" disabled={!dirty || outdated || busy}>
          {busy ? 'Saving…' : 'Save deployment'}
        </Button>
        <Button
          disabled={!dirty || busy}
          onClick={() => {
            setDraft(undefined)
            setError('')
          }}
        >
          Discard changes
        </Button>
      </div>
    </form>
  )
}
